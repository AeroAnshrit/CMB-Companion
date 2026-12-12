import json
import logging
from pathlib import Path
import time
from uuid import uuid4


logger = logging.getLogger("uvicorn.error")


class AvatarControls:
    def __init__(self, directory: str) -> None:
        self.directory = Path(directory)
        self.directory.mkdir(parents=True, exist_ok=True)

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

    def execute(self, kind: str, target: str = "") -> str:
        request, response = self._submit(kind, target)
        deadline = time.monotonic() + (8 if kind == "dance" else 3)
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
