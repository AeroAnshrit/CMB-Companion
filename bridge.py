import json
import hmac
import logging
import os
import random
import re
import time
from collections import OrderedDict
from collections.abc import Iterator
from dataclasses import dataclass
from threading import Lock
from uuid import uuid4

from fastapi import FastAPI, Header, HTTPException
from fastapi.responses import JSONResponse, Response, StreamingResponse
from pydantic import BaseModel, Field

from companion import CodexChat, SpokenReplies
from desktop_actions import CompanionTurn, DesktopActions
from avatar import AvatarControls

OVERRIDE = re.compile(r"^(?:!now|serious)(?=$|[\s:,.!?-])[\s:,.!?-]*", re.I)
PLEASE = re.compile(r"\bplease\b", re.I)
FINE = re.compile(r"^fine(?=$|[\s:,.!?-])", re.I)
ACKNOWLEDGEMENT = re.compile(r"^(?:fine|please)(?:[\s,!.?]+(?:fine|please))*[\s,!.?]*$", re.I)
CASUAL_REACTION = re.compile(r"^(?:hi|hey|hello|lol|lmao|thanks|thank you|(?:that (?:was|is) )?not funny|cute|nice|wow|haha)[.!?]*$", re.I)
CHATML_TURN = re.compile(r"<\|im_start\|>([^\r\n]*)\r?\n(.*?)<\|im_end\|>", re.S)
PLAYBACK_COMMAND = re.compile(
    r"(?:(?:!now|serious|please|can you|could you|would you)[\s,:-]+)*"
    r"(stop|pause|resume|unpause)(?:\s+(?:dancing|the dance|the music|playback|moving|it))?"
    r"(?:[\s,]+(?:now|already|please|for me))*[.!?]*", re.I,
)
PLAYBACK_ACTION = {"stop": "stop_dance", "pause": "pause_dance", "resume": "resume_dance", "unpause": "resume_dance"}
logger = logging.getLogger("uvicorn.error")


class TextPart(BaseModel):
    type: str
    text: str = ""


class Message(BaseModel):
    role: str
    content: str | list[TextPart] | None = None

    def text(self) -> str:
        if isinstance(self.content, list):
            return "\n".join(part.text for part in self.content if part.type == "text").strip()
        return (self.content or "").strip()


class CompletionRequest(BaseModel):
    model: str = Field(default="mate-bridge", min_length=1)
    messages: list[Message] = Field(min_length=1)
    stream: bool = False
    user: str | None = Field(default=None, max_length=128)

    def conversation(self) -> tuple[list[dict[str, str]], str | None]:
        dialog = [{"role": message.role, "text": message.text()}
                  for message in self.messages if message.role in {"user", "assistant"}]
        text = next((turn["text"] for turn in reversed(dialog) if turn["role"] == "user"), "")
        # The Mate Engine proxy can forward an entire ChatML prompt as one user message.
        if len(self.messages) == 1 and text.startswith("<|im_start|>"):
            # Warm-up can contain prior chat history but has no open generation turn.
            if text.endswith("<|im_end|>"):
                return [], None
            turns = [(speaker, content.strip()) for speaker, content in CHATML_TURN.findall(text)
                     if speaker.casefold() != "system"]
            if not turns:
                return [], None
            # X3.3 can leave both speaker names blank. Before generation the last completed turn is the player.
            dialog = [{"role": "user" if (len(turns) - index) % 2 else "assistant", "text": content}
                      for index, (_, content) in enumerate(turns)]
            return dialog, turns[-1][1]
        return dialog, text


@dataclass(frozen=True)
class Decision:
    state: str
    reply: str
    approved_prompt: str | None = None


class AttitudeGate:
    def __init__(self, stubborn_chance: float) -> None:
        if not 0 <= stubborn_chance <= 1:
            raise ValueError("MATE_STUBBORN_CHANCE must be between 0 and 1")
        self.stubborn_chance = stubborn_chance
        self.pending: OrderedDict[str, str] = OrderedDict()
        self.lock = Lock()

    def respond(self, session: str, text: str) -> Decision:
        override = OVERRIDE.match(text)
        polite = bool(PLEASE.search(text) or FINE.match(text))

        with self.lock:
            pending = self.pending.get(session)
            if override:
                prompt = text[override.end():] or pending
                if not prompt:
                    return Decision("needs-request", "Serious mode. Now give me something to do.")
                self.pending.pop(session, None)
                return Decision("overridden", "Fine. Serious mode. Request approved. This is the demo, so I'm staying put.", prompt)

            if CASUAL_REACTION.fullmatch(text):
                return Decision("chat", "I'm listening. Mostly.")

            if pending:
                self.pending.move_to_end(session)
                if not polite:
                    return Decision("locked", "Still waiting. Try saying please. It builds character.")
                self.pending.pop(session)
                return Decision("unlocked", "See? Manners. Your original request passed the gate. Demo mode only.", pending)

            if ACKNOWLEDGEMENT.fullmatch(text):
                return Decision("needs-request", "Manners already? Adorable. Now tell me what you want.")
            if not polite and random.random() < self.stubborn_chance:
                self.pending[session] = text
                if len(self.pending) > 128:
                    self.pending.popitem(last=False)
                return Decision("locked", "Want me to do it for you? Cute. Say please first.")

        return Decision("approved", "Request approved. No fanfare, please. This is just the demo.", text)


