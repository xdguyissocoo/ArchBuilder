# ArchBuilder - Tools for building Arch Linux ISOs

A consolidated repository containing tools for building bootable Arch Linux `.iso` files across three platforms:

## Tools

### 1. ArchDroid
**Native Android app** (`.apk`) that takes an ArchISO profile and produces a bootable `.iso`.

- **Location**: `ArchDroid/`
- **Package**: `com.antigem.archdroid`
- **Features**:
  - Storage Access Framework (SAF) to pick archiso profile folder or `.iso` archive
  - Chroot broker (`libddproot.so` + `broker.py`) for guest `chroot()` via host TCP connection
  - Two-phase `pacstrap` wrapper (native parallel prefetch + tar/zstd bootstrap + full pacman install with hooks)
  - Bundled native `arm64-v8a` libraries: `libdd*.so`, `libandroid-shmem.so`, `libdw.so.1`, `libglib-2.0.so.0`, `libgnutls.so`, `libpixman-1.so`, `libgmodule-2.0.so.0`, `libtalloc.so.2`
  - `qemu-x86_64` for x86_64 guest execution on aarch64 Android
  - Foreground service (`dataSync`) for background ISO building
  - SHA-256 computation and Share/Save resulting `.iso`
  - Self-signed APK with native libs

**Build**: `aapt2` → compiled resources → `apktool` → `apksigner` with self-signed keystore

**GitHub**: `https://github.com/xdguyissocoo/ArchDroid`

### 2. TuxIso
**Linux desktop/CLI app** installable via `git clone + ./install.sh` that takes an archiso profile and produces a bootable `.iso`.

- **Location**: `TuxIso/`
- **Install**: `git clone https://github.com/xdguyissocoo/TuxIso.git && cd TuxIso && ./install.sh`
- **Features**:
  - `tuxiso build <input> [-o OUTDIR]` — build ISO from archiso profile
  - `tuxiso inspect <input>` — parse `profiledef.sh`, count packages, check AUR/local_repo
  - `tuxiso presets` — minimal/xfce/kde/gnome presets; `tuxiso init <dir> --preset <name>`
  - `tuxiso doctor` — dependency check, loop device support, space warning
  - Smart package handling: classifies official/missing-AUR/local packages; `--missing-aur skip|build|error`
  - **Remaster support**: extract ISO → modify rootfs → recompress squashfs → rebuild hybrid ISO (no loop mounts, userspace `xorriso`/`mksquashfs`)
  - Auto-enable `[multilib]` when `lib32-` packages detected (staged copy, never mutates original)
  - GUI: GTK4/PyGObject fallback to tkinter; drag-and-drop profile/archive; real-time progress log; cancel; SHA-256 on completion
  - Backends: `native` (Arch with mkarchiso), `podman`/`docker` (Arch bootstrap image)
  - Package classifier: runs `pacman -Sl` inside WSL/Docker to verify package availability

**Build**: Python project with `pyproject.toml`, `install.sh` installs user-locally

**GitHub**: `https://github.com/xdguyissocoo/TuxIso`

### 3. WinArch
**Windows native app** (`WinArch.exe`) that takes an ArchISO profile and produces a bootable `.iso`.

- **Location**: `WinArch/`
- **Build**: C# WinForms via `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` (zero SDK)
- **`build.bat`**: compiles `src/*.cs` → `WinArch.exe` with `/target:winexe`
- **Backend** (pluggable, auto-detected):
  1. **WSL2 Arch Linux** (primary): checks `wsl --status`, offers 1-click "Setup Arch WSL" downloading official Arch bootstrap tarball, stages profile into WSL native ext4, runs `mkarchiso` inside WSL with loop device fallback
  2. **Docker Desktop** fallback: `docker run --rm --privileged -v <staged>:/profile -v <out>:/out archlinux:latest bash -c "pacman -S archiso ... && mkarchiso -v -w /tmp/work -o /out /profile"`
- **Key features**:
  - `ProfileAnalyzer` C# class: reads `profiledef.sh` (regex for `iso_name`, `iso_label`, etc.), reads `packages.x86_64`, flags `lib32-` → auto-enable `[multilib]` in **staged** pacman.conf (never mutates original)
  - Detects likely AUR packages (e.g., `calamares`); policy: `--aur skip|build|error`; `build` optionally runs `makepkg` in WSL as non-root `builder` user
  - Archive extraction: `.zip` via `System.IO.Compression.ZipFile` (zip-slip safe); `.tar.gz`/`.tar.xz` via `tar.exe`; `.tar.zst` via WSL `bsdtar`
  - ISO remaster: `xorriso -osirrox on -indev <iso> -extract / isodir` → find `*.sfs` → `unsquashfs -d rootfs <sfs>` → customize rootfs → `mksquashfs rootfs <sfs>` → `xorriso -as mkisofs` (parse el_torito args from original ISO, volume label from PVD)
  - CLI: `WinArch.exe --cli build <input> [-o out] [--backend wsl|docker] [--aur skip|build|error] [--yes]` and `WinArch.exe --doctor`
  - GUI: mode selector "Build from Profile" vs "Remaster Existing ISO"; preset dropdown; missing-package policy; `--root-password` via base64-escaped chpasswd; progress bar + ANSI-stripped log; SHA-256 on completion

**Build**: C# project with `WinArch.csproj`, `build.bat` compiles with `csc.exe`

**GitHub**: `https://github.com/xdguyissocoo/WinArch`

## Shared Engine Components

### Broker (`shared/broker/broker.py`)
Host-side chroot broker implementing the TCP frame protocol (`[type:1][len:4 BE][payload]`):
- Listens on `127.0.0.1:ephemeral_port`, writes port to rootfs `tmp/.proot-chroot.port`
- C→S: `0x00` init (repeated length-prefixed strings: `root_dir`, `cwd`, `userspec`, `env`, `argc` + `argv`); `0x01` stdin bytes, `0x02` stdin EOF
- S→C: `0x10` stdout, `0x11` stderr, `0x12` exit (4-byte BE code)
- Spawns fresh top-level `proot` per connection with clean env (strips `LD_LIBRARY_PATH`)
- Maps `root_dir` safely under `OUTER_ROOT`

### Pacstrap Wrapper (`shared/pacstrap/wrappers/`)
Two-phase `pacstrap` wrapper (`/usr/local/bin/pacstrap`):
- Phase A (outer proot): `pacman --root "$newroot" --dbpath <temp_db> --hookdir <empty> --noscriptlet --noconfirm` extracts files without running scriptlets
- Phase B (via broker into top-level proot): seeds gnupg keyring + `/etc/resolv.conf`, then `pacman -S --overwrite='*'` so all scriptlets (`locale-gen`, `ldconfig`, `mkinitcpio` hooks) execute cleanly
- Wrapper scripts: `chroot`, `arch-chroot` (supports `-u/--userspec`, `-r` keep resolv.conf)

## Quick Start

```bash
# Clone the consolidated repo
git clone https://github.com/xdguyissocoo/ArchBuilder.git
cd ArchBuilder

# Build ArchDroid APK (Android development required)
# ./gradlew assembleRelease  # or use Android Studio

# Install TuxIso on Linux
git clone https://github.com/xdguyissocoo/TuxIso.git  # (or use consolidated)
cd TuxIso
./install.sh

# Build WinArch on Windows
# build.bat  (requires .NET Framework 4.x SDK)
```

## License

MIT - Copyright (c) 2026 xdguyissocoo
