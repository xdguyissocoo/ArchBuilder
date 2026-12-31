"""Common backend interface, build specification, and privilege helpers."""

from __future__ import annotations

import os
import shutil
import subprocess
from abc import ABC, abstractmethod
from dataclasses import dataclass, field
from pathlib import Path
from typing import List, Optional

from ..util import EventEmitter, TuxIsoError, run_command


@dataclass
class BuildSpec:
    profile: Path            # staged profile directory
    work_dir: Path           # host scratch/work directory
    out_dir: Path            # host output directory
    pacman_conf: str = "pacman.conf"
    build_mode: str = "iso"
    clean: bool = False
    skip_pacstrap_cache: bool = False
    jobs: Optional[int] = None
    dry_run: bool = False
    estimated_iso: str = ""
    arch: str = "x86_64"
    interactive: bool = True


def root_command(cmd: List[str], *, interactive: bool = True) -> List[str]:
    """Prefix a command with sudo/root elevation when not already root."""
    if hasattr(os, "geteuid") and os.geteuid() == 0:
        return cmd
    sudo = shutil.which("sudo")
    if sudo:
        # -n for non-interactive runs; allow password prompt when interactive.
        return [sudo] + ([] if interactive else ["-n"]) + cmd
    pkexec = shutil.which("pkexec")
    if pkexec and interactive:
        return [pkexec, *cmd]
    raise TuxIsoError(
        "Root privileges are required for the native backend. "
        "Install sudo, or use --backend podman/docker/proot."
    )


def find_iso(out_dir: Path, estimated_iso: str = "") -> Optional[Path]:
    """Locate the most recent ISO produced in ``out_dir``."""
    out_dir = Path(out_dir)
    if not out_dir.is_dir():
        return None
    if estimated_iso and (out_dir / estimated_iso).is_file():
        return out_dir / estimated_iso
    isos = [p for p in out_dir.glob("*.iso") if p.is_file()]
    if not isos:
        return None
    return max(isos, key=lambda p: p.stat().st_mtime)


def mkarchiso_args(spec: BuildSpec, *, work: Path, out: Path, profile: Path) -> List[str]:
    cmd = ["mkarchiso", "-v", "-w", str(work), "-o", str(out), "-m", spec.build_mode]
    conf = profile / spec.pacman_conf
    if conf.is_file():
        cmd += ["-C", str(conf)]
    if spec.clean:
        cmd += ["-r"]
    cmd += [str(profile)]
    return cmd


def mkarchiso_env(jobs: Optional[int]) -> dict:
    env = os.environ.copy()
    if jobs and jobs > 0:
        env["MAKEFLAGS"] = f"-j{jobs}"
        env["XZ_OPT"] = f"-T{jobs}"
        env["ZSTD_NBTHREADS"] = str(jobs)
    return env


class Backend(ABC):
    name: str = "base"

    def prepare(self, spec: BuildSpec, emitter: EventEmitter) -> None:
        """Backend-specific preparation (pull image, bootstrap rootfs, etc.)."""
        return None

    @abstractmethod
    def command(self, spec: BuildSpec) -> List[str]:
        """Return the command that runs mkarchiso for this backend."""

    def cleanup(self, spec: BuildSpec, emitter: EventEmitter) -> None:
        if spec.skip_pacstrap_cache:
            cache_root = spec.work_dir / "mkarchiso" / spec.arch
            for candidate in (cache_root / "airootfs", spec.work_dir / "pacstrap"):
                if candidate.is_dir():
                    shutil.rmtree(candidate, ignore_errors=True)
                    emitter.log(f"Removed pacstrap cache: {candidate}")

    def build(self, spec: BuildSpec, emitter: EventEmitter) -> Optional[Path]:
        self.prepare(spec, emitter)
        cmd = self.command(spec)
        if spec.dry_run:
            for line in cmd:
                emitter.log(line)
            return None
        spec.out_dir.mkdir(parents=True, exist_ok=True)
        result = run_command(cmd, emitter, env=mkarchiso_env(spec.jobs), check=False)
        self.cleanup(spec, emitter)
        if result.returncode != 0:
            raise TuxIsoError(f"mkarchiso failed (exit {result.returncode}) with backend '{self.name}'")
        iso = find_iso(spec.out_dir, spec.estimated_iso)
        if iso is None:
            raise TuxIsoError(
                f"mkarchiso finished but no .iso was found in {spec.out_dir}. "
                "Check the log above for build errors."
            )
        return iso
