"""proot / unshare Arch bootstrap backend for unprivileged non-Arch hosts.

Downloads an official Arch Linux bootstrap rootfs, installs archiso inside it
with proot (or unshare+chroot), then runs mkarchiso against the staged profile.
Slower than podman/docker but needs no container daemon or root account.
"""

from __future__ import annotations

import os
import shlex
import shutil
import urllib.request
from pathlib import Path
from typing import List

from ..archive import extract_archive
from ..util import EventEmitter, TuxIsoError, run_command
from .base import Backend, BuildSpec, mkarchiso_args

DEFAULT_BOOTSTRAP_URL = "https://geo.mirror.pkgbuild.com/iso/latest/archlinux-bootstrap-x86_64.rootfs.tar.gz"
MAX_BOOTSTRAP_BYTES = 1024 * 1024 * 1024  # 1 GiB
CONTAINER_PROFILE = "/tuxiso/profile"
CONTAINER_WORK = "/tuxiso/work"
CONTAINER_OUT = "/tuxiso/out"
SETUP_PACKAGES = "archiso pacman mtools libisoburn squashfs-tools dosfstools erofs-utils git"


class ProotBackend(Backend):
    name = "proot"

    def __init__(self, bootstrap_url: str | None = None):
        self.bootstrap_url = bootstrap_url or os.environ.get("TUXISO_ARCH_BOOTSTRAP", DEFAULT_BOOTSTRAP_URL)

    def _rootfs(self, spec: BuildSpec) -> Path:
        return spec.work_dir / "arch-root"

    def _download_bootstrap(self, spec: BuildSpec, emitter: EventEmitter) -> Path:
        root = self._rootfs(spec)
        if (root / "usr/bin/pacman").is_file():
            return root
        tarball = spec.work_dir / "arch-bootstrap.tar.gz"
        if not tarball.is_file():
            emitter.stage("Downloading Arch Linux bootstrap rootfs")
            emitter.log(f"Source: {self.bootstrap_url}")
            tarball.parent.mkdir(parents=True, exist_ok=True)
            req = urllib.request.Request(self.bootstrap_url, headers={"User-Agent": "TuxIso/1.0"})
            total = 0
            with urllib.request.urlopen(req, timeout=180) as resp, open(tarball, "wb") as out:
                while True:
                    chunk = resp.read(1024 * 256)
                    if not chunk:
                        break
                    total += len(chunk)
                    if total > MAX_BOOTSTRAP_BYTES:
                        raise TuxIsoError("Arch bootstrap download exceeded 1 GiB")
                    out.write(chunk)
        emitter.stage("Extracting Arch bootstrap rootfs")
        extract_dir = spec.work_dir / "bootstrap-extract"
        if extract_dir.exists():
            shutil.rmtree(extract_dir)
        extract_archive(tarball, extract_dir)
        # Official bootstrap archives put everything in root.<arch>/
        subdirs = [p for p in extract_dir.iterdir() if p.is_dir()]
        source = extract_dir
        if len(subdirs) == 1 and (subdirs[0] / "usr/bin/pacman").is_file():
            source = subdirs[0]
        if root.exists():
            shutil.rmtree(root)
        shutil.move(str(source), str(root))
        return root

    def _bind_script(self, spec: BuildSpec, root: Path) -> str:
        """Build shell snippet performing bind mounts for unshare+chroot."""
        binds = [
            ("/dev", root / "dev"),
            ("/proc", root / "proc"),
            ("/sys", root / "sys"),
            (spec.profile.resolve(), root / "tuxiso/profile"),
            ((spec.work_dir / "mkarchiso").resolve(), root / "tuxiso/work"),
            (spec.out_dir.resolve(), root / "tuxiso/out"),
        ]
        lines = ["set -e"]
        for src, dst in binds:
            dst.mkdir(parents=True, exist_ok=True)
            lines.append(f"mount --bind {shlex.quote(str(src))} {shlex.quote(str(dst))}")
        if os.path.isfile("/etc/resolv.conf") and (root / "etc").is_dir():
            shutil.copyfile("/etc/resolv.conf", root / "etc/resolv.conf")
        return "\n".join(lines)

    def _prefix(self, spec: BuildSpec, root: Path, cmd: List[str]) -> List[str]:
        """Wrap a command to run inside the bootstrap rootfs."""
        inner = " ".join(shlex.quote(arg) for arg in cmd)
        proot = shutil.which("proot")
        if proot:
            return [
                proot, "-r", str(root), "-0",
                "-b", "/dev", "-b", "/proc", "-b", "/sys",
                "-b", f"{spec.profile.resolve()}:{CONTAINER_PROFILE}",
                "-b", f"{(spec.work_dir / 'mkarchiso').resolve()}:{CONTAINER_WORK}",
                "-b", f"{spec.out_dir.resolve()}:{CONTAINER_OUT}",
                "-w", CONTAINER_PROFILE,
                "/bin/bash", "-lc", inner,
            ]
        unshare = shutil.which("unshare")
        if unshare:
            script = self._bind_script(spec, root)
            script += f"\nchroot {shlex.quote(str(root))} /bin/bash -lc {shlex.quote(inner)}\n"
            return [unshare, "-r", "-m", "--", "/bin/bash", "-lc", script]
        raise TuxIsoError("proot backend requires 'proot' or 'unshare' on the host")

    def prepare(self, spec: BuildSpec, emitter: EventEmitter) -> None:
        if not (shutil.which("proot") or shutil.which("unshare")):
            raise TuxIsoError(
                "'proot' or 'unshare' is required for --backend proot. "
                "On Debian/Ubuntu: sudo apt install proot; or use --backend podman."
            )
        if spec.dry_run:
            return
        root = self._download_bootstrap(spec, emitter)
        (spec.work_dir / "mkarchiso").mkdir(parents=True, exist_ok=True)
        spec.out_dir.mkdir(parents=True, exist_ok=True)
        marker = root / "usr/bin/mkarchiso"
        if not marker.is_file():
            emitter.stage("Installing archiso into bootstrap rootfs (one-time)")
            setup = [
                "/bin/bash", "-lc",
                "pacman-key --init && pacman-key --populate archlinux && "
                f"pacman -Sy --noconfirm --needed {SETUP_PACKAGES}",
            ]
            result = run_command(self._prefix(spec, root, setup), emitter, check=False)
            if result.returncode != 0:
                raise TuxIsoError("Failed to install archiso into bootstrap rootfs")
        # Local repo path inside the rootfs bind mounts
        conf = spec.profile / spec.pacman_conf
        if conf.is_file():
            text = conf.read_text(errors="replace")
            host_server = "file://" + str((spec.profile / "local_repo").resolve())
            patched = text.replace(host_server, f"file://{CONTAINER_PROFILE}/local_repo")
            if patched != text:
                conf.write_text(patched, encoding="utf-8")

    def command(self, spec: BuildSpec) -> List[str]:
        root = self._rootfs(spec)
        work = spec.work_dir / "mkarchiso"
        work.mkdir(parents=True, exist_ok=True)
        spec.out_dir.mkdir(parents=True, exist_ok=True)
        mk = mkarchiso_args(
            spec,
            work=Path(CONTAINER_WORK),
            out=Path(CONTAINER_OUT),
            profile=Path(CONTAINER_PROFILE),
        )
        return self._prefix(spec, root, mk)
