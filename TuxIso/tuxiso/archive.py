"""Safe archive extraction and remote profile acquisition.

Protects against path traversal (``../``), absolute paths, zip-slip, symlinks
escaping the extraction root, device/FIFO entries, and decompression bombs.
"""

from __future__ import annotations

import os
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path, PurePosixPath
from typing import List, Optional

from .util import EventEmitter, TuxIsoError

ARCHIVE_SUFFIXES = (
    ".tar.gz", ".tgz", ".tar.zst", ".tzst", ".tar.xz", ".txz",
    ".tar.bz2", ".tbz2", ".tar.lz4", ".tar", ".zip",
)
MAX_EXTRACT_BYTES = 4 * 1024**3  # 4 GiB cap
MAX_DOWNLOAD_BYTES = 512 * 1024**2  # 512 MiB cap
MAX_ENTRIES = 200_000

GITHUB_RE = re.compile(
    r"^https?://(?:www\.)?github\.com/(?P<owner>[A-Za-z0-9_.-]+)/(?P<repo>[A-Za-z0-9_.-]+?)"
    r"(?:\.git)?(?P<rest>/.*)?$",
    re.I,
)
CODELOAD_RE = re.compile(
    r"^https?://codeload\.github\.com/(?P<owner>[A-Za-z0-9_.-]+)/(?P<repo>[A-Za-z0-9_.-]+)"
    r"/(?:tar\.gz|zip)/(?P<ref>[^/]+)$",
    re.I,
)


def is_archive(path: str) -> bool:
    lowered = path.lower().split("?", 1)[0].rstrip("/")
    return any(lowered.endswith(s) for s in ARCHIVE_SUFFIXES)


def is_url(spec: str) -> bool:
    return spec.startswith(("http://", "https://"))


def _contained(root: Path, candidate: Path) -> bool:
    root = root.resolve()
    try:
        candidate.resolve().relative_to(root)
        return True
    except ValueError:
        return False


def safe_member_path(root: Path, name: str) -> Path:
    """Validate a single archive member name against traversal attacks."""
    if not name or "\0" in name or "\\" in name:
        raise TuxIsoError(f"Unsafe archive entry name: {name!r}")
    posix = PurePosixPath(name)
    if posix.is_absolute() or (len(name) >= 2 and name[1] == ":"):
        raise TuxIsoError(f"Absolute path in archive rejected: {name!r}")
    if any(part in ("..", "") for part in posix.parts):
        # Leading "./" is common and safe; tolerate it specifically.
        stripped = name.lstrip("./")
        if not stripped or ".." in PurePosixPath(stripped).parts:
            raise TuxIsoError(f"Path traversal in archive rejected: {name!r}")
        posix = PurePosixPath(stripped)
        if posix.is_absolute():
            raise TuxIsoError(f"Absolute path in archive rejected: {name!r}")
    target = root.joinpath(*posix.parts)
    if not _contained(root, target):
        raise TuxIsoError(f"Archive entry escapes extraction root: {name!r}")
    return target


def _validate_link(root: Path, member_name: str, linkname: str, *, hardlink: bool) -> None:
    if not linkname or "\0" in linkname or PurePosixPath(linkname).is_absolute() or (
        len(linkname) >= 2 and linkname[1] == ":"
    ):
        raise TuxIsoError(f"Unsafe link target in archive: {member_name!r} -> {linkname!r}")
    parent = safe_member_path(root, member_name).parent
    target = (parent / linkname) if not hardlink else root / linkname.lstrip("./")
    if not _contained(root, target):
        raise TuxIsoError(f"Link escapes extraction root: {member_name!r} -> {linkname!r}")


def _safe_mkdir(path: Path, root: Path) -> None:
    if not _contained(root, path):
        raise TuxIsoError(f"Archive directory escapes root: {path}")
    path.mkdir(parents=True, exist_ok=True)


def _write_regular(src, dest: Path, root: Path, *, mode: Optional[int], budget: List[int]) -> None:
    _safe_mkdir(dest.parent, root)
    if dest.is_symlink():
        raise TuxIsoError(f"Refusing to write through symlink: {dest}")
    with open(dest, "wb") as out:
        while True:
            chunk = src.read(1024 * 1024)
            if not chunk:
                break
            budget[0] -= len(chunk)
            if budget[0] < 0:
                raise TuxIsoError("Archive exceeds safe extraction size limit (4 GiB)")
            out.write(chunk)
    if mode is not None:
        try:
            os.chmod(dest, mode & 0o7777)
        except OSError:
            pass


