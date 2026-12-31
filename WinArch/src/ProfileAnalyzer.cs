using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace WinArch
{
    public class ProfileInfo
    {
        public string ProfileRoot;
        public string IsoName = "customiso";
        public string IsoLabel = "WINARCH";
        public string IsoVersion = "1.0.0";
        public string InstallDir = "arch";
        public string Arch = "x86_64";
        public string AirootfsImageType = "squashfs";
        public string PacmanConfName = "pacman.conf";
        public List<string> BuildModes = new List<string>();
        public List<string> BootModes = new List<string>();
        public List<string> Packages = new List<string>();
        public List<string> Warnings = new List<string>();
        public bool HasProfiledef;
        public bool HasPackages;
        public bool HasLib32Packages;
        public List<string> KnownOrLikelyAurPackages = new List<string>();

        public bool IsValid
        {
            get { return HasProfiledef && HasPackages; }
        }
    }

    /// <summary>
    /// Shared profile inspector, staging helper and preset generator used by both GUI and CLI.
    /// Never mutates the user's original profile: all multilib / package-filter edits happen on a staged copy.
    /// </summary>
    public static class ProfileAnalyzer
    {
        // Heuristic hints only; authoritative verification is `pacman -Slq` inside the selected Linux backend.
        // NOTE: linux-zen is in official [extra], so it is deliberately NOT in this list.
        private static readonly HashSet<string> KnownAurPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "calamares", "calamares-git", "calamares-current", "yay", "yay-bin", "paru", "paru-bin",
            "oh-my-zsh-git", "visual-studio-code-bin", "code-bin", "google-chrome", "google-chrome-stable",
            "spotify", "discord", "discord-canary", "slack-desktop", "vcv-rack", "ttf-mscorefonts",
            "ttf-ms-fonts", "lightdm-webkit2-greeter", "archlinux-tweak-tool-git", "chr",
            "brave-browser-bin", "sublime-text-4", "zoom", "teamviewer", "vmware-workstation",
            "virtualbox-bin", "nvidia-dkms-git", "linux-xanmod", "linux-tkg-bmq", "zen-kernel-git"
        };

        private static readonly HashSet<string> SkipCopyDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", "out", "work", ".winarch-staging", "node_modules"
        };

        public static ProfileInfo Analyze(string profileRoot)
        {
            ProfileInfo info = new ProfileInfo();
            info.ProfileRoot = Path.GetFullPath(profileRoot);

            string profiledef = Path.Combine(info.ProfileRoot, "profiledef.sh");
            string packagesFile = FindPackagesFile(info.ProfileRoot, out info.Arch);

            info.HasProfiledef = File.Exists(profiledef);
            info.HasPackages = packagesFile != null && File.Exists(packagesFile);

            if (!info.HasProfiledef)
            {
                info.Warnings.Add("profiledef.sh not found in " + info.ProfileRoot);
                return info;
            }

            string text = File.ReadAllText(profiledef, Encoding.UTF8);
            info.IsoName = CleanScalar(ParseScalar(text, "iso_name"), "customiso");
            info.IsoLabel = CleanScalar(ParseScalar(text, "iso_label"), "WINARCH");
            info.IsoVersion = CleanScalar(ParseScalar(text, "iso_version"), "1.0.0");
            info.InstallDir = CleanScalar(ParseScalar(text, "install_dir"), "arch");
            info.AirootfsImageType = CleanScalar(ParseScalar(text, "airootfs_image_type"), "squashfs");
            info.PacmanConfName = CleanScalar(ParseScalar(text, "pacman_conf"), "pacman.conf");
            info.BuildModes = ParseArray(text, "buildmodes");
            info.BootModes = ParseArray(text, "bootmodes");

            if (info.BuildModes.Count == 0)
            {
                info.BuildModes.Add("iso"); // mkarchiso 92 default
            }
            if (info.BootModes.Count == 0)
            {
                info.Warnings.Add("No bootmodes=() in profiledef.sh; mkarchiso will auto-select boot modes (archiso 92+).");
            }
            foreach (string mode in info.BootModes)
            {
                if (mode != "bios.syslinux" && mode != "bios.grub" && mode != "uefi.grub" && mode != "uefi.systemd-boot")
                {
                    info.Warnings.Add("Unrecognized bootmode '" + mode + "' for archiso 92. Valid: bios.syslinux, uefi.grub, uefi.systemd-boot.");
                }
            }
            if (ParseScalar(text, "iso_label") != null && info.IsoLabel.IndexOf("$(", StringComparison.Ordinal) >= 0)
            {
                info.IsoLabel = DateTime.UtcNow.ToString("yyyyMM", CultureInfo.InvariantCulture);
                if (!info.IsoLabel.StartsWith("ARCH_", StringComparison.OrdinalIgnoreCase))
                {
                    info.IsoLabel = "ARCH_" + info.IsoLabel;
                }
            }
            if (info.IsoVersion.IndexOf("$(", StringComparison.Ordinal) >= 0)
            {
                info.IsoVersion = DateTime.UtcNow.ToString("yyyy.MM.dd", CultureInfo.InvariantCulture);
            }

            if (info.HasPackages)
            {
                foreach (string raw in File.ReadAllLines(packagesFile, Encoding.UTF8))
                {
                    string line = StripComment(raw).Trim();
                    if (line.Length == 0)
                    {
                        continue;
                    }
                    info.Packages.Add(line);
                    if (line.StartsWith("lib32-", StringComparison.OrdinalIgnoreCase))
                    {
                        info.HasLib32Packages = true;
                    }
                    if (KnownAurPackages.Contains(line))
                    {
                        info.KnownOrLikelyAurPackages.Add(line);
                    }
                }
            }
            else
            {
                info.Warnings.Add("packages." + info.Arch + " not found.");
            }

            string pacmanConf = Path.Combine(info.ProfileRoot,
                string.IsNullOrEmpty(info.PacmanConfName) ? "pacman.conf" : info.PacmanConfName);
            if (!File.Exists(pacmanConf))
            {
                info.Warnings.Add("No pacman.conf in profile; using backend defaults.");
            }

            if (!Directory.Exists(Path.Combine(info.ProfileRoot, "airootfs")))
            {
                info.Warnings.Add("No airootfs/ directory found; ISO will be minimal.");
            }

            return info;
        }

        /// <summary>
        /// If a dragged archive extracted into a single wrapper folder (e.g. my-archiso/profiledef.sh),
        /// find the real profile root instead of requiring the user to browse deeper.
        /// </summary>
        public static string FindProfileRoot(string directory)
        {
            if (!Directory.Exists(directory))
            {
                return directory;
            }
            if (File.Exists(Path.Combine(directory, "profiledef.sh")))
            {
                return directory;
            }
            string[] dirs = Directory.GetDirectories(directory);
            string candidate = null;
            for (int i = 0; i < dirs.Length; i++)
            {
                if (File.Exists(Path.Combine(dirs[i], "profiledef.sh")))
                {
                    if (candidate != null)
                    {
                        return directory; // ambiguous; keep root
                    }
                    candidate = dirs[i];
                }
            }
            return candidate ?? directory;
        }

        private static string FindPackagesFile(string root, out string arch)
        {
            arch = "x86_64";
            string pref = Path.Combine(root, "packages.x86_64");
            if (File.Exists(pref))
            {
                return pref;
            }
            string[] files = Directory.GetFiles(root, "packages.*");
            foreach (string f in files)
            {
                string ext = Path.GetExtension(f).TrimStart('.');
                if (ext.Length > 0 && ext.Length <= 16)
                {
                    arch = ext;
                    return f;
                }
            }
            return null;
        }

        private static string ParseScalar(string content, string key)
        {
            Match m = Regex.Match(content, @"(?m)^\s*" + Regex.Escape(key) + @"\s*=\s*(.*)$");
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        private static string CleanScalar(string raw, string fallback)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return fallback;
            }
            raw = raw.Trim();
            if (raw.Length > 0 && (raw[0] == '\'' || raw[0] == '"'))
            {
                char quote = raw[0];
                int end = raw.IndexOf(quote, 1);
                if (end > 0)
                {
                    return raw.Substring(1, end - 1);
                }
            }
            int comment = raw.IndexOf(" #", StringComparison.Ordinal);
            if (comment >= 0)
            {
                raw = raw.Substring(0, comment).Trim();
            }
            return raw.Length > 0 ? raw : fallback;
        }

        private static List<string> ParseArray(string content, string key)
        {
            List<string> result = new List<string>();
            Match m = Regex.Match(content,
                @"(?ms)^\s*" + Regex.Escape(key) + @"\s*=\s*\((.*?)\)",
                RegexOptions.Singleline | RegexOptions.Multiline);
            if (!m.Success)
            {
                return result;
            }
            MatchCollection items = Regex.Matches(m.Groups[1].Value, @"'[^']*'|""[^""]*""|[^\s]+");
            foreach (Match item in items)
            {
                string val = item.Value.Trim().Trim('\'', '"');
                if (val.Length > 0)
                {
                    result.Add(val);
                }
            }
            return result;
        }

        private static string StripComment(string line)
        {
            int idx = line.IndexOf('#');
            return idx < 0 ? line : line.Substring(0, idx);
        }

        /// <summary>
        /// Copy a profile into a private staging directory and apply multilib / skip-package
        /// changes only to the staged copy.
        /// </summary>
        public static string StageProfile(string sourceRoot, string stagingDir, ProfileInfo info,
                                          bool enableMultilib, IList<string> skipPackages, LogHandler log)
        {
            if (Directory.Exists(stagingDir))
            {
                Directory.Delete(stagingDir, true);
            }
            Directory.CreateDirectory(stagingDir);
            CopyDirectory(sourceRoot, stagingDir, log);

            string packagesPath = Path.Combine(stagingDir, "packages." + info.Arch);
            if (skipPackages != null && skipPackages.Count > 0 && File.Exists(packagesPath))
            {
                HashSet<string> skip = new HashSet<string>(skipPackages, StringComparer.OrdinalIgnoreCase);
                List<string> kept = new List<string>();
                foreach (string line in File.ReadAllLines(packagesPath, Encoding.UTF8))
                {
                    string trimmed = StripComment(line).Trim();
                    if (trimmed.Length == 0 || skip.Contains(trimmed))
                    {
                        continue;
                    }
                    kept.Add(line);
                }
                File.WriteAllLines(packagesPath, kept.ToArray(), new UTF8Encoding(false));
                if (log != null)
                {
                    log("Staged packages." + info.Arch + ": skipped " + skip.Count + " unavailable package(s).", LogKind.Warning);
                }
            }

            string confName = string.IsNullOrEmpty(info.PacmanConfName) ? "pacman.conf" : info.PacmanConfName;
            string confPath = Path.Combine(stagingDir, confName);
            if (enableMultilib)
            {
                if (File.Exists(confPath))
                {
                    EnableMultilibInPacmanConf(confPath, log);
                }
                else
                {
                    File.WriteAllText(confPath, BuildPacmanConf(true), new UTF8Encoding(false));
                    if (log != null)
                    {
                        log("Created staged pacman.conf with [multilib] enabled.", LogKind.Info);
                    }
                }
            }
            return stagingDir;
        }

        private static void EnableMultilibInPacmanConf(string path, LogHandler log)
        {
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            bool inMultilib = false;
            bool alreadyEnabled = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith("[", StringComparison.Ordinal))
                {
                    inMultilib = string.Equals(trimmed, "[multilib]", StringComparison.OrdinalIgnoreCase);
                    if (inMultilib)
                    {
                        alreadyEnabled = true;
                    }
                }
                else if (inMultilib && trimmed.StartsWith("Include", StringComparison.OrdinalIgnoreCase)
                         && trimmed.StartsWith("#", StringComparison.Ordinal))
                {
                    lines[i] = trimmed.TrimStart('#').TrimStart();
                }
            }
            if (alreadyEnabled)
            {
                File.WriteAllLines(path, lines, new UTF8Encoding(false));
                if (log != null)
                {
                    log("Enabled [multilib] in staged pacman.conf.", LogKind.Info);
                }
                return;
            }
            List<string> updated = new List<string>(lines);
            updated.Add(string.Empty);
            updated.Add("[multilib]");
            updated.Add("Include = /etc/pacman.d/mirrorlist");
            File.WriteAllLines(path, updated.ToArray(), new UTF8Encoding(false));
            if (log != null)
            {
                log("Appended [multilib] section to staged pacman.conf.", LogKind.Info);
            }
        }

        private static void CopyDirectory(string source, string destination, LogHandler log)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            {
                string name = Path.GetFileName(file);
                // Skip Windows-host artifacts that must never land in the Linux build profile.
                if (name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                File.Copy(file, Path.Combine(destination, name), true);
            }
            foreach (string dir in Directory.GetDirectories(source))
            {
                string name = Path.GetFileName(dir);
                if (SkipCopyDirectories.Contains(name))
                {
                    continue;
                }
                CopyDirectory(dir, Path.Combine(destination, name), log);
            }
        }

        public static string BuildPacmanConf(bool enableMultilib)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# Staged pacman.conf generated by WinArch");
            sb.AppendLine("[options]");
            sb.AppendLine("HoldPkg = pacman glibc");
            sb.AppendLine("Architecture = auto");
            sb.AppendLine("SigLevel = Required DatabaseOptional");
            sb.AppendLine("LocalFileSigLevel = Optional");
            sb.AppendLine("ParallelDownloads = 5");
            sb.AppendLine();
            sb.AppendLine("[core]");
            sb.AppendLine("Include = /etc/pacman.d/mirrorlist");
            sb.AppendLine();
            sb.AppendLine("[extra]");
            sb.AppendLine("Include = /etc/pacman.d/mirrorlist");
            sb.AppendLine();
            if (enableMultilib)
            {
                sb.AppendLine("[multilib]");
                sb.AppendLine("Include = /etc/pacman.d/mirrorlist");
                sb.AppendLine();
            }
            else
            {
                sb.AppendLine("#[multilib]");
                sb.AppendLine("#Include = /etc/pacman.d/mirrorlist");
                sb.AppendLine();
            }
            return sb.ToString();
        }

        // -------------------------------------------------------------------
        // Preset generator (valid for archiso 75+ / 92; bootmodes verified against
        // https://github.com/archlinux/archiso/blob/master/configs/releng/profiledef.sh)
        // -------------------------------------------------------------------

        public static readonly string[] PresetNames = new string[]
        {
            "Minimal Live", "XFCE", "KDE", "GNOME"
        };

        public static ProfileInfo GeneratePreset(string targetDir, string presetName, bool enableMultilib, LogHandler log)
        {
            Directory.CreateDirectory(targetDir);
            string safeName = presetName.ToLowerInvariant().Replace(" ", "-").Replace("+", "-");
            string isoName = "winarch-" + safeName;
            string isoLabel = "WA_" + DateTime.UtcNow.ToString("yyyyMM", CultureInfo.InvariantCulture);
            string isoVersion = DateTime.UtcNow.ToString("yyyy.MM.dd", CultureInfo.InvariantCulture);

            StringBuilder pd = new StringBuilder();
            pd.AppendLine("#!/usr/bin/env bash");
            pd.AppendLine("# Generated by WinArch - compatible with archiso 75+ / 92");
            pd.AppendLine("# shellcheck disable=SC2034");
            pd.AppendLine();
            pd.AppendLine("iso_name=\"" + isoName + "\"");
            pd.AppendLine("iso_label=\"" + isoLabel + "\"");
            pd.AppendLine("iso_publisher=\"WinArch <https://github.com/xdguyissocoo/WinArch>\"");
            pd.AppendLine("iso_application=\"WinArch " + presetName + " Live ISO\"");
            pd.AppendLine("iso_version=\"" + isoVersion + "\"");
            pd.AppendLine("install_dir=\"arch\"");
            pd.AppendLine("buildmodes=('iso')");
            pd.AppendLine("bootmodes=('bios.syslinux' 'uefi.systemd-boot')");
            pd.AppendLine("pacman_conf=\"pacman.conf\"");
            pd.AppendLine("airootfs_image_type=\"squashfs\"");
            pd.AppendLine("airootfs_image_tool_options=('-comp' 'xz' '-Xbcj' 'x86' '-b' '1M' '-Xdict-size' '1M')");
            pd.AppendLine("file_permissions=(");
            pd.AppendLine("  [\"/etc/shadow\"]=\"0:0:400\"");
            pd.AppendLine("  [\"/root\"]=\"0:0:750\"");
            pd.AppendLine(")");
            File.WriteAllText(Path.Combine(targetDir, "profiledef.sh"), pd.ToString(), new UTF8Encoding(false));

            List<string> pkgs = new List<string>();
            pkgs.AddRange(new string[]
            {
                "base", "linux", "linux-firmware", "mkinitcpio", "mkinitcpio-archiso",
                "syslinux", "dosfstools", "dhcpcd", "iproute2", "nano", "less", "openssh",
                "arch-install-scripts", "btrfs-progs", "e2fsprogs"
            });
            if (presetName == "XFCE")
            {
                pkgs.AddRange(new string[]
                {
                    "xorg-server", "xorg-xinit", "xf86-input-libinput", "xfce4", "xfce4-goodies",
                    "lightdm", "lightdm-gtk-greeter", "networkmanager", "pulseaudio", "pavucontrol",
                    "firefox", "thunar", "gnome-keyring", "udisks2", "gvfs", "iso-codes"
                });
            }
            else if (presetName == "KDE")
            {
                pkgs.AddRange(new string[]
                {
                    "xorg-server", "xorg-xinit", "xf86-input-libinput", "plasma-desktop",
                    "plasma-workspace", "sddm", "konsole", "dolphin", "networkmanager",
                    "pulseaudio", "pulseaudio-qt", "firefox", "packagekit-qt5", "udisks2"
                });
            }
            else if (presetName == "GNOME")
            {
                pkgs.AddRange(new string[]
                {
                    "xorg-server", "xorg-xinit", "xf86-input-libinput", "gnome", "gdm",
                    "gnome-shell", "gnome-terminal", "nautilus", "networkmanager",
                    "pulseaudio", "firefox", "udisks2", "gvfs"
                });
            }
            File.WriteAllLines(Path.Combine(targetDir, "packages.x86_64"), pkgs.ToArray(), new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(targetDir, "bootstrap_packages"),
                new string[] { "base", "arch-install-scripts" }, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(targetDir, "pacman.conf"), BuildPacmanConf(enableMultilib), new UTF8Encoding(false));

            string airootfs = Path.Combine(targetDir, "airootfs");
            WriteFile(Path.Combine(airootfs, "etc", "hostname"), isoName + "\n");
            WriteFile(Path.Combine(airootfs, "etc", "locale.conf"), "LANG=C.UTF-8\n");
            WriteFile(Path.Combine(airootfs, "etc", "mkinitcpio.conf.d", "archiso.conf"),
                "HOOKS=(base udev modconf archiso block filesystems)\n");
            WriteFile(Path.Combine(airootfs, "etc", "systemd", "network", "20-ethernet.network"),
                "[Match]\nName=en*\n\n[Network]\nDHCP=yes\n");
            WriteFile(Path.Combine(airootfs, "etc", "motd"),
                "Welcome to WinArch " + presetName + " Live ISO!\n");

            if (log != null)
            {
                log("Generated '" + presetName + "' archiso 92 profile at " + targetDir, LogKind.Success);
            }
            return Analyze(targetDir);
        }

        private static void WriteFile(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }
    }
}
