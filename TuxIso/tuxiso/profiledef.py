"""Safe archiso profiledef.sh parser and profile inspector.

``profiledef.sh`` is a bash script.  We source it inside a restricted bash
subshell to extract a fixed allow-list of variables (the same way mkarchiso
reads it); no untrusted text is ever passed to Python's ``eval``/``exec``.
"""

from __future__ import annotations

import os
import re
import subprocess
from dataclasses import dataclass, field
from pathlib import Path
from typing import Dict, List, Optional, Sequence

from .packages import local_repo_packages, parse_package_filename
from .util import TuxIsoError

SCALAR_KEYS = (
    "iso_name",
    "iso_label",
    "iso_publisher",
    "iso_application",
    "iso_version",
    "install_dir",
    "arch",
    "pacman_conf",
    "airootfs_image_type",
)
ARRAY_KEYS = (
    "buildmodes",
    "bootmodes",
    "airootfs_image_tool_options",
    "bootstrap_tarball_compression",
    "bootstrap_packages",
)
ASSOC_KEYS = ("file_permissions",)

DEFAULT_SCALARS = {
    "iso_name": "customiso",
    "iso_label": "ARCH_ISO",
    "iso_publisher": "TuxIso <https://archlinux.org>",
    "iso_application": "Arch Linux Live/Rescue CD",
    "iso_version": "",
    "install_dir": "arch",
    "arch": "x86_64",
    "pacman_conf": "pacman.conf",
    "airootfs_image_type": "squashfs",
}

BASH_EXTRACTOR = r'''
set -u
cd -- "$1" || exit 2
f="./$(basename -- "$1")"
# shellcheck disable=SC1090
. "$f" || exit 3
for k in ISO_KEYS; do
  declare -p "$k" >/dev/null 2>&1 || continue
  v="${!k-}"
  printf 'S\0%s\0%s\0' "$k" "$v"
done
for k in ARRAY_KEYS; do
  declare -p "$k" >/dev/null 2>&1 || continue
  if [[ "$k" == *a* ]]; then :; fi
  declare -n _tuxiso_arr="$k"
  printf 'N\0%s\0%s\0' "$k" "${#_tuxiso_arr[@]}"
  for item in "${_tuxiso_arr[@]}"; do
    printf 'A\0%s\0%s\0' "$k" "$item"
  done
done
printf 'N\0file_permissions\0%s\0' "${#file_permissions[@]-0}"
'''


def _bash_extractor() -> str:
    return (
        BASH_EXTRACTOR.replace("for k in ISO_KEYS; do", f"for k in {' '.join(SCALAR_KEYS)}; do")
        .replace("for k in ARRAY_KEYS; do", f"for k in {' '.join(ARRAY_KEYS)}; do")
        .replace('  if [[ "$k" == *a* ]]; then :; fi\n', "")
    )


def bash_source_profiledef(path: Path) -> tuple[Dict[str, str], Dict[str, List[str]], Dict[str, int]]:
    """Source ``profiledef.sh`` in a bash subshell and extract known variables.

    Returns ``(scalars, arrays, counts)``.  Only a fixed list of variable names
    is read back; arbitrary shell output is ignored.
    """
    script = _bash_extractor()
    env = {
        "PATH": os.environ.get("PATH", "/usr/bin:/bin"),
        "LANG": "C.UTF-8",
        "LC_ALL": "C.UTF-8",
    }
    for key in ("SOURCE_DATE_EPOCH", "TZ"):
        if key in os.environ:
            env[key] = os.environ[key]
    try:
        result = subprocess.run(
            ["bash", "--noprofile", "--norc", "-c", script, "tuxiso-profiledef", str(path)],
            capture_output=True,
            text=True,
            timeout=20,
            env=env,
            check=False,
        )
    except FileNotFoundError:
        return _fallback_parse(path)
    except subprocess.TimeoutExpired as exc:
        raise TuxIsoError(f"Timed out sourcing {path}") from exc

    if result.returncode != 0:
        raise TuxIsoError(
            f"Could not source {path} (bash exit {result.returncode}): "
            f"{result.stderr.strip().splitlines()[-1] if result.stderr.strip() else 'unknown error'}"
        )

    scalars: Dict[str, str] = {}
    arrays: Dict[str, List[str]] = {}
    counts: Dict[str, int] = {}
    parts = result.stdout.split("\0")
    i = 0
    while i + 2 < len(parts):
        kind, key, value = parts[i], parts[i + 1], parts[i + 2]
        i += 3
        if kind == "S" and key in SCALAR_KEYS:
            scalars[key] = value
        elif kind == "A" and key in ARRAY_KEYS:
            arrays.setdefault(key, []).append(value)
        elif kind == "N" and (key in ARRAY_KEYS or key in ASSOC_KEYS):
            try:
                counts[key] = int(value)
            except ValueError:
                pass
    return scalars, arrays, counts


def _fallback_parse(path: Path) -> tuple[Dict[str, str], Dict[str, List[str]], Dict[str, int]]:
    """Minimal non-eval fallback used if bash is unavailable."""
    text = path.read_text(errors="replace")
    scalars: Dict[str, str] = {}
    arrays: Dict[str, List[str]] = {}
    counts: Dict[str, int] = {}
    for key in SCALAR_KEYS:
        m = re.search(rf"^\s*{key}=([\"'])(.*?)\1", text, re.M)
        if m:
            scalars[key] = m.group(2)
    for key in ARRAY_KEYS:
        m = re.search(rf"^\s*{key}=\((.*?)\)", text, re.M | re.S)
        if m:
            arrays[key] = re.findall(r"[\"']([^\"']*)[\"']", m.group(1))
    counts["file_permissions"] = text.count('["')
    return scalars, arrays, counts


