"""Environment diagnostics for TuxIso (``tuxiso doctor``)."""

from __future__ import annotations

import glob
import os
import platform
import re
import shutil
import subprocess
from pathlib import Path
from typing import Dict, List, Optional

from .util import human_size, which

NATIVE_PACKAGES = (
    ("archiso", "mkarchiso"),
    ("pacman", "pacman"),
    ("mtools", "mcopy"),
    ("libisoburn", "xorriso"),
    ("squashfs-tools", "mksquashfs"),
    ("dosfstools", "mkfs.vfat"),
    ("erofs-utils", "mkfs.erofs"),
)
OPTIONAL_TOOLS = ("git", "zstd", "repo-add", "makepkg", "yay", "paru", "sudo", "pkexec",
                  "podman", "docker", "proot", "unshare", "losetup", "sha256sum")

MIN_FREE_BYTES = 8 * 1024**3  # 8 GiB


def detect_distro() -> Dict[str, str]:
    info = {"id": "unknown", "name": platform.system(), "id_like": "", "arch": platform.machine()}
    try:
        text = Path("/etc/os-release").read_text(errors="replace")
        for line in text.splitlines():
            if "=" not in line:
                continue
            key, value = line.split("=", 1)
            value = value.strip().strip('"').strip("'")
            if key in ("ID", "NAME", "ID_LIKE"):
                info[key.lower()] = value
    except OSError:
        pass
    blob = f"{info['id']} {info['id_like']}".lower()
    if any(x in blob for x in ("arch", "manjaro", "endeavouros", "cachyos", "garuda")):
        info["family"] = "arch"
    elif any(x in blob for x in ("debian", "ubuntu", "linuxmint", "pop")):
        info["family"] = "debian"
    elif any(x in blob for x in ("fedora", "rhel", "centos", "opensuse")):
        info["family"] = "fedora"
    else:
        info["family"] = "other"
    return info


def _first_line(cmd: List[str], timeout: int = 5) -> str:
    try:
        result = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, check=False)
        out = (result.stdout or result.stderr).strip()
        return out.splitlines()[0] if out else ""
    except (OSError, subprocess.TimeoutExpired):
        return ""


def check_loop_devices() -> Dict:
    dev_paths = sorted(glob.glob("/dev/loop[0-9]*"))
    free_loop = ""
    losetup = which("losetup")
    if losetup:
        free_loop = _first_line([losetup, "-f"])
        if "no such" in free_loop.lower() or "failed" in free_loop.lower():
            free_loop = ""
    module_loaded = False
    try:
        module_loaded = "loop" in Path("/proc/modules").read_text().splitlines()[:200] or any(
            line.startswith("loop ") for line in Path("/proc/modules").read_text().splitlines()
        )
    except OSError:
        pass
    usable = bool(dev_paths or (free_loop and free_loop.startswith("/dev/loop")))
    return {
        "available": usable,
        "device_count": len(dev_paths),
        "free_device": free_loop,
        "kernel_module_loaded": module_loaded,
        "hint": (
            ""
            if usable
            else "No loop devices: try 'sudo modprobe loop', use airootfs_image_type=erofs/squashfs, "
                 "or run 'tuxiso build -m bootstrap' / use a container with loop access."
        ),
    }


def check_privilege() -> Dict:
    is_root = hasattr(os, "geteuid") and os.geteuid() == 0
    sudo_nopass = False
    sudo_available = which("sudo") is not None
    if not is_root and sudo_available:
        try:
            result = subprocess.run(
                ["sudo", "-n", "true"], capture_output=True, timeout=3, check=False,
                stdin=subprocess.DEVNULL,
            )
            sudo_nopass = result.returncode == 0
        except (OSError, subprocess.TimeoutExpired):
            pass
    return {
        "is_root": is_root,
        "sudo_available": sudo_available,
        "sudo_passwordless": sudo_nopass,
        "pkexec_available": which("pkexec") is not None,
        "unshare": which("unshare") is not None,
        "native_mkarchiso_possible": is_root or sudo_nopass,
    }


def check_backends() -> Dict[str, Dict]:
    return {
        "native": {
            "available": which("mkarchiso") is not None,
            "note": "Runs mkarchiso directly (root, passwordless sudo, or unshare user namespaces).",
        },
        "podman": {
            "available": which("podman") is not None,
            "image": "archlinux:latest",
            "note": "Rootless Arch container; no host Arch packages required.",
        },
        "docker": {
            "available": which("docker") is not None,
            "image": "archlinux:latest",
            "note": "Arch container via Docker daemon.",
        },
        "proot": {
            "available": which("proot") is not None or which("unshare") is not None,
            "note": "Arch bootstrap rootfs via proot/unshare (slowest, no daemon needed).",
        },
    }


