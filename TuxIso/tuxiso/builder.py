"""Build orchestration: resolve -> inspect -> classify -> stage -> mkarchiso."""

from __future__ import annotations

import os
import re
import shutil
import sys
import tempfile
from dataclasses import dataclass, field
from pathlib import Path
from typing import Dict, List, Optional

from .archive import resolve_input
from .aur import build_aur_packages
from .backends import BuildSpec, get_backend
from .packages import classify_packages, local_repo_packages, query_sync_db
from .presets import init_preset
from .profiledef import inspect_profile
from .staging import ensure_local_repo, stage_profile
from .util import EventEmitter, TuxIsoError, sha256_file


@dataclass
class BuildOptions:
    source: Optional[str] = None
    out_dir: Path = field(default_factory=lambda: Path("out"))
    work_dir: Optional[Path] = None
    profile_dir: Optional[str] = None
    preset: Optional[str] = None
    repo_urls: List[str] = field(default_factory=list)
    missing_aur: Optional[str] = None  # error | skip | build | None (prompt)
    backend: str = "auto"
    clean: bool = False
    jobs: Optional[int] = None
    dry_run: bool = False
    yes: bool = False
    skip_pacstrap_cache: bool = False
    image_type: Optional[str] = None
    build_mode: str = "iso"
    json: bool = False


def choose_backend(requested: str, emitter: EventEmitter) -> str:
    """Auto-select an available backend."""
    if requested != "auto":
        return requested
    from .doctor import run_doctor
    report = run_doctor()
    chosen = report["recommended_backend"]
    emitter.log(f"Auto-selected backend: {chosen}")
    return chosen


def _add_custom_repos(conf_path: Path, urls: List[str]) -> List[str]:
    text = conf_path.read_text(errors="replace")
    additions = []
    for idx, url in enumerate(urls, 1):
        name = f"tuxiso-custom-{idx}"
        if f"[{name}]" in text:
            continue
        additions.append(f"\n[{name}]\nSigLevel = Optional TrustAll\nServer = {url}\n")
    if additions:
        conf_path.write_text(text.rstrip("\n") + "\n" + "".join(additions), encoding="utf-8")
    return [f"tuxiso-custom-{i}" for i in range(1, len(urls) + 1)]


def _override_image_type(profiledef: Path, image_type: str) -> None:
    text = profiledef.read_text(errors="replace")
    new = re.sub(
        r'^(\s*airootfs_image_type=)(["\']).*?\2',
        lambda m: f'{m.group(1)}{m.group(2)}{image_type}{m.group(2)}',
        text,
        count=1,
        flags=re.M,
    )
    if new == text:
        new = text.rstrip("\n") + f'\nairootfs_image_type="{image_type}"\n'
    profiledef.write_text(new, encoding="utf-8")


def _resolve_missing_policy(options: BuildOptions, missing: List[str], emitter: EventEmitter) -> str:
    if options.missing_aur and options.missing_aur != "prompt":
        return options.missing_aur
    if options.yes or not sys.stdin.isatty():
        emitter.warning(
            "Unresolved AUR/missing packages: " + ", ".join(missing) + ". "
            "Non-interactive mode defaults to 'skip' with loud warnings "
            "(use --missing-aur error or --missing-aur build)."
        )
        return "skip"
    emitter.warning("Unresolved AUR/missing packages: " + ", ".join(missing))
    try:
        answer = input("Handle missing packages? [s]kip / [b]uild from AUR / [e]rror: ").strip().lower()
    except EOFError:
        return "skip"
    return {"s": "skip", "skip": "skip", "b": "build", "build": "build", "e": "error", "error": "error"}.get(
        answer, "skip"
    )