def parse_packages_file(path: Path) -> List[str]:
    """Read an archiso ``packages.<arch>`` list (one package per line)."""
    if not path.is_file():
        return []
    packages: List[str] = []
    for raw in path.read_text(errors="replace").splitlines():
        line = raw.split("#", 1)[0].strip()
        if line and not line.startswith(("-", "+")):
            packages.append(line.split()[0])
    # Preserve order, remove duplicates
    return list(dict.fromkeys(packages))


def parse_pacman_conf(path: Path) -> Dict:
    """Inspect enabled repositories and local file:// servers in pacman.conf."""
    repos: List[str] = []
    local_repos: List[str] = []
    current: Optional[str] = None
    if path.is_file():
        for raw in path.read_text(errors="replace").splitlines():
            line = raw.strip()
            if not line or line.startswith("#"):
                continue
            sec = re.match(r"^\[([^\]]+)\]$", line)
            if sec:
                current = sec.group(1)
                if current != "options":
                    repos.append(current)
                continue
            if current and re.match(r"^Server\s*=\s*file://", line, re.I):
                local_repos.append(current)
    return {
        "repos": repos,
        "multilib_enabled": "multilib" in repos,
        "local_repos": list(dict.fromkeys(local_repos)),
    }


def estimate_iso_name(scalars: Dict[str, str]) -> str:
    values = {**DEFAULT_SCALARS, **scalars}
    name = values["iso_name"] or "customiso"
    version = values["iso_version"] or "rolling"
    arch = values["arch"] or "x86_64"
    return f"{name}-{version}-{arch}.iso"


@dataclass
class ProfileInfo:
    path: Path
    scalars: Dict[str, str] = field(default_factory=dict)
    arrays: Dict[str, List[str]] = field(default_factory=dict)
    counts: Dict[str, int] = field(default_factory=dict)
    packages: List[str] = field(default_factory=list)
    bootstrap_packages: List[str] = field(default_factory=list)
    local_packages: List[str] = field(default_factory=list)
    missing_paths: List[str] = field(default_factory=list)
    pacman_conf_info: Dict = field(default_factory=dict)
    estimated_iso: str = ""

    @property
    def arch(self) -> str:
        return self.scalars.get("arch") or "x86_64"

    @property
    def image_type(self) -> str:
        return self.scalars.get("airootfs_image_type") or "squashfs"

    @property
    def multilib_enabled(self) -> bool:
        return bool(self.pacman_conf_info.get("multilib_enabled"))

    @property
    def needs_multilib(self) -> bool:
        return any(p.startswith("lib32-") for p in self.packages)

    @property
    def bootmodes(self) -> List[str]:
        return self.arrays.get("bootmodes", [])

    @property
    def buildmodes(self) -> List[str]:
        return self.arrays.get("buildmodes", ["iso"]) or ["iso"]

    def to_dict(self) -> Dict:
        return {
            "path": str(self.path),
            "iso_name": self.scalars.get("iso_name", ""),
            "iso_label": self.scalars.get("iso_label", ""),
            "iso_publisher": self.scalars.get("iso_publisher", ""),
            "iso_application": self.scalars.get("iso_application", ""),
            "iso_version": self.scalars.get("iso_version", ""),
            "install_dir": self.scalars.get("install_dir", ""),
            "arch": self.arch,
            "pacman_conf": self.scalars.get("pacman_conf", "pacman.conf"),
            "airootfs_image_type": self.image_type,
            "buildmodes": self.buildmodes,
            "bootmodes": self.bootmodes,
            "file_permissions_count": self.counts.get("file_permissions", 0),
            "package_count": len(self.packages),
            "packages": self.packages,
            "bootstrap_package_count": len(self.bootstrap_packages),
            "local_repo_packages": self.local_packages,
            "pacman_conf": self.pacman_conf_info,
            "needs_multilib": self.needs_multilib,
            "multilib_enabled": self.multilib_enabled,
            "missing_required_paths": self.missing_paths,
            "estimated_iso_name": self.estimated_iso,
        }


REQUIRED_PATHS = ("profiledef.sh", "airootfs", "pacman.conf")
BOOT_PATHS = ("efiboot", "syslinux", "grub")


def inspect_profile(profile: Path) -> ProfileInfo:
    """Inspect an archiso profile directory (read-only)."""
    profile = Path(profile).expanduser().resolve()
    profiledef = profile / "profiledef.sh"
    if not profiledef.is_file():
        raise TuxIsoError(
            f"No profiledef.sh found in {profile}. "
            "Point TuxIso at an archiso profile directory, archive, or GitHub URL."
        )

    scalars, arrays, counts = bash_source_profiledef(profiledef)
    info = ProfileInfo(
        path=profile,
        scalars=scalars,
        arrays=arrays,
        counts=counts,
        estimated_iso=estimate_iso_name(scalars),
    )
    info.packages = parse_packages_file(profile / f"packages.{info.arch}")
    if not info.packages:
        info.packages = parse_packages_file(profile / "packages.x86_64")
    info.bootstrap_packages = parse_packages_file(profile / f"bootstrap_packages.{info.arch}")
    if not info.bootstrap_packages:
        info.bootstrap_packages = parse_packages_file(profile / "bootstrap_packages")

    local_files = local_repo_packages(profile / "local_repo") + local_repo_packages(profile / "airootfs")
    info.local_packages = sorted(set(local_files))
    info.pacman_conf_info = parse_pacman_conf(profile / (scalars.get("pacman_conf") or "pacman.conf"))

    missing = [p for p in REQUIRED_PATHS if not (profile / p).exists()]
    if not any((profile / p).exists() for p in BOOT_PATHS):
        missing.append("bootloader directory (efiboot/, syslinux/, or grub/)")
    info.missing_paths = missing
    return info
