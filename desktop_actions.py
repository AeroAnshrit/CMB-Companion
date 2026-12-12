import ctypes
from ctypes import wintypes
import os
from pathlib import Path
from tempfile import NamedTemporaryFile
from threading import Lock
import time

from pydantic import BaseModel, Field
from typing import Literal

from avatar import AvatarControls

AVATAR_ACTIONS = {"dance", "stop_dance", "pause_dance", "resume_dance", "outfits", "switch_outfit", "toggle_outfit",
                  "sit_on_window", "stand_up"}

class Action(BaseModel):
    kind: Literal["none", "create_file", "append_text", "replace_text", "read_file", "minimize_window",
                  "dance", "stop_dance", "pause_dance", "resume_dance", "outfits", "switch_outfit", "toggle_outfit",
                  "sit_on_window", "stand_up"]
    target: str = Field(max_length=300)
    text: str = Field(max_length=12000)
    old_text: str = Field(max_length=12000)


class CompanionTurn(BaseModel):
    reply: str
    action: Action


MAX_FILE_BYTES = 128 * 1024
TEXT_SUFFIXES = {".txt", ".md", ".csv", ".tsv", ".json", ".yaml", ".yml", ".toml", ".py", ".js", ".ts", ".html", ".css"}


class DesktopActions:
    def __init__(self, directory: str, avatar: AvatarControls | None = None) -> None:
        self.root = Path(directory).resolve(strict=True)
        if not self.root.is_dir():
            raise ValueError("The companion needs an existing workspace directory")
        self.lock = Lock()
        self.avatar = avatar

    def execute(self, action: Action, *, dance_revision: int | None = None) -> str:
        if action.kind in AVATAR_ACTIONS:
            if self.avatar is None:
                raise ValueError("The Mate Engine avatar controls are not connected.")
            return self.avatar.execute(action.kind, action.target, dance_revision=dance_revision)
        if action.kind == "minimize_window":
            return minimize_window(action.target)
        with self.lock:
            return self.edit_file(action)

    def edit_file(self, action: Action) -> str:
        relative = Path(action.target)
        if (not relative.parts or relative.anchor or ":" in action.target or relative.suffix.lower() not in TEXT_SUFFIXES
                or any(part.startswith(".") or part.rstrip(" .") != part or Path(part).is_reserved() for part in relative.parts)):
            raise ValueError("Give me a relative text file path inside the companion workspace.")
        target = (self.root / relative).resolve()
        if not target.is_relative_to(self.root) or not target.parent.is_dir():
            raise ValueError("That file needs to be in an existing folder inside the companion workspace.")

        if action.kind == "create_file":
            try:
                with target.open("x", encoding="utf-8", newline="") as output:
                    output.write(action.text)
            except FileExistsError as error:
                raise ValueError(f"{relative} already exists. Tell me what to append or replace.") from error
            return f"I created {relative}."

        with target.open("rb") as current:
            payload = current.read(MAX_FILE_BYTES + 1)
        if len(payload) > MAX_FILE_BYTES or b"\0" in payload:
            raise ValueError("I can work with UTF-8 text files up to 128 KiB.")
        bom = payload.startswith(b"\xef\xbb\xbf")
        original = payload.decode("utf-8-sig")
        if action.kind == "read_file":
            snippet = original[:1500]
            return f"I opened {relative}.\n\n{snippet}" + ("\n[Excerpt]" if snippet != original else "")

        if action.kind == "replace_text":
            if not action.old_text or original.count(action.old_text) != 1:
                raise ValueError(f"I need text that occurs exactly once in {relative}.")
            updated = original.replace(action.old_text, action.text, 1)
        elif action.kind == "append_text":
            updated = original + action.text
        else:
            raise ValueError("That file action is unavailable.")

        encoded = updated.encode("utf-8-sig" if bom else "utf-8")
        if len(encoded) > MAX_FILE_BYTES:
            raise ValueError("That edit would make the file larger than 128 KiB.")
        temporary = None
        try:
            with NamedTemporaryFile(dir=target.parent, delete=False) as output:
                temporary = Path(output.name)
                output.write(encoded)
            if target.read_bytes() != payload:
                raise ValueError(f"{relative} changed while I was working. Ask me to retry.")
            temporary.replace(target)
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)
        return f"I updated {relative}."


def minimize_window(title: str) -> str:
    if os.name != "nt":
        raise ValueError("Window actions currently need Windows.")
    query = title.strip().casefold()
    if len(query) < 2:
        raise ValueError("Tell me the name shown in the window's title bar.")

    user32 = ctypes.WinDLL("user32", use_last_error=True)
    callback_type = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    user32.EnumWindows.argtypes = (callback_type, wintypes.LPARAM)
    user32.IsWindowVisible.argtypes = (wintypes.HWND,)
    user32.GetWindowTextLengthW.argtypes = (wintypes.HWND,)
    user32.GetWindowTextW.argtypes = (wintypes.HWND, wintypes.LPWSTR, ctypes.c_int)
    user32.ShowWindowAsync.argtypes = (wintypes.HWND, ctypes.c_int)
    user32.IsIconic.argtypes = (wintypes.HWND,)
    matches = []

    @callback_type
    def collect(handle, _):
        length = user32.GetWindowTextLengthW(handle)
        if user32.IsWindowVisible(handle) and length:
            buffer = ctypes.create_unicode_buffer(length + 1)
            user32.GetWindowTextW(handle, buffer, len(buffer))
            name = buffer.value.casefold()
            if query in name and name not in {"mateenginex", "program manager"}:
                matches.append((handle, buffer.value))
        return True

    user32.EnumWindows(collect, 0)
    exact = [match for match in matches if match[1].casefold() == query]
    matches = exact or matches
    if not matches:
        raise ValueError(f"I couldn't find an open window titled {title!r}.")
    if len(matches) > 1:
        raise ValueError("Several windows match. Give me the full title of the one you want.")
    handle, name = matches[0]
    if not user32.IsIconic(handle):
        user32.ShowWindowAsync(handle, 6)
        for _ in range(20):
            if user32.IsIconic(handle):
                break
            time.sleep(0.05)
        else:
            raise ValueError(f"Windows didn't minimize {name!r}.")
    return f"I minimized {name}."