def _open_tar(archive: Path):
    name = archive.name.lower()
    if name.endswith((".tar.zst", ".tzst")):
        try:
            from compression.zstd import ZstdDecompressor  # Python 3.14+
            import io
            with open(archive, "rb") as raw:
                stream = io.BufferedReader(ZstdDecompressor().stream_reader(raw))
                return tarfile.open(fileobj=stream, mode="r|")
        except (ImportError, AttributeError):
            zstd = shutil.which("zstd") or shutil.which("unzstd")
            if zstd is None:
                raise TuxIsoError(
                    "Reading .tar.zst needs Python 3.14+ compression.zstd or the 'zstd' binary."
                ) from None
            proc = subprocess.Popen([zstd, "-dc", str(archive)], stdout=subprocess.PIPE)
            return tarfile.open(fileobj=proc.stdout, mode="r|")
    for suffix, mode in ((".tar.gz", "r:gz"), (".tgz", "r:gz"), (".tar.xz", "r:xz"),
                         (".txz", "r:xz"), (".tar.bz2", "r:bz2"), (".tbz2", "r:bz2")):
        if name.endswith(suffix):
            return tarfile.open(archive, mode)
    return tarfile.open(archive, "r:")


def extract_archive(archive: Path, dest: Path) -> None:
    """Extract a tar/zip archive into ``dest`` with strict safety checks."""
    archive = Path(archive).expanduser().resolve()
    dest = Path(dest).expanduser().resolve()
    if not archive.is_file():
        raise TuxIsoError(f"Archive not found: {archive}")
    dest.mkdir(parents=True, exist_ok=True)
    budget = [MAX_EXTRACT_BYTES]
    count = 0

    if archive.name.lower().endswith(".zip"):
        with zipfile.ZipFile(archive) as zf:
            for info in zf.infolist():
                count += 1
                if count > MAX_ENTRIES:
                    raise TuxIsoError("Archive has too many entries")
                target = safe_member_path(dest, info.filename)
                unix_mode = info.external_attr >> 16
                if stat.S_ISLNK(unix_mode) or (info.external_attr & 0o170000) == stat.S_IFLNK:
                    raise TuxIsoError(f"Symlinks in zip archives are rejected: {info.filename!r}")
                if stat.S_ISCHR(unix_mode) or stat.S_ISBLK(unix_mode) or stat.S_ISFIFO(unix_mode):
                    raise TuxIsoError(f"Special file in archive rejected: {info.filename!r}")
                budget[0] -= info.file_size
                if budget[0] < 0:
                    raise TuxIsoError("Archive exceeds safe extraction size limit (4 GiB)")
                if info.is_dir():
                    _safe_mkdir(target, dest)
                else:
                    with zf.open(info) as src:
                        _write_regular(src, target, dest, mode=unix_mode or None, budget=budget)
    else:
        tar = _open_tar(archive)
        try:
            for member in tar:
                count += 1
                if count > MAX_ENTRIES:
                    raise TuxIsoError("Archive has too many entries")
                target = safe_member_path(dest, member.name)
                if member.isdir():
                    _safe_mkdir(target, dest)
                elif member.isreg():
                    budget[0] -= member.size
                    if budget[0] < 0:
                        raise TuxIsoError("Archive exceeds safe extraction size limit (4 GiB)")
                    src = tar.extractfile(member)
                    if src is None:
                        continue
                    with src:
                        _write_regular(src, target, dest, mode=member.mode, budget=budget)
                elif member.issym():
                    _validate_link(dest, member.name, member.linkname, hardlink=False)
                    _safe_mkdir(target.parent, dest)
                    if target.exists() or target.is_symlink():
                        target.unlink()
                    os.symlink(member.linkname, target)
                elif member.islnk():
                    _validate_link(dest, member.name, member.linkname, hardlink=True)
                    _safe_mkdir(target.parent, dest)
                    link_target = dest / member.linkname.lstrip("./")
                    if target.exists() or target.is_symlink():
                        target.unlink()
                    os.link(link_target, target)
                else:
                    raise TuxIsoError(f"Unsupported/special archive entry rejected: {member.name!r}")
        finally:
            tar.close()


def find_profile_root(root: Path, subdir: Optional[str] = None) -> Path:
    """Locate the directory containing ``profiledef.sh`` inside an extracted tree."""
    root = Path(root).resolve()
    if subdir:
        candidate = (root / subdir.lstrip("/")).resolve()
        if not _contained(root, candidate):
            raise TuxIsoError(f"--profile-dir escapes the profile root: {subdir!r}")
        if (candidate / "profiledef.sh").is_file():
            return candidate
        matches = [p for p in candidate.rglob("profiledef.sh")][:1]
        if matches:
            return matches[0].parent
        raise TuxIsoError(f"No profiledef.sh found under {candidate}")

    if (root / "profiledef.sh").is_file():
        return root
    candidates = sorted(
        (p.parent for p in root.rglob("profiledef.sh")),
        key=lambda p: (len(p.relative_to(root).parts), str(p)),
    )
    if not candidates:
        raise TuxIsoError("Archive/source does not contain a profiledef.sh (not an archiso profile)")
    return candidates[0]


def _download(url: str, dest: Path, emitter: Optional[EventEmitter] = None) -> Path:
    emitter = emitter or EventEmitter()
    emitter.log(f"Downloading {url}")
    req = urllib.request.Request(url, headers={"User-Agent": "TuxIso/1.0"})
    dest.parent.mkdir(parents=True, exist_ok=True)
    with urllib.request.urlopen(req, timeout=60) as response, open(dest, "wb") as out:
        total = 0
        while True:
            chunk = response.read(1024 * 256)
            if not chunk:
                break
            total += len(chunk)
            if total > MAX_DOWNLOAD_BYTES:
                raise TuxIsoError("Download exceeds 512 MiB safety limit")
            out.write(chunk)
    return dest