def run_build(options: BuildOptions, emitter: Optional[EventEmitter] = None) -> Dict:
    """Run the complete TuxIso build pipeline and return result metadata."""
    emitter = emitter or EventEmitter(json_mode=options.json)
    backend_name = choose_backend(options.backend, emitter)

    owns_work = options.work_dir is None
    if options.work_dir:
        work_dir = Path(options.work_dir).expanduser().resolve()
        if options.clean and work_dir.exists():
            emitter.log(f"Cleaning work directory: {work_dir}")
            shutil.rmtree(work_dir)
        work_dir.mkdir(parents=True, exist_ok=True)
    else:
        work_dir = Path(tempfile.mkdtemp(prefix="tuxiso-work-"))
        emitter.log(f"Using temporary work directory: {work_dir}")

    out_dir = Path(options.out_dir).expanduser().resolve()
    if options.clean and out_dir.exists():
        emitter.log(f"Cleaning output directory: {out_dir}")
        shutil.rmtree(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)

    try:
        emitter.stage("Resolving profile input")
        if options.preset:
            emitter.stage(f"Initializing preset '{options.preset}'")
            source = init_preset(work_dir / "preset-profile", options.preset)
        else:
            if not options.source:
                raise TuxIsoError("Provide <input> or --preset <name>")
            source = resolve_input(
                options.source,
                work_dir / "staging-input",
                profile_dir=options.profile_dir,
                emitter=emitter,
            )

        info = inspect_profile(source)
        emitter.log(f"Profile: {info.path} ({info.arch}, image type: {info.image_type})")
        emitter.log(f"Packages requested: {len(info.packages)}, local repo packages: {len(info.local_packages)}")
        if info.missing_paths:
            emitter.warning("Profile missing recommended paths: " + ", ".join(info.missing_paths))
        if info.needs_multilib and not info.multilib_enabled:
            emitter.warning("lib32-* packages requested; [multilib] will be enabled in staged pacman.conf")

        conf_path = source / (info.scalars.get("pacman_conf") or "pacman.conf")
        multilib_will_enable = info.needs_multilib and not info.multilib_enabled
        effective_conf = conf_path
        if multilib_will_enable and conf_path.is_file():
            from .staging import enable_multilib
            patched_conf = work_dir / "query-pacman.conf"
            patched_conf.write_text(enable_multilib(conf_path.read_text(errors="replace")), encoding="utf-8")
            effective_conf = patched_conf
        sync_db = query_sync_db(effective_conf, candidates=info.packages)
        local_names = list(info.local_packages)
        analysis = classify_packages(
            info.packages,
            local_names=local_names,
            sync_db=sync_db,
            multilib_enabled=info.multilib_enabled or multilib_will_enable,
        )
        for warning in analysis.warnings:
            emitter.warning(warning)
        emitter.emit("analysis", **analysis.to_dict())

        # Stage first so all patching/AUR building happens on the copy.
        staged = stage_profile(
            source,
            work_dir,
            analysis,
            enable_multilib=True,
            add_local_repo=True,
            drop_missing=False,
            arch=info.arch,
            emitter=emitter,
        )

        if analysis.actionable_missing and options.missing_aur != "error":
            policy = _resolve_missing_policy(options, analysis.actionable_missing, emitter)
            if policy == "build":
                emitter.stage("Building missing AUR packages into staged local_repo")
                built, failed = build_aur_packages(
                    analysis.actionable_missing,
                    staged.profile / "local_repo",
                    work_dir,
                    emitter=emitter,
                )
                if built:
                    emitter.log("Built and staged: " + ", ".join(built))
                local_names = local_repo_packages(staged.profile / "local_repo") + local_repo_packages(
                    staged.profile / "airootfs"
                )
                analysis = classify_packages(
                    info.packages,
                    local_names=local_names,
                    sync_db=sync_db,
                    multilib_enabled=info.multilib_enabled,
                )
                if failed:
                    emitter.warning("Still missing after AUR build: " + ", ".join(failed))
                staged.analysis = analysis
            elif policy == "error":
                raise TuxIsoError(
                    "Refusing to build with unresolved AUR/missing packages: "
                    + ", ".join(analysis.actionable_missing)
                    + ". Use --missing-aur skip or --missing-aur build."
                )

        if analysis.actionable_missing:
            if options.missing_aur == "error":
                raise TuxIsoError(
                    "Refusing to build with unresolved AUR/missing packages: "
                    + ", ".join(analysis.actionable_missing)
                    + ". Use --missing-aur skip or --missing-aur build."
                )
            emitter.warning(
                "Skipping unresolved AUR/missing packages from staged packages list: "
                + ", ".join(analysis.actionable_missing)
            )
            pkg_file = staged.profile / f"packages.{info.arch}"
            if pkg_file.is_file():
                missing = set(analysis.actionable_missing)
                lines = pkg_file.read_text(errors="replace").splitlines()
                kept = [line for line in lines if line.split("#", 1)[0].strip() not in missing]
                pkg_file.write_text("\n".join(kept) + "\n", encoding="utf-8")
                staged.removed_packages = sorted(missing)
                staged.patches.append(f"removed {len(missing)} unresolved package(s) from staged packages.{info.arch}")

        if options.repo_urls:
            names = _add_custom_repos(staged.profile / (info.scalars.get("pacman_conf") or "pacman.conf"), options.repo_urls)
            staged.patches.append("added custom pacman repo(s): " + ", ".join(names))

        if options.image_type:
            _override_image_type(staged.profile / "profiledef.sh", options.image_type)
            staged.patches.append(f"overrode airootfs_image_type={options.image_type}")

        for patch in staged.patches:
            emitter.log("Staged patch: " + patch)

        spec = BuildSpec(
            profile=staged.profile,
            work_dir=work_dir,
            out_dir=out_dir,
            pacman_conf=info.scalars.get("pacman_conf") or "pacman.conf",
            build_mode=options.build_mode,
            clean=options.clean,
            skip_pacstrap_cache=options.skip_pacstrap_cache,
            jobs=options.jobs,
            dry_run=options.dry_run,
            estimated_iso=info.estimated_iso,
            arch=info.arch,
            interactive=sys.stdin.isatty(),
        )
        backend = get_backend(backend_name)
        emitter.stage(f"Building ISO (backend: {backend_name}, mode: {options.build_mode})")
        iso = backend.build(spec, emitter)
        if iso is None:
            result = {
                "dry_run": True,
                "backend": backend_name,
                "profile": str(source),
                "staged_profile": str(staged.profile),
                "estimated_iso": info.estimated_iso,
                "work_dir": str(work_dir),
                "out_dir": str(out_dir),
                "analysis": analysis.to_dict(),
                "staging": staged.to_dict(),
            }
            emitter.emit("done", iso="", dry_run=True)
            return result

        digest = sha256_file(iso)
        (out_dir / (iso.name + ".sha256")).write_text(f"{digest}  {iso.name}\n", encoding="utf-8")
        emitter.done(str(iso), digest)
        return {
            "dry_run": False,
            "backend": backend_name,
            "profile": str(source),
            "staged_profile": str(staged.profile),
            "iso": str(iso),
            "sha256": digest,
            "estimated_iso": info.estimated_iso,
            "work_dir": str(work_dir),
            "out_dir": str(out_dir),
            "analysis": analysis.to_dict(),
            "staging": staged.to_dict(),
        }
    finally:
        if owns_work and work_dir.exists() and not os.environ.get("TUXISO_KEEP_WORK"):
            shutil.rmtree(work_dir, ignore_errors=True)
