"""Package classification: official repos, local packages, AUR/missing.

Uses the host's pacman sync database when available (``pacman -Sl`` /
``pacman -Sp`` dry-run) and never downloads or installs anything here.
"""

from __future__ import annotations

import re
import shutil
import subprocess
from dataclasses import dataclass, field
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Sequence, Set

PKG_FILE_RE = re.compile(r"^(?P<base>.+)\.pkg\.tar(?:\.(?:zst|xz|gz|bz2|lz4|lz|Z))?$")
PKG_ARCH_RE = re.compile(r"^[a-z0-9_]+$")
PKG_REL_RE = re.compile(r"^\d+")

# Common AUR-only names seen in real-world archiso profiles (informational hint
# when no pacman sync DB is available on the host, e.g. non-Arch systems).
COMMON_AUR_HINTS = frozenset(
    {
        "calamares",
        "calamares-git",
        "yay",
        "yay-bin",
        "paru",
        "paru-bin",
        "trizen",
        "archlinuxcn-keyring",
        "chaotic-AUR-keyring",
        "distrobox",
        "bottles",
        "winetricks",
        "rustup",
        "zed",
        "zed-editor",
        "fastfetch-bin",
        "google-chrome",
        "visual-studio-code-bin",
        "torch",
    }
)


def parse_package_filename(filename: str) -> Optional[str]:
    """Extract the package name from ``name-ver-rel-arch.pkg.tar.zst``."""
    name = filename.strip()
    if name.endswith(".sig"):
        name = name[:-4]
    match = PKG_FILE_RE.match(name)
    if not match:
        return None
    base = match.group("base")
    parts = base.rsplit("-", 3)
    if len(parts) != 4:
        return None
    pkgname, _pkgver, pkgrel, arch = parts
    if not pkgname or not PKG_ARCH_RE.match(arch) or not PKG_REL_RE.match(pkgrel):
        return None
    return pkgname


def local_repo_packages(directory: Path) -> List[str]:
    """List package names available in a local repo directory."""
    directory = Path(directory)
    if not directory.is_dir():
        return []
    names: Set[str] = set()
    for entry in directory.iterdir():
        if not entry.is_file():
            continue
        parsed = parse_package_filename(entry.name)
        if parsed:
            names.add(parsed)
    return sorted(names)


@dataclass
class SyncDatabase:
    available: bool = False
    names: Set[str] = field(default_factory=set)
    repo_by_name: Dict[str, str] = field(default_factory=dict)
    method: str = "none"
    error: str = ""


def query_sync_db(
    pacman_conf: Optional[Path] = None,
    *,
    pacman_cmd: str = "pacman",
    candidates: Sequence[str] = (),
) -> SyncDatabase:
    """Query official Arch repository package names via pacman (read-only)."""
    binary = shutil.which(pacman_cmd)
    db = SyncDatabase()
    if binary is None:
        db.error = f"'{pacman_cmd}' not found on this host"
        return db

    base_cmd = [binary]
    if pacman_conf and Path(pacman_conf).is_file():
        base_cmd += ["--config", str(Path(pacman_conf).resolve())]

    # Preferred: full sync listing (includes repo names).
    try:
        result = subprocess.run(
            base_cmd + ["-Sl"], capture_output=True, text=True, timeout=60, check=False
        )
        if result.returncode == 0:
            for line in result.stdout.splitlines():
                parts = line.split()
                if len(parts) < 3 or "/" not in parts[0]:
                    continue
                repo, pkgname = parts[0].split("/", 1)
                db.names.add(pkgname)
                db.repo_by_name[pkgname] = repo
            db.available = True
            db.method = "pacman -Sl"
            return db
        db.error = result.stderr.strip().splitlines()[-1] if result.stderr.strip() else "pacman -Sl failed"
    except (OSError, subprocess.TimeoutExpired) as exc:
        db.error = str(exc)

    # Fallback: dry-run resolution of exact targets (handles virtual provides too).
    if candidates:
        try:
            result = subprocess.run(
                base_cmd + ["-Sp", "--print-format", "%n", "--", *candidates],
                capture_output=True,
                text=True,
                timeout=60,
                check=False,
            )
            resolved = {line.strip().split("/")[-1] for line in result.stdout.splitlines() if line.strip()}
            if resolved:
                db.names = resolved
                db.available = True
                db.method = "pacman -Sp --print-format"
                db.error = ""
                return db
        except (OSError, subprocess.TimeoutExpired) as exc:
            db.error = str(exc)
    return db


@dataclass
class PackageAnalysis:
    official: List[str] = field(default_factory=list)
    local: List[str] = field(default_factory=list)
    likely_aur: List[str] = field(default_factory=list)
    unknown: List[str] = field(default_factory=list)
    multilib_needed: bool = False
    multilib_enabled: bool = False
    db_available: bool = False
    db_method: str = "none"
    db_error: str = ""
    warnings: List[str] = field(default_factory=list)

    @property
    def actionable_missing(self) -> List[str]:
        """Packages that are AUR / unavailable from enabled official repos."""
        return self.likely_aur + self.unknown

    def to_dict(self) -> Dict:
        return {
            "official": self.official,
            "local": self.local,
            "likely_aur": self.likely_aur,
            "unknown": self.unknown,
            "missing": self.actionable_missing,
            "multilib_needed": self.multilib_needed,
            "multilib_enabled": self.multilib_enabled,
            "db_available": self.db_available,
            "db_method": self.db_method,
            "db_error": self.db_error,
            "warnings": self.warnings,
        }


def classify_packages(
    requested: Iterable[str],
    *,
    local_names: Iterable[str] = (),
    sync_db: Optional[SyncDatabase] = None,
    multilib_enabled: bool = True,
    aur_hints: Iterable[str] = COMMON_AUR_HINTS,
) -> PackageAnalysis:
    """Classify requested packages into official / local / likely-AUR / unknown."""
    sync_db = sync_db or SyncDatabase()
    local_set = set(local_names)
    official_set = sync_db.names
    hints = set(aur_hints)
    analysis = PackageAnalysis(
        multilib_needed=any(p.startswith("lib32-") for p in requested),
        multilib_enabled=multilib_enabled,
        db_available=sync_db.available,
        db_method=sync_db.method,
        db_error=sync_db.error,
    )

    for pkg in dict.fromkeys(requested):
        pkg = pkg.strip()
        if not pkg:
            continue
        if pkg in local_set:
            analysis.local.append(pkg)
        elif pkg in official_set:
            analysis.official.append(pkg)
        elif pkg in hints:
            analysis.likely_aur.append(pkg)
        elif sync_db.available:
            # Host's pacman sync DB is present but does not know this package.
            analysis.likely_aur.append(pkg)
        else:
            analysis.unknown.append(pkg)

    if analysis.multilib_needed and not analysis.multilib_enabled:
        analysis.warnings.append(
            "lib32-* packages requested but [multilib] is disabled in pacman.conf; "
            "TuxIso will enable it in the staged work copy."
        )
    if analysis.likely_aur:
        analysis.warnings.append(
            "AUR / unavailable packages detected: " + ", ".join(analysis.likely_aur)
        )
    if not sync_db.available:
        analysis.warnings.append(
            "Host pacman sync database unavailable; could not verify official packages "
            f"({sync_db.error or 'pacman missing'})."
        )
    return analysis