def _github_info(url: str) -> Optional[dict]:
    m = GITHUB_RE.match(url)
    if not m:
        return None
    rest = (m.group("rest") or "").strip("/")
    info = {"owner": m.group("owner"), "repo": m.group("repo"), "ref": None, "subdir": None}
    parts = rest.split("/")
    if len(parts) >= 2 and parts[0] in ("tree", "blob"):
        info["ref"] = parts[1]
        if len(parts) > 2:
            info["subdir"] = "/".join(parts[2:])
    elif len(parts) >= 3 and parts[0] == "archive":
        # /archive/refs/heads/main.tar.gz or /archive/<ref>.tar.gz
        ref = "/".join(parts[1:])
        for suffix in (".tar.gz", ".zip", ".tar.xz", ".tar.zst"):
            if ref.endswith(suffix):
                ref = ref[: -len(suffix)]
                break
        info["ref"] = ref
    elif len(parts) >= 2 and parts[0] == "releases":
        info["ref"] = None
    return info


def _clone_github(info: dict, clone_dir: Path, emitter: EventEmitter) -> Path:
    git = shutil.which("git")
    if git is None:
        raise TuxIsoError("git is required to clone a GitHub repository")
    url = f"https://github.com/{info['owner']}/{info['repo']}.git"
    cmd = [git, "clone", "--depth", "1"]
    if info["ref"] and not re.match(r"^[0-9a-f]{7,40}$", info["ref"]):
        cmd += ["--branch", info["ref"]]
    cmd += [url, str(clone_dir)]
    if clone_dir.exists():
        shutil.rmtree(clone_dir)
    proc = subprocess.run(cmd, capture_output=True, text=True, check=False, start_new_session=True)
    if proc.returncode != 0:
        raise TuxIsoError(f"git clone failed: {proc.stderr.strip().splitlines()[-1] if proc.stderr.strip() else url}")
    if info["ref"] and re.match(r"^[0-9a-f]{7,40}$", info["ref"]):
        subprocess.run([git, "-C", str(clone_dir), "checkout", info["ref"]], check=True, capture_output=True)
    return find_profile_root(clone_dir, info["subdir"])


def resolve_input(
    spec: str,
    staging_root: Path,
    *,
    profile_dir: Optional[str] = None,
    emitter: Optional[EventEmitter] = None,
) -> Path:
    """Resolve a local path, archive, or GitHub URL into a profile directory.

    For remote/archive inputs, files are placed under ``staging_root`` so the
    user's original files are never modified.
    """
    emitter = emitter or EventEmitter()
    spec = spec.strip()
    if not spec:
        raise TuxIsoError("Empty input specification")

    local = Path(spec).expanduser()
    if local.exists():
        if local.is_dir():
            return find_profile_root(local, profile_dir)
        if is_archive(str(local)):
            extract_dir = staging_root / "extracted"
            if extract_dir.exists():
                shutil.rmtree(extract_dir)
            emitter.stage("Extracting profile archive")
            extract_archive(local, extract_dir)
            return find_profile_root(extract_dir, profile_dir)
        raise TuxIsoError(f"Unsupported input file: {local} (expected an archiso profile dir or archive)")

    if not is_url(spec):
        raise TuxIsoError(f"Input not found: {spec}")

    scheme = urllib.parse.urlparse(spec).scheme
    if scheme not in ("http", "https"):
        raise TuxIsoError(f"Unsupported URL scheme: {scheme}")

    emitter.stage("Fetching remote profile")
    work = staging_root / "remote"
    work.mkdir(parents=True, exist_ok=True)

    gh = _github_info(spec)
    if gh:
        # URL-specified subdir takes precedence only when --profile-dir is absent.
        effective_subdir = profile_dir or gh["subdir"]
        gh_eff = {**gh, "subdir": effective_subdir}
        try:
            return _clone_github(gh_eff, work / "clone", emitter)
        except (TuxIsoError, OSError, subprocess.SubprocessError) as exc:
            emitter.warning(f"git clone unavailable ({exc}); trying archive download")

    suffix = ".zip" if spec.lower().endswith(".zip") else ".tar.gz"
    archive_path = work / ("download" + suffix)
    if is_archive(spec):
        _download(spec, archive_path, emitter)
    elif gh:
        ref = gh["ref"] or "HEAD"
        _download(f"https://codeload.github.com/{gh['owner']}/{gh['repo']}/tar.gz/{ref}", archive_path, emitter)
    else:
        raise TuxIsoError(
            "Unsupported URL. Use a GitHub repo/tree URL or a direct archive URL "
            "(.tar.gz, .tar.zst, .tar.xz, .zip)."
        )
    extract_dir = work / "extracted"
    if extract_dir.exists():
        shutil.rmtree(extract_dir)
    extract_archive(archive_path, extract_dir)
    return find_profile_root(extract_dir, profile_dir)
