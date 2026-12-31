"""Native backend: run mkarchiso on an Arch Linux host."""

from __future__ import annotations

import os
import shutil
from pathlib import Path
from typing import List

from ..util import EventEmitter, TuxIsoError
from .base import Backend, BuildSpec, find_iso, mkarchiso_args, root_command


class NativeBackend(Backend):
    name = "native"

    def prepare(self, spec: BuildSpec, emitter: EventEmitter) -> None:
        if shutil.which("mkarchiso") is None:
            raise TuxIsoError(
                "mkarchiso is not installed. On Arch Linux run:\n"
                "  sudo pacman -S --needed archiso mtools libisoburn squashfs-tools dosfstools erofs-utils\n"
                "On other distributions use --backend podman, --backend docker, or --backend proot."
            )
        if spec.dry_run:
            return
        if not (hasattr(os, "geteuid") and os.geteuid() == 0):
            sudo = shutil.which("sudo")
            pkexec = shutil.which("pkexec")
            unshare = shutil.which("unshare")
            if not (sudo or (pkexec and spec.interactive) or unshare):
                raise TuxIsoError(
                    "Native backend needs root (sudo/pkexec) or unshare(1) with user namespaces. "
                    "Alternatively use --backend podman/docker/proot."
                )
        spec.work_dir.mkdir(parents=True, exist_ok=True)
        (spec.work_dir / "mkarchiso").mkdir(parents=True, exist_ok=True)

    def command(self, spec: BuildSpec) -> List[str]:
        work = spec.work_dir / "mkarchiso"
        mk = mkarchiso_args(spec, work=work, out=spec.out_dir, profile=spec.profile)
        if hasattr(os, "geteuid") and os.geteuid() == 0:
            return mk
        # Prefer sudo; fall back to unshare user+mount namespaces (mkarchiso supports
        # unprivileged builds when user namespaces are enabled by the kernel).
        if shutil.which("sudo") or (shutil.which("pkexec") and spec.interactive):
            return root_command(mk, interactive=spec.interactive)
        unshare = shutil.which("unshare")
        if unshare:
            return [unshare, "-r", "-m", "-p", "-f", "--", *mk]
        return root_command(mk, interactive=spec.interactive)