def completion_events(metadata: dict, reply: str, *, send_done: bool = True) -> Iterator[str]:
    for delta, finish_reason in (({"role": "assistant", "content": ""}, None),
                                 ({"content": reply}, None), ({}, "stop")):
        chunk = {
            **metadata,
            "object": "chat.completion.chunk",
            "choices": [{"index": 0, "delta": delta, "finish_reason": finish_reason}],
        }
        yield f"data: {json.dumps(chunk)}\n\n"
    if send_done:
        yield "data: [DONE]\n\n"


def create_app() -> FastAPI:
    gate = AttitudeGate(float(os.getenv("MATE_STUBBORN_CHANCE", "0.3")))
    backend = os.getenv("MATE_CHAT_BACKEND", "demo")
    if backend not in {"demo", "codex"}:
        raise ValueError("MATE_CHAT_BACKEND must be demo or codex")
    model = CodexChat() if backend == "codex" else None
    avatar = AvatarControls(os.environ["MATE_AVATAR_DIR"]) if os.getenv("MATE_AVATAR_DIR") else None
    voice = SpokenReplies(os.environ["MATE_VOICE_DIR"], avatar) if os.getenv("MATE_VOICE_DIR") else None
    action_root = os.getenv("MATE_ACTION_ROOT")
    action_token = os.getenv("MATE_ACTION_TOKEN", "")
    if action_root and (not model or len(action_token) < 32 or not action_token.isascii()):
        raise ValueError("Desktop actions need live Codex chat and a long ASCII MATE_ACTION_TOKEN")
    actions = DesktopActions(action_root, avatar) if action_root else None
    app = FastAPI(title="CMB Companion")

    @app.get("/health")
    def health() -> dict:
        result = {"status": "ok", "mode": backend, "stubborn_chance": gate.stubborn_chance}
        if voice:
            result["voice"] = voice.name
        if actions:
            result["desktop_actions"] = True
        if avatar:
            result["avatar_controls"] = True
        return result

    @app.post("/v1/chat/completions")
    def complete(request: CompletionRequest,
                 x_mate_session: str | None = Header(default=None, max_length=128),
                 authorization: str | None = Header(default=None)):
        dialog, text = request.conversation()
        if text == "":
            raise HTTPException(400, "A user message with text is required.")

        trusted = bool(action_token and hmac.compare_digest((authorization or "").encode(), f"Bearer {action_token}".encode()))
        mate_client = trusted or (not actions and authorization == "Bearer local-demo")
        session = x_mate_session or request.user or "mate-engine"
        if actions:
            session = f"{'paired' if trusted else 'chat'}:{session}"
        playback = PLAYBACK_COMMAND.fullmatch(text) if text and trusted and avatar else None
        if playback:
            kind = PLAYBACK_ACTION[playback[1].lower()]
            try:
                playback_reply = avatar.execute(kind)
                logger.info("CMB Companion completed %s", kind)
            except (OSError, ValueError) as error:
                playback_reply = str(error) if isinstance(error, ValueError) else "The dance player is unavailable."
            decision = Decision("dance-control", playback_reply)
        else:
            decision = gate.respond(session, text) if text is not None else Decision("warmup", "")
        reply = decision.reply
        if model and text is not None and not playback:
            dance_revision = avatar.current_dance_revision() if avatar else None
            animation_id = uuid4().hex if avatar and mate_client else None
            if animation_id:
                avatar.signal("think_begin", animation_id)
            try:
                allow_action = bool(actions and trusted and decision.approved_prompt)
                answer = model.answer(dialog, decision.state, decision.approved_prompt, allow_action=allow_action)
                reply = answer.reply if isinstance(answer, CompanionTurn) else answer
                if allow_action and isinstance(answer, CompanionTurn) and answer.action.kind != "none":
                    try:
                        reply = actions.execute(answer.action, dance_revision=dance_revision)
                        logger.info("CMB Companion completed %s", answer.action.kind)
                        if decision.state == "approved" and answer.action.kind in {"dance", "switch_outfit", "toggle_outfit"}:
                            reply += " " + random.choice(("Try to keep up.", "You're welcome, obviously.", "Happy now?"))
                    except (OSError, ValueError) as error:
                        reply = str(error) if isinstance(error, ValueError) else "I couldn't open that file. Check the name and whether it's in use."
            except (OSError, RuntimeError) as error:
                logger.warning("Live model unavailable: %s", type(error).__name__)
                reply = "My chat model is taking a dramatic pause. Try again in a moment."
            finally:
                if animation_id:
                    avatar.signal("think_end", animation_id)
        if mate_client and text is not None:
            logger.info("Mate Engine chat turn: %s", decision.state)
            if voice:
                voice.enqueue(reply)
        metadata = {"id": f"chatcmpl-{uuid4().hex}", "created": int(time.time()), "model": request.model}
        headers = {"X-Mate-Gate": decision.state, "Cache-Control": "no-store"}
        if request.stream:
            if mate_client:
                # This proxy waits for a trailer after chunked EOF and writes its own terminator.
                # Give it one fixed-length SSE body and a parseable event even during warm-up.
                content = "".join(completion_events(metadata, reply or " ", send_done=False))
                return Response(content, media_type="text/event-stream", headers=headers)
            return StreamingResponse(completion_events(metadata, reply),
                                     media_type="text/event-stream", headers=headers)

        return JSONResponse({
            **metadata,
            "object": "chat.completion",
            "choices": [{"index": 0, "message": {"role": "assistant", "content": reply},
                         "finish_reason": "stop"}],
        }, headers=headers)

    return app


app = create_app()