def run_doctor(work_dir: Optional[Path] = None) -> Dict:
    distro = detect_distro()
    deps = []
    for pkg, binary in NATIVE_PACKAGES:
        found = which(binary)
        deps.append({"package": pkg, "binary": binary, "found": found, "ok": found is not None})
    optional = {name: (which(name) or "") for name in OPTIONAL_TOOLS}

    mkarchiso_version = ""
    if which("mkarchiso"):
        mkarchiso_version = _first_line(["mkarchiso", "-v"], timeout=5)

    for check_path in (work_dir, Path.cwd(), Path.home()):
        try:
            disk = shutil.disk_usage(str(check_path))
            break
        except OSError:
            continue
    else:
        disk = shutil.disk_usage("/")

    free_gb = disk.free / (1024**3)
    loops = check_loop_devices()
    privilege = check_privilege()
    backends = check_backends()
    native_ready = all(d["ok"] for d in deps) and (privilege["is_root"] or privilege["sudo_passwordless"] or privilege["unshare"])

    if distro["family"] == "arch":
        recommended = "native" if native_ready else (
            "podman" if backends["podman"]["available"] else
            "docker" if backends["docker"]["available"] else "native"
        )
    else:
        recommended = (
            "podman" if backends["podman"]["available"] else
            "docker" if backends["docker"]["available"] else
            "proot" if backends["proot"]["available"] else "native"
        )

    warnings: List[str] = []
    if disk.free < MIN_FREE_BYTES:
        warnings.append(f"Less than 8 GiB free disk space ({human_size(disk.free)}); ISO builds usually need 8–20 GiB.")
    if not loops["available"]:
        warnings.append(loops["hint"])
    if not all(d["ok"] for d in deps):
        missing = [d["package"] for d in deps if not d["ok"]]
        if distro["family"] == "arch":
            warnings.append("Install missing native packages: sudo pacman -S --needed " + " ".join(missing))
        else:
            warnings.append("Non-Arch host: use --backend " + recommended + " (Arch container / bootstrap).")
    if not privilege["native_mkarchiso_possible"] and not privilege["unshare"]:
        warnings.append("No root/sudo or unshare; use --backend podman/docker/proot.")

    return {
        "distro": distro,
        "dependencies": deps,
        "optional_tools": optional,
        "mkarchiso_version": mkarchiso_version,
        "privilege": privilege,
        "loop_devices": loops,
        "disk": {
            "path": str(check_path or Path.cwd()),
            "total": disk.total,
            "used": disk.used,
            "free": disk.free,
            "free_human": human_size(disk.free),
            "warning_threshold": MIN_FREE_BYTES,
            "low_space": disk.free < MIN_FREE_BYTES,
        },
        "backends": backends,
        "recommended_backend": recommended,
        "warnings": warnings,
        "ok": len(warnings) == 0,
    }


def format_doctor_text(report: Dict) -> str:
    lines = ["TuxIso doctor", f"  OS: {report['distro'].get('name')} ({report['distro'].get('id')}, {report['distro'].get('arch')})"]
    lines.append(f"  Recommended backend: {report['recommended_backend']}")
    lines.append("  Dependencies:")
    for dep in report["dependencies"]:
        status = "OK" if dep["ok"] else "MISSING"
        lines.append(f"    [{status:7}] {dep['package']:<16} ({dep['binary']})")
    lines.append(f"  mkarchiso version: {report['mkarchiso_version'] or 'not installed'}")
    priv = report["privilege"]
    lines.append(
        f"  Privileges: root={priv['is_root']}, sudo={priv['sudo_available']}, "
        f"passwordless sudo={priv['sudo_passwordless']}, unshare={priv['unshare']}"
    )
    loops = report["loop_devices"]
    lines.append(
        f"  Loop devices: {loops['device_count']} nodes, free='{loops['free_device']}', "
        f"module_loaded={loops['kernel_module_loaded']}"
    )
    lines.append(
        f"  Disk space: {report['disk']['free_human']} free at {report['disk']['path']} "
        f"(warn below 8 GiB)"
    )
    lines.append("  Backends:")
    for name, info in report["backends"].items():
        lines.append(f"    {name:<8}: {'available' if info['available'] else 'unavailable'} — {info['note']}")
    if report["warnings"]:
        lines.append("  Warnings:")
        for warning in report["warnings"]:
            lines.append(f"    - {warning}")
    else:
        lines.append("  All checks passed.")
    return "\n".join(lines)
