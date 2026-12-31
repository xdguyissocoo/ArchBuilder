"""Shared utilities: JSON event emission, process groups, hashes, formatting."""

from __future__ import annotations

import hashlib
import json
import os
import signal
import subprocess
import sys
import threading
from typing import Callable, Iterable, Optional, Sequence

ACTIVE_PROCESSES: set = set()
_ACTIVE_LOCK = threading.Lock()


def cancel_active_processes() -> None:
    """Terminate all currently running TuxIso child process groups."""
    with _ACTIVE_LOCK:
        procs = list(ACTIVE_PROCESSES)
    for proc in procs:
        kill_process_group(proc)


class TuxIsoError(Exception):
    """A user-facing error with a clean exit status."""


class BuildCancelled(TuxIsoError):
    """Raised when a build is interrupted via SIGINT/SIGTERM or the GUI cancel button."""


class EventEmitter:
    """Emit structured progress events (JSON lines or human-readable text).

    JSON events always include ``type``:
      ``{"type":"stage","stage":"..."}``
      ``{"type":"log","line":"..."}``
      ``{"type":"warning","line":"..."}``
      ``{"type":"done","iso":"...","sha256":"..."}``
      ``{"type":"error","message":"..."}``
    """

    def __init__(self, json_mode: bool = False, stream=None, prefix: str = "[tuxiso]"):
        self.json_mode = json_mode
        self.stream = stream if stream is not None else sys.stdout
        self.prefix = prefix
        self._lock = threading.Lock()

    def emit(self, event_type: str, **fields) -> None:
        payload = {"type": event_type, **fields}
        with self._lock:
            if self.json_mode:
                print(json.dumps(payload, sort_keys=True), file=self.stream, flush=True)
            elif event_type == "log":
                print(f"{self.prefix} {fields.get('line', '')}", file=self.stream, flush=True)
            elif event_type == "warning":
                print(f"{self.prefix} WARNING: {fields.get('line', '')}", file=self.stream, flush=True)
            elif event_type == "stage":
                print(f"{self.prefix} ==> {fields.get('stage', '')}", file=self.stream, flush=True)
            elif event_type == "done":
                print(f"{self.prefix} ISO ready: {fields.get('iso', '')}", file=self.stream, flush=True)
            elif event_type == "error":
                print(f"{self.prefix} ERROR: {fields.get('message', '')}", file=self.stream, flush=True)
            else:
                print(json.dumps(payload, sort_keys=True), file=self.stream, flush=True)

    def log(self, line: str) -> None:
        self.emit("log", line=line.rstrip("\n"))

    def stage(self, stage: str) -> None:
        self.emit("stage", stage=stage)

    def warning(self, line: str) -> None:
        self.emit("warning", line=line.rstrip("\n"))

    def done(self, iso: str, sha256: str = "") -> None:
        self.emit("done", iso=iso, sha256=sha256)

    def error(self, message: str) -> None:
        self.emit("error", message=message)


def sha256_file(path: str, chunk_size: int = 1 << 20) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(chunk_size), b""):
            digest.update(chunk)
    return digest.hexdigest()


def human_size(num_bytes: int) -> str:
    value = float(max(0, num_bytes))
    for unit in ("B", "KiB", "MiB", "GiB", "TiB"):
        if value < 1024 or unit == "TiB":
            return f"{value:.1f} {unit}" if unit != "B" else f"{int(value)} B"
        value /= 1024
    return f"{value:.1f} TiB"


def which(*names: str) -> Optional[str]:
    for name in names:
        found = shutil_which(name)
        if found:
            return found
    return None


def shutil_which(name: str) -> Optional[str]:
    import shutil
    return shutil.which(name)


def run_command(
    cmd: Sequence[str],
    emitter: Optional[EventEmitter] = None,
    *,
    cwd: Optional[str] = None,
    env: Optional[dict] = None,
    check: bool = True,
    on_line: Optional[Callable[[str], None]] = None,
    input_text: Optional[str] = None,
    timeout: Optional[float] = None,
) -> subprocess.CompletedProcess:
    """Run a command in its own process group, streaming output to the emitter.

    SIGINT/SIGTERM received by this process kill the entire child group so
    mkarchiso's helpers (pacstrap, mksquashfs, mount loops) do not survive.
    """
    if emitter is None:
        emitter = EventEmitter(json_mode=False)
    emitter.log("$ " + " ".join(cmd))

    proc = subprocess.Popen(
        list(cmd),
        cwd=cwd,
        env=env,
        stdin=subprocess.PIPE if input_text is not None else subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        errors="replace",
        bufsize=1,
        start_new_session=True,
    )

    main_thread = threading.current_thread() is threading.main_thread()
    previous_sigint = signal.getsignal(signal.SIGINT) if main_thread else None
    previous_sigterm = signal.getsignal(signal.SIGTERM) if main_thread else None
    cancelled = threading.Event()

    def terminate_group(signum, _frame):
        cancelled.set()
        try:
            os.killpg(proc.pid, signum)
        except ProcessLookupError:
            pass
        except PermissionError:
            proc.terminate()

    if main_thread:
        signal.signal(signal.SIGINT, terminate_group)
        signal.signal(signal.SIGTERM, terminate_group)
    with _ACTIVE_LOCK:
        ACTIVE_PROCESSES.add(proc)
    try:
        if input_text is not None and proc.stdin is not None:
            try:
                proc.stdin.write(input_text)
                proc.stdin.close()
            except BrokenPipeError:
                pass
        assert proc.stdout is not None
        for line in proc.stdout:
            clean = line.rstrip("\n")
            if on_line:
                on_line(clean)
            emitter.log(clean)
        returncode = proc.wait(timeout=timeout)
    except KeyboardInterrupt:
        terminate_group(signal.SIGTERM, None)
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            try:
                os.killpg(proc.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            proc.wait()
        raise BuildCancelled("Interrupted by user (SIGINT)") from None
    finally:
        with _ACTIVE_LOCK:
            ACTIVE_PROCESSES.discard(proc)
        if main_thread:
            signal.signal(signal.SIGINT, previous_sigint)
            signal.signal(signal.SIGTERM, previous_sigterm)
        if proc.poll() is None:
            terminate_group(signal.SIGTERM, None)
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                try:
                    os.killpg(proc.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                proc.wait()

    if cancelled.is_set():
        raise BuildCancelled("Build terminated by signal")
    result = subprocess.CompletedProcess(list(cmd), returncode, "", "")
    if check and returncode != 0:
        raise TuxIsoError(f"Command failed (exit {returncode}): {' '.join(cmd)}")
    return result


def kill_process_group(proc: subprocess.Popen, grace: float = 3.0) -> None:
    """Terminate a running child process group (used by the GUI cancel button)."""
    if proc.poll() is not None:
        return
    try:
        os.killpg(proc.pid, signal.SIGTERM)
    except ProcessLookupError:
        return
    try:
        proc.wait(timeout=grace)
    except subprocess.TimeoutExpired:
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        proc.wait()
