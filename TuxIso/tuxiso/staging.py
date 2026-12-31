"""Staging isolation: copy a profile, patch only the copy, never the original."""

from __future__ import annotations

import os
import re
import shutil
import subprocess
from dataclasses import dataclass, field
from pathlib import Path
from typing import Dict, List, Optional, Sequence

from .packages import PackageAnalysis, local_repo_packages
from .util import EventEmitter, TuxIsoError


def copy_profile_tree(source: Path, dest: Path) -> List[str]:
    """Copy a profile tree preserving symlinks without following them."""
    if dest.exists():
        shutil.rmtree(dest)
    shutil.copytree(source, dest, symlinks=True, copy_function=shutil.copy2)
    warnings: List[str] = []
    root = source.resolve()
    for dirpath, _dirnames, filenames in os.walk(dest, followlinks=False):
        for name in filenames:
            p = Path(dirpath) / name
            if p.is_symlink():
                target = os.readlink(p)
                if os.path.isabs(target):
                    # Typical in airootfs (e.g. /etc/localtime -> /usr/share/zoneinfo/UTC),
                    # intended for the booted live system. Just note it.
                    continue
                rel_source = Path(dirpath).relative_to(dest)
                resolved = (root / rel_source / target).resolve()
                try:
                    resolved.relative_to(root)
                except ValueError:
                    warnings.append(f"Symlink escapes original profile: {p.relative_to(dest)} -> {target}")
    return warnings


def enable_multilib(pacman_conf_text: str) -> str:
    """Uncomment ``[multilib]`` and its Include line, or append the section."""
    lines = pacman_conf_text.splitlines(keepends=True)
    nl = "\n" if pacman_conf_text.endswith("\n") else ""
    for i, line in enumerate(lines):
        if re.match(r"^\s*#\s*\[multilib\]\s*$", line):
            indent = re.match(r"^(\s*)", line).group(1)
            lines[i] = f"{indent}[multilib]\n"
            for j in range(i + 1, min(i + 5, len(lines))):
                nxt = lines[j]
                if re.match(r"^\s*#\s*Include\s*=", nxt):
                    lines[j] = re.sub(r"^(\s*)#\s*", r"\1", nxt)
                elif nxt.strip() and not nxt.lstrip().startswith("#"):
                    break
            return "".join(lines) + nl
    if re.search(r"^\s*\[multilib\]\s*$", pacman_conf_text, re.M):
        return pacman_conf_text
    addition = "\n[multilib]\nInclude = /etc/pacman.d/mirrorlist\n"
    return pacman_conf_text.rstrip("\n") + "\n" + addition


def ensure_local_repo(pacman_conf_text: str, staged_profile: Path, repo_name: str = "tuxiso-local") -> str:
    """Add/repoint a ``[tuxiso-local]`` file:// repo in staged pacman.conf."""
    server = "file://" + str((staged_profile / "local_repo").resolve())
    section = f"\n[{repo_name}]\nSigLevel = Optional TrustAll\nServer = {server}\n"
    pattern = re.compile(rf"^\[{re.escape(repo_name)}\].*?(?=^\[|\Z)", re.M | re.S)
    if pattern.search(pacman_conf_text):
        return pattern.sub(lambda _m: section, pacman_conf_text)
    return pacman_conf_text.rstrip("\n") + "\n" + section


def update_local_repo_db(local_repo: Path, db_name: str = "tuxiso-local") -> bool:
    """Regenerate pacman local repo database with ``repo-add`` if available."""
    local_repo = Path(local_repo)
    packages = sorted(local_repo.glob("*.pkg.tar.*"))
    packages = [p for p in packages if not p.name.endswith(".sig")]
    if not packages:
        return False
    repo_add = shutil.which("repo-add")
    if not repo_add:
        raise TuxIsoError("repo-add not found (part of 'pacman'); cannot build local repo database")
    for stale in local_repo.glob(f"{db_name}.db.*"):
        stale.unlink()
    for stale in local_repo.glob(f"{db_name}.files.*"):
        stale.unlink()
    db_path = local_repo / f"{db_name}.db.tar.gz"
    subprocess.run(
        [repo_add, "-n", str(db_path), *(str(p) for p in packages)],
        check=True, capture_output=True, text=True,
    )
    return True


