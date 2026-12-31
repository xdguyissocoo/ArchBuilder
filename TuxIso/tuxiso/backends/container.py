"""Podman/Docker backend: build inside an ``archlinux:latest`` container."""

from __future__ import annotations

import re
import shutil
from pathlib import Path
from typing import List

from ..util import EventEmitter, TuxIsoError, run_command
from .base import Backend, BuildSpec, mkarchiso_args

BASE_IMAGE = "archlinux:latest"
BUILD_IMAGE = "tuxiso-arch-build:latest"
CONTAINER_PROFILE = "/tuxiso/profile"
CONTAINER_WORK = "/tuxiso/work"
CONTAINER_OUT = "/tuxiso/out"

DOCKERFILE = f"""FROM {BASE_IMAGE}
RUN pacman -Syu --noconfirm archiso pacman mtools libisoburn squashfs-tools \\
    dosfstools erofs-utils git base-devel && pacman -Scc --noconfirm
"""


class ContainerBackend(Backend):
    def __init__(self, runtime: str):
        if runtime not in ("podman", "docker"):
            raise ValueError(f"Unsupported container runtime: {runtime}")
        self.runtime = runtime
        self.name = runtime

    def prepare(self, spec: BuildSpec, emitter: EventEmitter) -> None:
        runtime = shutil.which(self.runtime)
        if runtime is None:
            raise TuxIsoError(
                f"'{self.runtime}' is not installed. Install podman (recommended) or docker "
                "to build Arch ISOs on non-Arch Linux distributions."
            )
        spec.work_dir.mkdir(parents=True, exist_ok=True)
        inspect_cmd = (
            [runtime, "image", "exists", BUILD_IMAGE]
            if self.runtime == "podman"
            else [runtime, "image", "inspect", BUILD_IMAGE]
        )
        probe = run_command(inspect_cmd, emitter, check=False)
        if probe.returncode != 0:
            emitter.stage(f"Preparing Arch build image ({BUILD_IMAGE}) via {self.runtime}")
            ctx = spec.work_dir / "image-ctx"
            ctx.mkdir(parents=True, exist_ok=True)
            build = run_command(
                [runtime, "build", "-t", BUILD_IMAGE, "-f", "-", str(ctx)],
                emitter,
                input_text=DOCKERFILE,
                check=False,
            )
            if build.returncode != 0:
                raise TuxIsoError(
                    f"Could not build {BUILD_IMAGE} with {self.runtime}. "
                    "Check network access and that the container runtime daemon is running."
                )

        # The staged local_repo must be addressed by its in-container mount path.
        conf = spec.profile / spec.pacman_conf
        if conf.is_file():
            text = conf.read_text(errors="replace")
            host_server = "file://" + str((spec.profile / "local_repo").resolve())
            patched = text.replace(
                host_server, f"file://{CONTAINER_PROFILE}/local_repo"
            )
            patched = re.sub(
                r"^(Server\s*=\s*file://).*?/local_repo\s*$",
                rf"\g<1>{CONTAINER_PROFILE}/local_repo",
                patched,
                flags=re.M,
            )
            if patched != text:
                conf.write_text(patched, encoding="utf-8")
                emitter.log("Repointed staged local_repo to container path")

    def command(self, spec: BuildSpec) -> List[str]:
        runtime = shutil.which(self.runtime) or self.runtime
        work = spec.work_dir / "mkarchiso"
        work.mkdir(parents=True, exist_ok=True)
        spec.out_dir.mkdir(parents=True, exist_ok=True)
        mk = mkarchiso_args(
            spec,
            work=Path(CONTAINER_WORK),
            out=Path(CONTAINER_OUT),
            profile=Path(CONTAINER_PROFILE),
        )
        # mkarchiso mounts loop devices / uses pacstrap chroots, so the container
        # needs elevated privileges (rootless podman maps them into its userns).
        cmd = [
            runtime, "run", "--rm", "--privileged",
            "-v", f"{spec.profile.resolve()}:{CONTAINER_PROFILE}",
            "-v", f"{work.resolve()}:{CONTAINER_WORK}",
            "-v", f"{spec.out_dir.resolve()}:{CONTAINER_OUT}",
        ]
        if spec.jobs and spec.jobs > 0:
            cmd += ["-e", f"MAKEFLAGS=-j{spec.jobs}", "-e", f"XZ_OPT=-T{spec.jobs}"]
        cmd += [BUILD_IMAGE, *mk]
        return cmd
