"""TuxIso command-line interface."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import List, Optional

from . import __version__
from .archive import resolve_input
from .builder import BuildOptions, run_build
from .doctor import format_doctor_text, run_doctor
from .packages import classify_packages, query_sync_db
from .presets import init_preset, list_presets
from .profiledef import inspect_profile
from .util import EventEmitter, TuxIsoError, BuildCancelled


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="tuxiso",
        description="Build bootable Arch Linux ISOs from archiso profiles (directory, archive, or GitHub URL).",
    )
    parser.add_argument("--version", action="version", version=f"tuxiso {__version__}")
    sub = parser.add_subparsers(dest="command", required=True)

    p_build = sub.add_parser("build", help="Build an ISO from an archiso profile")
    p_build.add_argument("input", nargs="?", help="Profile directory, archive (.tar.gz/.tar.zst/.tar.xz/.zip), or GitHub URL")
    p_build.add_argument("-o", "--out-dir", default="out", help="Output directory (default: out)")
    p_build.add_argument("--work-dir", help="Work/staging directory (default: auto temp under TMPDIR)")
    p_build.add_argument("--profile-dir", help="Subdirectory inside archive/repo containing profiledef.sh")
    p_build.add_argument("-p", "--preset", choices=sorted(list_presets_names()), help="Use a built-in preset instead of <input>")
    p_build.add_argument("--repo", action="append", default=[], metavar="URL", help="Add a custom pacman repository URL (repeatable)")
    p_build.add_argument("--backend", default="auto", choices=("auto", "native", "podman", "docker", "proot"),
                         help="Build backend (default: auto)")
    p_build.add_argument("--missing-aur", choices=("error", "skip", "build", "prompt"), default=None,
                         help="Policy for AUR/missing packages (default: prompt, or skip with --yes)")
    p_build.add_argument("--image-type", help="Override airootfs_image_type (squashfs, erofs, ext4+squashfs)")
    p_build.add_argument("-m", "--build-mode", default="iso", choices=("iso", "bootstrap", "netboot"),
                         help="mkarchiso build mode (default: iso)")
    p_build.add_argument("--skip-pacstrap-cache", action="store_true", help="Delete pacstrap working root after build")
    p_build.add_argument("--clean", action="store_true", help="Remove previous work/out directories before building")
    p_build.add_argument("-j", "--jobs", type=int, help="Parallelism for compression/build tools")
    p_build.add_argument("-y", "--yes", action="store_true", help="Non-interactive: accept defaults and skip missing AUR packages")
    p_build.add_argument("--dry-run", action="store_true", help="Show commands and analysis without running mkarchiso")
    p_build.add_argument("--json", action="store_true", help="Emit newline-delimited JSON progress events")
    p_build.add_argument("--keep-work", action="store_true", help="Keep temporary work directory after build")

    p_inspect = sub.add_parser("inspect", help="Inspect a profile without modifying it")
    p_inspect.add_argument("input", help="Profile directory, archive, or GitHub URL")
    p_inspect.add_argument("--profile-dir", help="Subdirectory inside archive/repo containing profiledef.sh")
    p_inspect.add_argument("--work-dir", help="Scratch directory for extracting archives")
    p_inspect.add_argument("--json", action="store_true", help="Output JSON")

    p_presets = sub.add_parser("presets", help="List built-in profile presets")
    p_presets.add_argument("--json", action="store_true", help="Output JSON")

    p_init = sub.add_parser("init", help="Create a new profile from a preset")
    p_init.add_argument("dir", help="Directory to create")
    p_init.add_argument("-p", "--preset", required=True, choices=sorted(list_presets_names()))
    p_init.add_argument("--force", action="store_true", help="Overwrite an existing profiledef.sh")
    p_init.add_argument("--json", action="store_true", help="Output JSON")

    p_doctor = sub.add_parser("doctor", help="Check build dependencies and environment")
    p_doctor.add_argument("--json", action="store_true", help="Output JSON")
    p_doctor.add_argument("--work-dir", help="Check free space at this path")

    p_gui = sub.add_parser("gui", help="Launch the TuxIso desktop GUI")
    p_gui.add_argument("--backend", default="auto", choices=("auto", "native", "podman", "docker", "proot"))

    return parser


def list_presets_names() -> List[str]:
    from .presets import PRESETS
    return list(PRESETS)


def cmd_build(args: argparse.Namespace) -> int:
    if args.keep_work:
        import os
        os.environ["TUXISO_KEEP_WORK"] = "1"
    options = BuildOptions(
        source=args.input,
        out_dir=Path(args.out_dir),
        work_dir=Path(args.work_dir) if args.work_dir else None,
        profile_dir=args.profile_dir,
        preset=args.preset,
        repo_urls=args.repo,
        missing_aur=args.missing_aur,
        backend=args.backend,
        clean=args.clean,
        jobs=args.jobs,
        dry_run=args.dry_run,
        yes=args.yes,
        skip_pacstrap_cache=args.skip_pacstrap_cache,
        image_type=args.image_type,
        build_mode=args.build_mode,
        json=args.json,
    )
    emitter = EventEmitter(json_mode=args.json)
    result = run_build(options, emitter)
    if args.json:
        emitter.emit("result", **result)
    return 0


def cmd_inspect(args: argparse.Namespace) -> int:
    emitter = EventEmitter(json_mode=False, stream=sys.stderr)
    import tempfile
    owns_tmp = not args.work_dir
    scratch = Path(args.work_dir).expanduser().resolve() if args.work_dir else Path(tempfile.mkdtemp(prefix="tuxiso-inspect-"))
    scratch.mkdir(parents=True, exist_ok=True)
    try:
        source = resolve_input(args.input, scratch / "input", profile_dir=args.profile_dir, emitter=emitter)
        info = inspect_profile(source)
        conf = source / (info.scalars.get("pacman_conf") or "pacman.conf")
        db = query_sync_db(conf, candidates=info.packages)
        analysis = classify_packages(
            info.packages,
            local_names=info.local_packages,
            sync_db=db,
            multilib_enabled=info.multilib_enabled or (info.needs_multilib and not info.multilib_enabled),
        )
        report = info.to_dict()
        report["package_analysis"] = analysis.to_dict()
        if args.json:
            print(json.dumps(report, indent=2, sort_keys=True))
            return 0

        print(f"Profile:          {info.path}")
        print(f"ISO estimate:     {info.estimated_iso}")
        print(f"Name / label:     {info.scalars.get('iso_name', '?')} / {info.scalars.get('iso_label', '?')}")
        print(f"Version:          {info.scalars.get('iso_version', '?')}")
        print(f"Arch / image:     {info.arch} / {info.image_type}")
        print(f"Install dir:      {info.scalars.get('install_dir', 'arch')}")
        print(f"Boot modes:       {', '.join(info.bootmodes) or '(none)'}")
        print(f"Build modes:      {', '.join(info.buildmodes)}")
        print(f"Packages:         {len(info.packages)} ({len(analysis.official)} official, "
              f"{len(analysis.local)} local, {len(analysis.likely_aur)} likely AUR, "
              f"{len(analysis.unknown)} unverified)")
        if analysis.likely_aur:
            print("Likely AUR:       " + ", ".join(analysis.likely_aur))
        if analysis.unknown:
            print("Unverified:       " + ", ".join(analysis.unknown) + " (no host pacman DB)")
        print(f"Local repo:       {len(info.local_packages)} package(s)")
        if info.local_packages:
            print("                  " + ", ".join(info.local_packages))
        print(f"Multilib:         {'enabled' if info.multilib_enabled else 'disabled'}"
              + (" (lib32-* requested; TuxIso will auto-enable in staged copy)" if info.needs_multilib else ""))
        print(f"pacman repos:     {', '.join(info.pacman_conf_info.get('repos', []))}")
        print(f"file_permissions: {info.counts.get('file_permissions', 0)} entries")
        if info.missing_paths:
            print("Missing paths:    " + ", ".join(info.missing_paths))
        for warning in analysis.warnings:
            print("Warning:          " + warning)
        return 0
    finally:
        import shutil
        if owns_tmp and scratch.exists():
            shutil.rmtree(scratch, ignore_errors=True)


def cmd_presets(args: argparse.Namespace) -> int:
    presets = list_presets()
    if args.json:
        print(json.dumps(presets, indent=2, sort_keys=True))
        return 0
    print("Built-in TuxIso presets (use 'tuxiso init DIR --preset NAME' or 'tuxiso build -p NAME'):")
    for preset in presets:
        print(f"  {preset['name']:<10} {preset['title']:<26} {preset['package_count']} packages")
        print(f"             {preset['description']}")
    return 0


def cmd_init(args: argparse.Namespace) -> int:
    dest = init_preset(Path(args.dir), args.preset, force=args.force)
    if args.json:
        print(json.dumps({"created": str(dest), "preset": args.preset}, sort_keys=True))
    else:
        print(f"Created {args.preset} archiso profile at {dest}")
        print(f"Build it with: tuxiso build {dest} -o out")
    return 0


def cmd_doctor(args: argparse.Namespace) -> int:
    report = run_doctor(Path(args.work_dir) if args.work_dir else None)
    if args.json:
        print(json.dumps(report, indent=2, sort_keys=True))
    else:
        print(format_doctor_text(report))
    return 0


def cmd_gui(args: argparse.Namespace) -> int:
    # GUI libraries are imported lazily so `tuxiso --help` needs none of them.
    from .gui import main as gui_main
    return gui_main(backend=args.backend)


def main(argv: Optional[List[str]] = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    handlers = {
        "build": cmd_build,
        "inspect": cmd_inspect,
        "presets": cmd_presets,
        "init": cmd_init,
        "doctor": cmd_doctor,
        "gui": cmd_gui,
    }
    try:
        return handlers[args.command](args)
    except BuildCancelled as exc:
        if hasattr(args, "json") and args.json:
            print(json.dumps({"type": "error", "message": str(exc), "cancelled": True}), flush=True)
        else:
            print(f"[tuxiso] {exc}", file=sys.stderr)
        return 130
    except TuxIsoError as exc:
        if hasattr(args, "json") and args.json:
            print(json.dumps({"type": "error", "message": str(exc)}), flush=True)
        else:
            print(f"[tuxiso] ERROR: {exc}", file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        return 130


if __name__ == "__main__":
    raise SystemExit(main())