@dataclass
class StagingResult:
    profile: Path
    work_dir: Path
    analysis: PackageAnalysis
    patches: List[str] = field(default_factory=list)
    removed_packages: List[str] = field(default_factory=list)
    warnings: List[str] = field(default_factory=list)

    def to_dict(self) -> Dict:
        return {
            "profile": str(self.profile),
            "work_dir": str(self.work_dir),
            "patches": self.patches,
            "removed_packages": self.removed_packages,
            "warnings": self.warnings,
            "analysis": self.analysis.to_dict(),
        }


def stage_profile(
    source: Path,
    work_dir: Path,
    analysis: PackageAnalysis,
    *,
    enable_multilib: bool = True,
    add_local_repo: bool = True,
    drop_missing: bool = True,
    arch: str = "x86_64",
    emitter: Optional[EventEmitter] = None,
) -> StagingResult:
    """Stage a profile into ``work_dir/profile`` and patch ONLY that copy.

    Patch operations performed:
      * enable ``[multilib]`` when lib32-* packages are requested
      * add/repoint ``[tuxiso-local]`` for staged local_repo packages
      * regenerate local repo database
      * remove unresolved AUR/missing packages from staged packages.<arch>
    """
    emitter = emitter or EventEmitter()
    source = Path(source).expanduser().resolve()
    work_dir = Path(work_dir).expanduser().resolve()
    work_dir.mkdir(parents=True, exist_ok=True)
    staged = work_dir / "profile"
    emitter.stage("Staging profile into isolated work copy")
    warnings = copy_profile_tree(source, staged)

    result = StagingResult(profile=staged, work_dir=work_dir, analysis=analysis, warnings=warnings)
    for warning in warnings:
        emitter.warning(warning)

    conf_rel = "pacman.conf"
    # Prefer the same pacman_conf name the profile uses.
    profiledef = staged / "profiledef.sh"
    if profiledef.is_file():
        m = re.search(r'^\s*pacman_conf=(["\'])(.+?)\1', profiledef.read_text(errors="replace"), re.M)
        if m:
            conf_rel = m.group(2)
    conf_path = staged / conf_rel

    local_pkgs = local_repo_packages(staged / "local_repo") + local_repo_packages(staged / "airootfs")
    patched = conf_path.read_text(errors="replace") if conf_path.is_file() else "[options]\n"

    if enable_multilib and analysis.multilib_needed and not analysis.multilib_enabled:
        patched = enable_multilib(patched)
        result.patches.append(f"enabled [multilib] in staged {conf_rel} for lib32-* packages")

    if add_local_repo and local_pkgs:
        patched = ensure_local_repo(patched, staged)
        result.patches.append(f"added [tuxiso-local] pointing at staged local_repo ({len(local_pkgs)} packages)")
        try:
            if update_local_repo_db(staged / "local_repo"):
                result.patches.append("regenerated staged local_repo/tuxiso-local.db.tar.gz")
        except TuxIsoError as exc:
            result.warnings.append(str(exc))
            emitter.warning(str(exc))

    if patched != (conf_path.read_text(errors="replace") if conf_path.is_file() else None):
        conf_path.write_text(patched, encoding="utf-8")

    if drop_missing and analysis.actionable_missing:
        pkg_file = staged / f"packages.{arch}"
        if pkg_file.is_file():
            lines = pkg_file.read_text(errors="replace").splitlines()
            missing = set(analysis.actionable_missing)
            kept = [line for line in lines if line.split("#", 1)[0].strip() not in missing]
            result.removed_packages = sorted(missing)
            pkg_file.write_text("\n".join(kept) + "\n", encoding="utf-8")
            result.patches.append(
                f"removed {len(result.removed_packages)} unresolved AUR/missing package(s) "
                f"from staged packages.{arch}"
            )
        else:
            result.warnings.append(f"No packages.{arch} in staged profile; cannot filter missing packages")

    return result
