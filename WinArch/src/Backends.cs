using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace WinArch
{
    public enum AurPolicy
    {
        Skip,
        Build,
        Error
    }

    public enum BackendKind
    {
        Auto,
        Wsl,
        Docker
    }

    public class BuildRequest
    {
        public string StagedProfileDir;
        public string OutputDir;
        public bool EnableMultilib;
        public bool CleanWorkDir;
        public AurPolicy Aur;
        public IList<string> MissingPackages = new List<string>();
        public string Distro;
        public CancellationToken Token;
    }

    public class DoctorReport
    {
        public bool WslInstalled;
        public bool WslArchReady;
        public bool DockerReady;
        public string RecommendedDistro;
        public string RecommendedBackend = "none";
        public readonly List<string> Lines = new List<string>();

        public string StatusText
        {
            get
            {
                if (WslArchReady)
                {
                    return "WSL Arch Ready";
                }
                if (DockerReady)
                {
                    return "Docker Ready";
                }
                return "Setup Needed";
            }
        }
    }

    public interface IBuildBackend
    {
        string Name { get; }
        string Detail { get; }
        bool IsAvailable();
        /// <summary>Returns null when the official package index could not be queried.</summary>
        List<string> CheckMissingPackages(ProfileInfo info, LogHandler log);
        /// <summary>Called on cancel to terminate WSL distro / container as well as the launcher process.</summary>
        void Cancel();
        ProcessResult Build(BuildRequest req, LogHandler log);
    }

    /// <summary>
    /// Inspects WSL2 and Docker Desktop to determine what can build an ArchISO.
    /// </summary>
    public static class EnvironmentDoctor
    {
        public static DoctorReport Inspect(LogHandler log)
        {
            DoctorReport report = new DoctorReport();
            Action<string, LogKind> emit = delegate(string line, LogKind kind)
            {
                report.Lines.Add(line);
                if (log != null)
                {
                    log(line, kind);
                }
            };

            emit("=== WinArch Environment Doctor ===", LogKind.Info);
            string wslExe = WslPath();
            string status = ProcessUtil.Capture(wslExe, "--status", 20000);
            if (string.IsNullOrEmpty(status))
            {
                report.Lines.Add("WSL: not installed or wsl.exe failed.");
                emit("WSL: not detected. Enable virtualization in BIOS, then run: wsl --install", LogKind.Warning);
            }
            else
            {
                report.WslInstalled = true;
                emit("WSL: " + FirstMeaningfulLine(status), LogKind.Info);
                string list = ProcessUtil.Capture(wslExe, "-l -q", 20000);
                List<string> distros = ParseDistroList(list);
                emit("WSL distros: " + (distros.Count == 0 ? "(none)" : string.Join(", ", distros.ToArray())), LogKind.Info);

                string firstArch = null;
                foreach (string distro in distros)
                {
                    string probe = ProcessUtil.Capture(wslExe,
                        "-d \"" + distro + "\" -u root -- bash -lc 'echo WINARCH_ID=$(. /etc/os-release 2>/dev/null; echo $ID); echo WINARCH_MKARCHISO=$(command -v mkarchiso 2>/dev/null || true); echo WINARCH_KERNEL=$(uname -r)'",
                        30000);
                    string id = Extract(probe, "WINARCH_ID=");
                    string hasTool = Extract(probe, "WINARCH_MKARCHISO=");
                    string kernel = Extract(probe, "WINARCH_KERNEL=");
                    bool isArch = string.Equals(id, "arch", StringComparison.OrdinalIgnoreCase);
                    bool ready = !string.IsNullOrEmpty(hasTool) || isArch;
                    emit("  - " + distro + ": ID=" + (string.IsNullOrEmpty(id) ? "?" : id) +
                         ", mkarchiso=" + (string.IsNullOrEmpty(hasTool) ? "no" : hasTool) +
                         ", kernel=" + (string.IsNullOrEmpty(kernel) ? "?" : kernel),
                         ready ? LogKind.Success : LogKind.Info);
                    if (ready && (firstArch == null || !string.IsNullOrEmpty(hasTool)))
                    {
                        firstArch = distro;
                        if (!string.IsNullOrEmpty(hasTool))
                        {
                            report.WslArchReady = true;
                        }
                    }
                }
                report.RecommendedDistro = firstArch;
                if (report.WslArchReady)
                {
                    emit("WSL2 Arch backend is READY (distro: " + firstArch + ").", LogKind.Success);
                    report.RecommendedBackend = "wsl";
                }
                else
                {
                    emit("No Arch WSL distro with mkarchiso found. Click 'Setup WSL Arch' for 1-click setup.", LogKind.Warning);
                }
            }

            string docker = ProcessUtil.Capture("docker.exe", "info --format \"{{.ServerVersion}}\"", 20000);
            if (!string.IsNullOrEmpty(docker) && docker.IndexOf("error", StringComparison.OrdinalIgnoreCase) < 0
                && docker.IndexOf("Cannot connect", StringComparison.OrdinalIgnoreCase) < 0
                && Regex.IsMatch(docker, @"\d+\.\d+"))
            {
                report.DockerReady = true;
                emit("Docker Desktop: READY (Engine " + docker.Trim() + ").", LogKind.Success);
                if (report.RecommendedBackend == "none")
                {
                    report.RecommendedBackend = "docker";
                }
            }
            else
            {
                emit("Docker Desktop: not running / not installed (optional fallback).", LogKind.Info);
            }

            if (report.RecommendedBackend == "none")
            {
                emit("Recommendation: run 'Setup WSL Arch' (requires Windows 10 2004+ / Windows 11 with WSL2).", LogKind.Warning);
            }
            else
            {
                emit("Recommended backend: " + report.RecommendedBackend.ToUpperInvariant(), LogKind.Success);
            }
            return report;
        }

        private static string WslPath()
        {
            string sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "wsl.exe");
            return File.Exists(sys32) ? sys32 : "wsl.exe";
        }

        private static List<string> ParseDistroList(string raw)
        {
            List<string> result = new List<string>();
            if (string.IsNullOrEmpty(raw))
            {
                return result;
            }
            string[] lines = raw.Replace("\u0000", string.Empty).Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                string name = line.Trim();
                if (name.Length > 0 && name.IndexOf("Windows Subsystem", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    result.Add(name);
                }
            }
            return result;
        }

        private static string FirstMeaningfulLine(string text)
        {
            string[] lines = text.Replace("\u0000", string.Empty).Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                if (line.Trim().Length > 0)
                {
                    return line.Trim();
                }
            }
            return string.Empty;
        }

        private static string Extract(string text, string key)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }
            foreach (string line in text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = line.Trim().Replace("\u0000", string.Empty);
                int idx = t.IndexOf(key, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    return t.Substring(idx + key.Length).Trim();
                }
            }
            return string.Empty;
        }
    }

    /// <summary>
    /// One-click Arch Linux WSL2 setup using the official bootstrap tarball.
    /// </summary>
    public static class WslSetup
    {
        public const string DistroName = "ArchWinArch";
        private const string MirrorBase = "https://geo.mirror.pkgbuild.com/iso/latest/";
        private const string BootstrapFile = "archlinux-bootstrap-x86_64.tar.zst";

        public static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinArch", DistroName); }
        }

        public static void Run(LogHandler log, CancellationToken token, IProgress<string> stage)
        {
            ProcessRunner runner = new ProcessRunner(true);
            string wsl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "wsl.exe");
            if (!File.Exists(wsl))
            {
                throw new InvalidOperationException("wsl.exe not found. Run 'wsl --install' in an elevated PowerShell and reboot.");
            }

            if (stage != null) stage.Report("Checking WSL...");
            string status = ProcessUtil.Capture(wsl, "--status", 20000);
            if (string.IsNullOrEmpty(status))
            {
                throw new InvalidOperationException("WSL is not installed. Enable virtualization in BIOS, then run 'wsl --install' as Administrator and reboot.");
            }

            string cacheDir = Path.Combine(Path.GetTempPath(), "WinArch");
            Directory.CreateDirectory(cacheDir);
            string tarball = Path.Combine(cacheDir, BootstrapFile);

            if (stage != null) stage.Report("Downloading official Arch bootstrap tarball...");
            log("Fetching " + MirrorBase + "sha256sums.txt", LogKind.Info);
            string sums = DownloadString(MirrorBase + "sha256sums.txt");
            string expectedHash = FindSha256(sums, BootstrapFile);
            if (!File.Exists(tarball) || !string.Equals(Sha256File(tarball), expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                if (token.IsCancellationRequested) return;
                log("Downloading " + BootstrapFile + " (~180 MB)...", LogKind.Info);
                DownloadFile(MirrorBase + BootstrapFile, tarball);
            }
            if (!string.IsNullOrEmpty(expectedHash))
            {
                string actual = Sha256File(tarball);
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("SHA-256 mismatch for " + BootstrapFile + ". Expected " + expectedHash + ", got " + actual);
                }
                log("Verified bootstrap SHA-256: " + actual, LogKind.Success);
            }

            if (token.IsCancellationRequested) return;
            if (stage != null) stage.Report("Importing WSL distro " + DistroName + "...");
            string existing = ProcessUtil.Capture(wsl, "-l -q", 20000);
            if (existing.IndexOf(DistroName, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                log("Removing previous " + DistroName + " distro...", LogKind.Warning);
                Check(runner.Run(wsl, "--unregister " + DistroName, null, null, token), log, "wsl --unregister");
            }
            if (Directory.Exists(InstallDir))
            {
                try { Directory.Delete(InstallDir, true); }
                catch (Exception ex) { log("Could not remove old install dir: " + ex.Message, LogKind.Warning); }
            }
            Directory.CreateDirectory(InstallDir);

            string importArgs = "--import " + DistroName + " \"" + InstallDir + "\" \"" + tarball + "\"";
            log("wsl.exe " + importArgs, LogKind.Command);
            ProcessResult imported = runner.Run(wsl, importArgs, null, null, token);
            if (!imported.Succeeded)
            {
                throw new InvalidOperationException(
                    "wsl --import failed. Update WSL with 'wsl --update' (zstd import needs WSL 2.1.5+ / Windows 11 23H2+) " +
                    "or import the bootstrap tarball manually. Last output: " + (imported.FinalLine ?? ""));
            }

            if (stage != null) stage.Report("Bootstrapping pacman, keyring and archiso...");
            string script =
                "set -e\n" +
                "sed -i 's/^#Server/Server/' /etc/pacman.d/mirrorlist\n" +
                "grep -q '^\\[multilib\\]' /etc/pacman.conf || printf '\\n[multilib]\\nInclude = /etc/pacman.d/mirrorlist\\n' >> /etc/pacman.conf\n" +
                "pacman-key --init\n" +
                "pacman-key --populate archlinux\n" +
                "pacman -Sy --noconfirm archlinux-keyring\n" +
                "pacman -Syu --noconfirm archiso mtools dosfstools libisoburn squashfs-tools erofs-utils multilib-devel base-devel git sudo\n" +
                "id builder >/dev/null 2>&1 || useradd -m -s /bin/bash builder\n" +
                "echo 'builder ALL=(ALL) NOPASSWD: ALL' > /etc/sudoers.d/builder\n" +
                "chmod 440 /etc/sudoers.d/builder\n" +
                "modprobe loop 2>/dev/null || true\n" +
                "echo 'WinArch Arch WSL setup finished successfully.'\n";

            ProcessResult bootstrap = RunWslScript(wsl, DistroName, script, log, runner, token);
            Check(bootstrap, log, "Arch bootstrap");
            if (stage != null) stage.Report("Setup complete!");
            log("Setup complete: " + DistroName + " is ready to build ISOs.", LogKind.Success);
        }

        public static ProcessResult RunWslScript(string wsl, string distro, string script,
                                                 LogHandler log, ProcessRunner runner, CancellationToken token)
        {
            string args = "-d \"" + distro + "\" -u root -- bash -lc '" + ArchiveExtractor.EscapeSh(script) + "'";
            log("wsl.exe " + args, LogKind.Command);
            return runner.Run(wsl, args, null, null, token);
        }

        private static void Check(ProcessResult r, LogHandler log, string label)
        {
            if (!r.Succeeded)
            {
                throw new InvalidOperationException(label + " failed (exit " + r.ExitCode + "): " + (r.FinalLine ?? ""));
            }
        }

        private static string DownloadString(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (WebClient client = new WebClient())
            {
                client.Headers["User-Agent"] = "WinArch/1.0";
                return client.DownloadString(url);
            }
        }

        private static void DownloadFile(string url, string destination)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (WebClient client = new WebClient())
            {
                client.Headers["User-Agent"] = "WinArch/1.0";
                client.DownloadFile(url, destination);
            }
        }

        private static string FindSha256(string sums, string fileName)
        {
            using (StringReader sr = new StringReader(sums ?? string.Empty))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string[] parts = line.Trim().Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && string.Equals(parts[1], fileName, StringComparison.OrdinalIgnoreCase)
                        && Regex.IsMatch(parts[0], "^[0-9a-fA-F]{64}$"))
                    {
                        return parts[0];
                    }
                }
            }
            return null;
        }

        public static string Sha256File(string path)
        {
            using (FileStream fs = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(fs);
                StringBuilder sb = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }
                return sb.ToString();
            }
        }
    }

    /// <summary>
    /// Primary backend: run mkarchiso inside Arch Linux on WSL2 (native ext4 filesystem).
    /// </summary>
    public class WslBackend : IBuildBackend
    {
        private readonly string _distro;
        private readonly ProcessRunner _runner;
        private ProcessResult _lastBuild;

        public WslBackend(string distro)
        {
            _distro = string.IsNullOrEmpty(distro) ? WslSetup.DistroName : distro;
            _runner = new ProcessRunner(true);
        }

        public string Name { get { return "WSL2 Arch Linux"; } }
        public string Detail { get { return "wsl.exe -d " + _distro + " -u root (native ext4 work dir)"; } }
        public string Distro { get { return _distro; } }

        public bool IsAvailable()
        {
            string probe = ProcessUtil.Capture(WslExe(),
                "-d \"" + _distro + "\" -u root -- bash -lc 'command -v mkarchiso; . /etc/os-release; echo $ID'", 20000);
            return !string.IsNullOrEmpty(probe) &&
                   (probe.IndexOf("mkarchiso", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    probe.IndexOf("arch", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public List<string> CheckMissingPackages(ProfileInfo info, LogHandler log)
        {
            string official = ProcessUtil.Capture(WslExe(),
                "-d \"" + _distro + "\" -u root -- bash -lc 'pacman -Slq 2>/dev/null | sort -u'", 60000);
            HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (StringReader sr = new StringReader(official ?? string.Empty))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string pkg = line.Trim();
                    if (pkg.Length > 0)
                    {
                        known.Add(pkg);
                    }
                }
            }
            if (known.Count < 100)
            {
                if (log != null)
                {
                    log("pacman package index unavailable in WSL (" + known.Count + " entries); using built-in AUR hints only.", LogKind.Warning);
                }
                return null;
            }
            List<string> missing = new List<string>();
            foreach (string pkg in info.Packages)
            {
                if (!known.Contains(pkg))
                {
                    missing.Add(pkg);
                }
            }
            if (log != null)
            {
                log("Verified " + info.Packages.Count + " package(s) against " + known.Count +
                    " official Arch packages: " + missing.Count + " not found in official repos.",
                    missing.Count > 0 ? LogKind.Warning : LogKind.Success);
            }
            return missing;
        }

        public void Cancel()
        {
            _runner.Cancel();
            // Killing wsl.exe alone can leave the Linux processes running in the background.
            // Terminating the distro guarantees mkarchiso/pacman stop cleanly (user is asked first in GUI).
            try
            {
                ProcessUtil.Capture(WslExe(), "-t \"" + _distro + "\"", 15000);
            }
            catch (Exception)
            {
            }
        }

        public ProcessResult Build(BuildRequest req, LogHandler log)
        {
            string wsl = WslExe();
            string workRoot = "/root/winarch-work";
            string runId = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string wslProfile = workRoot + "/profile-" + runId;
            string wslWork = workRoot + "/work-" + runId;
            string wslOut = workRoot + "/out-" + runId;
            string aurRepo = workRoot + "/aur-repo";

            if (log != null)
            {
                log("Backend: " + Name + " (" + Detail + ")", LogKind.Info);
                log("Staging profile into WSL ext4 (" + wslProfile + ") for speed and POSIX permissions...", LogKind.Info);
            }

            // 1. AUR packages must be built first on the WSL host so the resulting local repo
            //    can be referenced from the staged pacman.conf before mkarchiso runs.
            IList<string> missing = req.MissingPackages ?? new List<string>();
            List<string> builtPackages = new List<string>();
            if (missing.Count > 0 && req.Aur == AurPolicy.Build)
            {
                builtPackages = BuildAurPackages(wsl, aurRepo, missing, log, req.Token);
                AppendLocalRepo(req.StagedProfileDir, aurRepo, builtPackages, missing, log);
            }

            // 2. Stage Windows profile copy into WSL native ext4 (not /mnt/c DrvFs).
            Directory.CreateDirectory(req.OutputDir);
            ProcessResult prep = RunScript(wsl, _distro,
                "mkdir -p '" + wslProfile + "' '" + wslWork + "' '" + wslOut + "' '" + aurRepo + "'\n" +
                (req.CleanWorkDir ? "rm -rf '" + workRoot + "/work'\n" : "") +
                "chmod -R a+rX,u+w '" + workRoot + "'\n",
                log, req.Token);
            if (!prep.Succeeded)
            {
                _lastBuild = prep;
                return prep;
            }
            StageIntoWsl(req.StagedProfileDir, wslProfile, log, req.Token);

            // 3. mkarchiso requires loop device support in WSL2 (modprobe loop).
            string mkScript =
                "set -o pipefail\n" +
                "modprobe loop 2>/dev/null || true\n" +
                "chmod -R a+rX,u+w '" + wslProfile + "'\n" +
                "mkarchiso -v -w '" + wslWork + "' -o '" + wslOut + "' '" + wslProfile + "'\n";
            if (log != null)
            {
                log("Running mkarchiso -v in WSL2...", LogKind.Command);
            }
            ProcessResult result = RunScript(wsl, _distro, mkScript, log, req.Token);
            _lastBuild = result;

            if (!result.Succeeded && !result.Cancelled && log != null)
            {
                string output = (result.FinalLine ?? string.Empty).ToLowerInvariant();
                if (output.Contains("loop") || output.Contains("mount"))
                {
                    log("WSL loop-mount hint: run 'wsl --update', ensure WSL2 with kernel loop support, " +
                        "then test 'wsl -d " + _distro + " -u root -- modprobe loop'.", LogKind.Warning);
                }
                log("mkarchiso failed (exit " + result.ExitCode + "). See log above.", LogKind.Error);
            }

            if (result.Succeeded)
            {
                string winOut = ArchiveExtractor.ToWslMountPath(req.OutputDir);
                string copyScript =
                    "set -e\n" +
                    "for f in '" + wslOut + "'/*.iso; do\n" +
                    "  [ -e \"$f\" ] || continue\n" +
                    "  cp -f \"$f\" '" + winOut + "'\n" +
                    "  echo \"Copied $(basename \"$f\") to " + winOut + "\"\n" +
                    "done\n";
                ProcessResult copied = RunScript(wsl, _distro, copyScript, log, req.Token);
                if (!copied.Succeeded)
                {
                    if (log != null) log("Warning: could not copy ISO to Windows output folder: " + (copied.FinalLine ?? ""), LogKind.Warning);
                }
                // Keep the WSL staging dir tidy on successful builds.
                RunScript(wsl, _distro,
                    "rm -rf '" + wslProfile + "' '" + wslWork + "' '" + wslOut + "'\n", null, req.Token);
            }
            return result;
        }

        private ProcessResult RunScript(string wsl, string distro, string script, LogHandler log, CancellationToken token)
        {
            return WslSetup.RunWslScript(wsl, distro, script, log, _runner, token);
        }

        /// <summary>
        /// Stream a tar archive created by Windows bsdtar directly into WSL's tar, extracting
        /// inside ext4. This avoids DrvFs permission/symlink issues and is much faster than
        /// letting mkarchiso operate on /mnt/c/... directly.
        /// Falls back to cp -a from /mnt/&lt;drive&gt; when Windows tar.exe is unavailable.
        /// </summary>
        private void StageIntoWsl(string windowsStagedDir, string wslProfile, LogHandler log, CancellationToken token)
        {
            string tar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "tar.exe");
            if (File.Exists(tar))
            {
                try
                {
                    ProcessResult piped = PipeTarToWsl(tar, windowsStagedDir, wslProfile, log, token);
                    if (piped.Succeeded)
                    {
                        return;
                    }
                    if (log != null)
                    {
                        log("Tar pipe to WSL failed; falling back to cp -a from /mnt/...", LogKind.Warning);
                    }
                }
                catch (Exception ex)
                {
                    if (log != null) log("Tar pipe error: " + ex.Message + "; using cp -a fallback.", LogKind.Warning);
                }
            }
            string src = ArchiveExtractor.ToWslMountPath(windowsStagedDir);
            RunScript(WslExe(), _distro,
                "cp -a '" + ArchiveExtractor.EscapeSh(src) + "/.' '" + wslProfile + "/'\n", log, token);
        }

        private ProcessResult PipeTarToWsl(string tarExe, string windowsStagedDir, string wslProfile,
                                           LogHandler log, CancellationToken token)
        {
            ProcessResult result = new ProcessResult();
            DateTime started = DateTime.UtcNow;
            ProcessStartInfo tarPsi = new ProcessStartInfo();
            tarPsi.FileName = tarExe;
            tarPsi.Arguments = "-cf - -C \"" + windowsStagedDir + "\" .";
            tarPsi.UseShellExecute = false;
            tarPsi.CreateNoWindow = true;
            tarPsi.RedirectStandardOutput = true;
            tarPsi.RedirectStandardError = true;

            string wslArgs = "-d \"" + _distro + "\" -u root -- tar -xf - -C '" + wslProfile + "'";
            ProcessStartInfo wslPsi = new ProcessStartInfo();
            wslPsi.FileName = WslExe();
            wslPsi.Arguments = wslArgs;
            wslPsi.UseShellExecute = false;
            wslPsi.CreateNoWindow = true;
            wslPsi.RedirectStandardInput = true;
            wslPsi.RedirectStandardOutput = true;
            wslPsi.RedirectStandardError = true;

            using (Process tar = new Process())
            using (Process wsl = new Process())
            {
                tar.StartInfo = tarPsi;
                wsl.StartInfo = wslPsi;
                try
                {
                    tar.Start();
                    wsl.Start();
                    Thread copier = new Thread(delegate()
                    {
                        try
                        {
                            tar.StandardOutput.BaseStream.CopyTo(wsl.StandardInput.BaseStream);
                            wsl.StandardInput.Close();
                        }
                        catch (Exception)
                        {
                            // Broken pipe if WSL tar failed; handled by exit code checks below.
                        }
                    });
                    copier.IsBackground = true;
                    copier.Start();

                    while (!tar.HasExited || !wsl.HasExited)
                    {
                        if (token.IsCancellationRequested)
                        {
                            result.Cancelled = true;
                            ProcessUtil.KillTree(tar.Id);
                            ProcessUtil.KillTree(wsl.Id);
                            break;
                        }
                        tar.WaitForExit(150);
                        wsl.WaitForExit(150);
                    }
                    copier.Join(2000);
                    result.ExitCode = wsl.HasExited ? wsl.ExitCode : -1;
                    if (result.ExitCode != 0 && log != null)
                    {
                        string err = ProcessUtil.StripAnsi(wsl.StandardError.ReadToEnd());
                        if (!string.IsNullOrEmpty(err)) log(err, LogKind.Error);
                    }
                }
                catch (Exception ex)
                {
                    if (log != null) log("Staging pipe exception: " + ex.Message, LogKind.Warning);
                    result.ExitCode = -1;
                }
            }
            result.Duration = DateTime.UtcNow - started;
            return result;
        }

        /// <summary>
        /// Install yay + build missing AUR packages as non-root user 'builder', then publish
        /// the resulting .pkg.tar.zst files into a local pacman repo usable by mkarchiso.
        /// </summary>
        private List<string> BuildAurPackages(string wsl, string aurRepo, IList<string> missing,
                                              LogHandler log, CancellationToken token)
        {
            List<string> built = new List<string>();
            if (log != null)
            {
                log("AUR build policy: installing base-devel, git and yay; building as non-root user 'builder'...", LogKind.Warning);
            }
            string builderHome = "/home/builder";
            string script =
                "set -e\n" +
                "pacman -Sy --noconfirm base-devel git sudo\n" +
                "id builder >/dev/null 2>&1 || useradd -m -s /bin/bash builder\n" +
                "echo 'builder ALL=(ALL) NOPASSWD: ALL' > /etc/sudoers.d/builder\n" +
                "chmod 440 /etc/sudoers.d/builder\n" +
                "mkdir -p '" + aurRepo + "'\n" +
                "chown -R builder:builder '" + builderHome + "'\n" +
                "sudo -u builder bash -lc 'cd ~ && [ -d yay ] || git clone --depth 1 https://aur.archlinux.org/yay.git'\n" +
                "sudo -u builder bash -lc 'cd ~/yay && makepkg -si --noconfirm'\n";

            ProcessResult prep = RunScript(wsl, _distro, script, log, token);
            if (!prep.Succeeded)
            {
                if (log != null) log("Could not prepare yay/AUR build environment: " + (prep.FinalLine ?? ""), LogKind.Error);
                return built;
            }

            foreach (string pkg in missing)
            {
                if (token.IsCancellationRequested) break;
                if (log != null) log("Building AUR package: " + pkg, LogKind.Info);
                string buildScript =
                    "set -e\n" +
                    "sudo -u builder bash -lc 'cd ~ && yay -S --noconfirm --removemake --cleanafter " + pkg + "'\n" +
                    "cp -f " + builderHome + "/*.pkg.tar.zst '" + aurRepo + "/' 2>/dev/null || true\n" +
                    "cd '" + aurRepo + "' && repo-add -n -R winarch-aur.db.tar.gz *.pkg.tar.zst\n";
                ProcessResult r = RunScript(wsl, _distro, buildScript, log, token);
                if (!r.Succeeded)
                {
                    if (log != null) log("Failed to build AUR package '" + pkg + "'. It will be skipped.", LogKind.Warning);
                    continue;
                }
                built.Add(pkg);
            }
            return built;
        }

        private static void AppendLocalRepo(string stagedDir, string aurRepo, IList<string> built,
                                            IList<string> missing, LogHandler log)
        {
            string conf = Path.Combine(stagedDir, "pacman.conf");
            StringBuilder sb = new StringBuilder();
            if (File.Exists(conf))
            {
                sb.Append(File.ReadAllText(conf, Encoding.UTF8));
            }
            // This file:// path is resolved on the WSL host where mkarchiso invokes pacman.
            sb.AppendLine();
            sb.AppendLine("[winarch-aur]");
            sb.AppendLine("SigLevel = Optional TrustAll");
            sb.AppendLine("Server = file://" + aurRepo);
            File.WriteAllText(conf, sb.ToString(), new UTF8Encoding(false));

            string pkgFile = Path.Combine(stagedDir, "packages.x86_64");
            if (File.Exists(pkgFile) && built.Count > 0)
            {
                HashSet<string> ok = new HashSet<string>(built, StringComparer.OrdinalIgnoreCase);
                List<string> lines = new List<string>();
                foreach (string line in File.ReadAllLines(pkgFile, Encoding.UTF8))
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length > 0 && trimmed[0] != '#' &&
                        !trimmed.StartsWith("lib32-", StringComparison.OrdinalIgnoreCase) &&
                        ok.Contains(trimmed))
                    {
                        // Already present from original profile; keep.
                        lines.Add(line);
                        ok.Remove(trimmed);
                    }
                    else
                    {
                        lines.Add(line);
                    }
                }
                foreach (string remaining in ok)
                {
                    lines.Add(remaining);
                }
                File.WriteAllLines(pkgFile, lines.ToArray(), new UTF8Encoding(false));
            }
            if (log != null)
            {
                log("Local AUR repo configured in staged pacman.conf (" + built.Count + "/" + missing.Count + " built).", LogKind.Info);
            }
        }

        private static string WslExe()
        {
            string sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "wsl.exe");
            return File.Exists(sys32) ? sys32 : "wsl.exe";
        }
    }

    /// <summary>
    /// Fallback backend: privileged Arch Linux container via Docker Desktop.
    /// </summary>
    public class DockerBackend : IBuildBackend
    {
        private readonly ProcessRunner _runner = new ProcessRunner(true);

        public string Name { get { return "Docker Desktop"; } }
        public string Detail { get { return "docker run --privileged archlinux:latest"; } }

        public bool IsAvailable()
        {
            string ver = ProcessUtil.Capture("docker.exe", "info --format \"{{.ServerVersion}}\"", 20000);
            return !string.IsNullOrEmpty(ver) && Regex.IsMatch(ver, @"\d+\.\d+");
        }

        public List<string> CheckMissingPackages(ProfileInfo info, LogHandler log)
        {
            string official = ProcessUtil.Capture("docker.exe",
                "run --rm archlinux:latest bash -lc 'pacman -Sy --noconfirm >/dev/null 2>&1; pacman -Slq'", 180000);
            HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (StringReader sr = new StringReader(official ?? string.Empty))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    string pkg = line.Trim();
                    if (pkg.Length > 0) known.Add(pkg);
                }
            }
            if (known.Count < 100)
            {
                if (log != null) log("Could not query Docker pacman index; using AUR hints only.", LogKind.Warning);
                return null;
            }
            List<string> missing = new List<string>();
            foreach (string pkg in info.Packages)
            {
                if (!known.Contains(pkg)) missing.Add(pkg);
            }
            return missing;
        }

        public void Cancel()
        {
            _runner.Cancel();
            string containers = ProcessUtil.Capture("docker.exe", "ps -q --filter ancestor=archlinux:latest", 10000);
            if (!string.IsNullOrEmpty(containers))
            {
                string ids = containers.Replace("\r", " ").Replace("\n", " ").Trim();
                ProcessUtil.Capture("docker.exe", "rm -f " + ids, 15000);
            }
        }

        public ProcessResult Build(BuildRequest req, LogHandler log)
        {
            if (log != null) log("Backend: " + Name + " (" + Detail + ")", LogKind.Info);
            IList<string> missing = req.MissingPackages ?? new List<string>();
            if (missing.Count > 0 && req.Aur == AurPolicy.Build)
            {
                string msg = "AUR package builds with yay require the WSL2 Arch backend (needs a non-root 'builder' user). " +
                             "Use 'Setup WSL Arch' or switch the missing-package policy to Skip.";
                if (log != null) log(msg, LogKind.Error);
                ProcessResult failure = new ProcessResult();
                failure.ExitCode = 2;
                return failure;
            }
            string installCmd = "pacman -Sy --noconfirm archiso mtools dosfstools libisoburn squashfs-tools erofs-utils multilib-devel";
            string script = installCmd + " && mkdir -p /work /out && mkarchiso -v -w /work -o /out /profile";
            string args = "run --rm --privileged " +
                          "-v \"" + req.StagedProfileDir + ":/profile:ro\" " +
                          "-v \"" + req.OutputDir + ":/out\" " +
                          "archlinux:latest bash -lc \"" + script.Replace("\"", "\\\"") + "\"";
            if (log != null) log("docker.exe " + args, LogKind.Command);
            return _runner.Run("docker.exe", args, null, null, req.Token);
        }
    }
}
