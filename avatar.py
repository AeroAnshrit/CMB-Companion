import json
import logging
from pathlib import Path
from threading import Lock
import time
from uuid import uuid4


logger = logging.getLogger("uvicorn.error")


class AvatarControls:
    def __init__(self, directory: str) -> None:
        self.directory = Path(directory)
        self.directory.mkdir(parents=True, exist_ok=True)
        self.dance_lock = Lock()
        self.dance_revision = 0

    def current_dance_revision(self) -> int:
        with self.dance_lock:
            return self.dance_revision

    def _submit(self, kind: str, target: str) -> tuple[Path, Path]:
        stem = self.directory / f"{time.time_ns():020d}-{uuid4().hex}"
        temporary = stem.with_suffix(".tmp")
        request = stem.with_suffix(".request")
        temporary.write_text(json.dumps({"kind": kind, "target": target}), encoding="utf-8")
        temporary.replace(request)
        return request, stem.with_suffix(".response")

    def signal(self, kind: str, target: str = "") -> None:
        try:
            self._submit(kind, target)
        except OSError:
            logger.warning("Could not signal avatar activity: %s", kind)

    def execute(self, kind: str, target: str = "", *, dance_revision: int | None = None) -> str:
        with self.dance_lock:
            if kind in {"stop_dance", "pause_dance"}:
                self.dance_revision += 1
            if kind == "dance" and dance_revision is not None and dance_revision != self.dance_revision:
                raise ValueError("I cancelled that dance after your playback command.")
            request, response = self._submit(kind, target)
        deadline = time.monotonic() + {"dance": 8, "stop_dance": 5}.get(kind, 3)
        try:
            while time.monotonic() < deadline:
                if response.is_file():
                    result = json.loads(response.read_text(encoding="utf-8-sig"))
                    if not result["ok"]:
                        raise ValueError(result["message"])
                    return result["message"]
                time.sleep(0.05)
            raise ValueError("Mate Engine didn't respond to that action. Make sure the avatar is running.")
        finally:
            request.unlink(missing_ok=True)
            response.unlink(missing_ok=True)
