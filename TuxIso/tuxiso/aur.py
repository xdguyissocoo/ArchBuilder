"""Optional AUR build helper for ``--missing-aur build``.

Builds AUR packages unprivileged (makepkg refuses to run as root), drops the
resulting ``*.pkg.tar.*`` into the *staged* local_repo, and regenerates its
pacman database.  The user's original profile is never modified.
"""

from __future__ import annotations

import os
import shutil
import subprocess
from pathlib import Path
from typing import List, Optional, Sequence, Tuple

from .staging import update_local_repo_db
from .util import EventEmitter, TuxIsoError

AUR_BASE = "https://aur.archlinux.org"


def _unprivileged_user() -> Optional[int]:
    if hasattr(os, "geteuid") and os.geteuid() == 0:
        return 65534  # nobody
    return None


def _run(cmd: Sequence[str], *, cwd: Path, emitter: EventEmitter, unprivileged: bool = True) -> subprocess.CompletedProcess:
    kwargs = dict(cwd=str(cwd), capture_output=True, text=True, check=False, timeout=1800)
    uid = _unprivileged_user() if unprivileged else None
    if uid is not None:
        kwargs["user"] = uid
        kwargs["group"] = uid
    emitter.log("$ " + " ".join(cmd))
    result = subprocess.run(list(cmd), **kwargs)
    for line in (result.stdout or "").splitlines():
        emitter.log(line)
    if result.returncode != 0:
        for line in (result.stderr or "").splitlines():
            emitter.warning(line)
    return result


def build_aur_packages(
    names: Sequence[str],
    local_repo: Path,
    work_dir: Path,
    *,
    emitter: Optional[EventEmitter] = None,
    use_helper: bool = True,
) -> Tuple[List[str], List[str]]:
    """Build AUR packages into ``local_repo``; return ``(built, failed)``."""
    emitter = emitter or EventEmitter()
    names = list(dict.fromkeys(names))
    local_repo = Path(local_repo).resolve()
    work_dir = Path(work_dir).resolve()
    aur_root = work_dir / "aur-build"
    aur_root.mkdir(parents=True, exist_ok=True)
    local_repo.mkdir(parents=True, exist_ok=True)

    uid = _unprivileged_user()
    if uid is not None:
        # makepkg runs as nobody; allow writing to our scratch/local repo dirs.
        for path in (work_dir, aur_root, local_repo):
            try:
                os.chmod(path, 0o777)
            except OSError:
                pass

    helper = None
    if use_helper:
        for candidate in ("paru", "yay"):
            if shutil.which(candidate):
                helper = shutil.which(candidate)
                break

    built: List[str] = []
    failed: List[str] = []

    if helper:
        emitter.stage(f"Building AUR packages with {Path(helper).name}")
        # Build into a dedicated pkgdir, then collect the resulting packages.
        builddir = aur_root / "helper"
        builddir.mkdir(parents=True, exist_ok=True)
        if uid is not None:
            os.chmod(builddir, 0o777)
        result = _run(
            [helper, "-S", "--noconfirm", "--noremove", "--builddir", str(builddir), *names],
            cwd=aur_root, emitter=emitter,
        )
        for pkg in builddir.rglob("*.pkg.tar.*"):
            if pkg.is_file() and not pkg.name.endswith(".sig"):
                shutil.copy2(pkg, local_repo / pkg.name)
        for name in names:
            if any(p.name.startswith(name + "-") for p in local_repo.glob("*.pkg.tar.*")):
                built.append(name)
            elif result.returncode != 0:
                failed.append(name)
        if not failed:
            update_local_repo_db(local_repo)
            return built, failed
        emitter.warning(f"{Path(helper).name} could not build all packages; falling back to git + makepkg")

    git = shutil.which("git")
    makepkg = shutil.which("makepkg")
    if not git or not makepkg:
        raise TuxIsoError(
            "--missing-aur build requires makepkg and git (Arch Linux packages 'base-devel' and 'git'), "
            "or an AUR helper (yay/paru). Consider --missing-aur skip instead."
        )

    for name in names:
        if any(p.name.startswith(name + "-") for p in local_repo.glob("*.pkg.tar.*")):
            built.append(name)
            continue
        emitter.stage(f"Building AUR package: {name}")
        src = aur_root / name
        if src.exists():
            shutil.rmtree(src)
        clone = _run([git, "clone", "--depth", "1", f"{AUR_BASE}/{name}.git", str(src)],
                     cwd=aur_root, emitter=emitter)
        if clone.returncode != 0:
            emitter.warning(f"AUR clone failed for {name} (not in AUR or network unavailable?)")
            failed.append(name)
            continue
        if uid is not None:
            os.chmod(src, 0o777)
        cmd = [makepkg, "--noconfirm", "--clean"]
        if shutil.which("sudo") or uid is not None:
            # -s uses sudo/pacman to install missing build deps.
            cmd.insert(1, "-s")
        result = _run(cmd, cwd=src, emitter=emitter)
        packages = [p for p in src.glob("*.pkg.tar.*") if not p.name.endswith(".sig")]
        if result.returncode != 0 or not packages:
            emitter.warning(f"makepkg failed for {name}")
            failed.append(name)
            continue
        for pkg in packages:
            shutil.copy2(pkg, local_repo / pkg.name)
        built.append(name)

    if built:
        update_local_repo_db(local_repo)
    return built, failed
