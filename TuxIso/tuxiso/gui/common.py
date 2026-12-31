"""Toolkit-independent GUI build controller and mkarchiso stage parser."""

from __future__ import annotations

import os
import re
import subprocess
import threading
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable, List, Optional, Tuple

from ..builder import BuildOptions, run_build
from ..util import BuildCancelled, EventEmitter, TuxIsoError, cancel_active_processes

STAGE_PATTERNS: List[Tuple[float, re.Pattern]] = [
    (0.05, re.compile(r"Validating options|mkarchiso configuration settings", re.I)),
    (0.12, re.compile(r"Creating bootstrap|Installing bootstrap|pacstrap", re.I)),
    (0.30, re.compile(r"Installing packages to", re.I)),
    (0.45, re.compile(r"Copying airootfs|Copying files|Installing airootfs", re.I)),
    (0.55, re.compile(r"mkinitcpio|Generating initramfs|Creating initramfs", re.I)),
    (0.70, re.compile(r"mksquashfs|mkfs\.erofs|Creating squashfs|Creating erofs|Creating ext4", re.I)),
    (0.85, re.compile(r"xorriso|Creating boot image|Creating ISO|Writing ISO", re.I)),
    (0.95, re.compile(r"Creating checksums|sha512|sha256", re.I)),
]


def parse_mkarchiso_line(line: str) -> Optional[Tuple[str, float]]:
    """Extract a human stage label and progress fraction from a log line."""
    for progress, pattern in STAGE_PATTERNS:
        if pattern.search(line):
            label = line.replace("[mkarchiso]", "").strip()
            label = re.sub(r"^(INFO|WARNING|ERROR):\s*", "", label)
            return label[:120], progress
    if "[mkarchiso]" in line or "==>" in line:
        label = re.sub(r"^.*?(?:\[mkarchiso\]|==>)\s*", "", line).strip()
        return label[:120], 0.02
    return None


@dataclass
class GuiBuildConfig:
    source: str = ""
    preset: str = ""
    out_dir: str = "out"
    backend: str = "auto"
    image_type: str = ""
    missing_aur: str = "prompt"
    clean: bool = False
    skip_pacstrap_cache: bool = False
    jobs: Optional[int] = None
    dry_run: bool = False
    yes: bool = False


@dataclass
class GuiCallbacks:
    on_log: Callable[[str], None] = lambda _line: None
    on_stage: Callable[[str, float], None] = lambda _stage, _progress: None
    on_progress: Callable[[float], None] = lambda _fraction: None
    on_done: Callable[[str, str], None] = lambda _iso, _sha256: None
    on_error: Callable[[str, bool], None] = lambda _message, _cancelled: None
    on_running: Callable[[bool], None] = lambda _running: None


class _GuiEmitter(EventEmitter):
    def __init__(self, callbacks: GuiCallbacks):
        super().__init__(json_mode=False, stream=open(os.devnull, "w"))
        self.callbacks = callbacks

    def emit(self, event_type: str, **fields) -> None:
        if event_type == "log":
            line = fields.get("line", "")
            self.callbacks.on_log(line)
            parsed = parse_mkarchiso_line(line)
            if parsed:
                self.callbacks.on_stage(*parsed)
        elif event_type == "warning":
            self.callbacks.on_log("WARNING: " + fields.get("line", ""))
        elif event_type == "stage":
            stage = fields.get("stage", "")
            self.callbacks.on_stage(stage, 0.0)
        elif event_type == "done":
            self.callbacks.on_progress(1.0)
            self.callbacks.on_done(fields.get("iso", ""), fields.get("sha256", ""))


class BuildController:
    """Run a build on a worker thread and dispatch events to the UI thread."""

    def __init__(self, callbacks: GuiCallbacks):
        self.callbacks = callbacks
        self._thread: Optional[threading.Thread] = None
        self._cancelled = threading.Event()

    @property
    def running(self) -> bool:
        return self._thread is not None and self._thread.is_alive()

    def start(self, config: GuiBuildConfig) -> bool:
        if self.running:
            return False
        self._cancelled.clear()
        self.callbacks.on_running(True)
        self.callbacks.on_progress(0.0)

        def worker():
            emitter = _GuiEmitter(self.callbacks)
            try:
                options = BuildOptions(
                    source=config.source or None,
                    out_dir=Path(config.out_dir).expanduser(),
                    preset=config.preset or None,
                    backend=config.backend,
                    image_type=config.image_type or None,
                    missing_aur=config.missing_aur if config.missing_aur != "prompt" else None,
                    clean=config.clean,
                    skip_pacstrap_cache=config.skip_pacstrap_cache,
                    jobs=config.jobs,
                    dry_run=config.dry_run,
                    yes=True,  # GUI never blocks on stdin
                    interactive=False,
                )
                run_build(options, emitter)
            except BuildCancelled as exc:
                self.callbacks.on_error(str(exc), True)
            except TuxIsoError as exc:
                self.callbacks.on_error(str(exc), False)
            except Exception as exc:  # noqa: BLE001 — surface to UI
                self.callbacks.on_error(f"{type(exc).__name__}: {exc}", False)
            finally:
                self.callbacks.on_running(False)

        self._thread = threading.Thread(target=worker, name="tuxiso-build", daemon=True)
        self._thread.start()
        return True

    def cancel(self) -> None:
        self._cancelled.set()
        cancel_active_processes()


def reveal_path(path: str) -> None:
    """Open a folder/file in the user's desktop file manager."""
    path = str(Path(path).expanduser().resolve())
    target = path if os.path.isfile(path) else os.path.dirname(path)
    for cmd in (["xdg-open", target], ["gio", "open", target], ["open", target]):
        import shutil
        if shutil.which(cmd[0]):
            subprocess.Popen(cmd, start_new_session=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            return
    raise TuxIsoError("No file manager opener found (xdg-open/gio).")
