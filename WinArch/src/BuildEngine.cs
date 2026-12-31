using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace WinArch
{
    public class BuildOptions
    {
        public string InputPath;
        public string OutputDir;
        public BackendKind Backend = BackendKind.Auto;
        public bool AssumeYes;
        public AurPolicy Aur = AurPolicy.Skip;
        public bool EnableMultilibAuto = true;
        public bool AlwaysMultilib;
        public bool CleanWorkDir = true;
        public string Distro;
    }

    public class BuildOutcome
    {
        public bool Success;
        public bool Cancelled;
        public string Message = string.Empty;
        public string IsoPath;
        public string Sha256;
        public long IsoSize;
        public ProfileInfo Info;
        public List<string> MissingPackages = new List<string>();
    }

    /// <summary>
    /// Shared build pipeline for GUI and CLI: extract, analyze, check packages,
    /// stage a private profile copy, invoke backend, hash the resulting ISO.
    /// </summary>
    public static class BuildEngine
    {
        /// <param name="decide">Optional interactive callback returning the chosen AurPolicy, or null to use opt.Aur.</param>
        public static BuildOutcome Run(BuildOptions opt, LogHandler log, IProgress<string> stage,
                                       CancellationToken token, Func<List<string>, AurPolicy> decide)
        {
            BuildOutcome outcome = new BuildOutcome();
            Action<string> setStage = delegate(string text)
            {
                if (stage != null) stage.Report(text);
            };
            Action<string, LogKind> emit = delegate(string line, LogKind kind)
            {
                if (log != null) log(line, kind);
            };

            if (string.IsNullOrEmpty(opt.InputPath) || !File.Exists(opt.InputPath) && !Directory.Exists(opt.InputPath))
            {
                outcome.Message = "Input path does not exist: " + opt.InputPath;
                emit(outcome.Message, LogKind.Error);
                return outcome;
            }

            string scratch = Path.Combine(Path.GetTempPath(), "WinArch");
            Directory.CreateDirectory(scratch);
            string workId = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string extractedDir = null;

            try
            {
                setStage("Preparing profile...");
                string profileDir;
                if (File.Exists(opt.InputPath) && ArchiveExtractor.IsArchive(opt.InputPath))
                {
                    extractedDir = Path.Combine(scratch, "extract-" + workId);
                    emit("Extracting archive: " + opt.InputPath, LogKind.Info);
                    profileDir = ArchiveExtractor.Extract(opt.InputPath, extractedDir, log);
                }
                else if (Directory.Exists(opt.InputPath))
                {
                    profileDir = ProfileAnalyzer.FindProfileRoot(opt.InputPath);
                }
                else
                {
                    outcome.Message = "Unsupported input file: " + opt.InputPath;
                    emit(outcome.Message, LogKind.Error);
                    return outcome;
                }

                ProfileInfo info = ProfileAnalyzer.Analyze(profileDir);
                outcome.Info = info;
                if (!info.IsValid)
                {
                    outcome.Message = "Not a valid ArchISO profile (missing profiledef.sh or packages.<arch>): " + profileDir;
                    emit(outcome.Message, LogKind.Error);
                    return outcome;
                }
                foreach (string w in info.Warnings)
                {
                    emit("Profile note: " + w, LogKind.Warning);
                }
                emit("Profile: " + info.IsoName + " " + info.IsoVersion + " (" + info.IsoLabel + "), " +
                     info.Packages.Count + " package(s), bootmodes: " + string.Join(" ", info.BootModes.ToArray()),
                     LogKind.Info);

                if (string.IsNullOrEmpty(opt.OutputDir))
                {
                    if (File.Exists(opt.InputPath))
                    {
                        opt.OutputDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(opt.InputPath)), "out");
                    }
                    else
                    {
                        opt.OutputDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(opt.InputPath)), "out");
                    }
                }
                Directory.CreateDirectory(opt.OutputDir);

                setStage("Detecting backend...");
                IBuildBackend backend = SelectBackend(opt, log);
                if (backend == null)
                {
                    outcome.Message = "No build backend available. Click 'Setup WSL Arch' or install Docker Desktop. " +
                                      "Run 'WinArch.exe --doctor' for details.";
                    emit(outcome.Message, LogKind.Error);
                    return outcome;
                }

                setStage("Checking packages...");
                List<string> missing = backend.CheckMissingPackages(info, log);
                if (missing == null)
                {
                    missing = new List<string>(info.KnownOrLikelyAurPackages);
                }
                outcome.MissingPackages = missing;

                bool enableMultilib = opt.AlwaysMultilib || (opt.EnableMultilibAuto && info.HasLib32Packages);
                if (enableMultilib)
                {
                    emit("lib32- packages detected: [multilib] will be auto-enabled in the staged pacman.conf only.",
                         LogKind.Warning);
                }

                if (missing.Count > 0)
                {
                    emit("The following " + missing.Count + " package(s) were not found in official Arch repos:",
                         LogKind.Warning);
                    emit("  " + string.Join(", ", missing.ToArray()), LogKind.Warning);
                    if (decide != null && !opt.AssumeYes)
                    {
                        opt.Aur = decide(missing);
                    }
                }

                if (missing.Count > 0 && opt.Aur == AurPolicy.Error)
                {
                    outcome.Message = "Aborted because " + missing.Count + " missing/AUR package(s) were found.";
                    emit(outcome.Message, LogKind.Error);
                    return outcome;
                }

                List<string> skip = (missing.Count > 0 && opt.Aur == AurPolicy.Skip) ? missing : new List<string>();
                if (skip.Count > 0)
                {
                    emit("Policy: Skip missing packages (recommended for a quick build). Original profile is untouched.",
                         LogKind.Warning);
                }

                setStage("Staging profile...");
                string stagedDir = Path.Combine(scratch, "staging-" + workId);
                ProfileAnalyzer.StageProfile(profileDir, stagedDir, info, enableMultilib, skip, log);

                BuildRequest req = new BuildRequest();
                req.StagedProfileDir = stagedDir;
                req.OutputDir = opt.OutputDir;
                req.EnableMultilib = enableMultilib;
                req.CleanWorkDir = opt.CleanWorkDir;
                req.Aur = opt.Aur;
                req.MissingPackages = missing;
                req.Distro = opt.Distro;
                req.Token = token;

                setStage("Building ISO (" + backend.Name + ")...");
                ProcessResult result = backend.Build(req, log);
                outcome.Cancelled = result.Cancelled;
                if (result.Cancelled)
                {
                    outcome.Message = "Build cancelled.";
                    emit(outcome.Message, LogKind.Warning);
                    return outcome;
                }
                if (!result.Succeeded)
                {
                    outcome.Message = "Build failed (exit " + result.ExitCode + "). See log for details.";
                    emit(outcome.Message, LogKind.Error);
                    return outcome;
                }

                setStage("Verifying output...");
                string iso = FindIso(opt.OutputDir);
                if (iso == null)
                {
                    outcome.Message = "mkarchiso reported success but no .iso was found in " + opt.OutputDir;
                    emit(outcome.Message, LogKind.Error);
                    return outcome;
                }
                outcome.IsoPath = iso;
                outcome.IsoSize = new FileInfo(iso).Length;
                emit("Computing SHA-256 for " + Path.GetFileName(iso) + "...", LogKind.Info);
                outcome.Sha256 = WslSetup.Sha256File(iso);
                outcome.Success = true;
                outcome.Message = "ISO built successfully: " + iso;
                emit(outcome.Message, LogKind.Success);
                emit("SHA-256: " + outcome.Sha256, LogKind.Success);
                setStage("Done!");
                return outcome;
            }
            catch (OperationCanceledException)
            {
                outcome.Cancelled = true;
                outcome.Message = "Build cancelled.";
                emit(outcome.Message, LogKind.Warning);
                return outcome;
            }
            catch (Exception ex)
            {
                outcome.Message = ex.GetType().Name + ": " + ex.Message;
                emit(outcome.Message, LogKind.Error);
                return outcome;
            }
            finally
            {
                if (extractedDir != null)
                {
                    try { Directory.Delete(extractedDir, true); }
                    catch (Exception) { }
                }
            }
        }

        private static IBuildBackend SelectBackend(BuildOptions opt, LogHandler log)
        {
            DoctorReport doctor = EnvironmentDoctor.Inspect(log);
            if (opt.Backend == BackendKind.Wsl)
            {
                WslBackend w = new WslBackend(opt.Distro ?? doctor.RecommendedDistro);
                return w.IsAvailable() ? (IBuildBackend)w : null;
            }
            if (opt.Backend == BackendKind.Docker)
            {
                DockerBackend d = new DockerBackend();
                return d.IsAvailable() ? (IBuildBackend)d : null;
            }
            if (doctor.WslArchReady)
            {
                return new WslBackend(opt.Distro ?? doctor.RecommendedDistro);
            }
            DockerBackend docker = new DockerBackend();
            if (docker.IsAvailable())
            {
                return docker;
            }
            return null;
        }

        public static string FindIso(string outputDir)
        {
            if (!Directory.Exists(outputDir))
            {
                return null;
            }
            string[] files = Directory.GetFiles(outputDir, "*.iso", SearchOption.TopDirectoryOnly);
            string newest = null;
            DateTime latest = DateTime.MinValue;
            foreach (string f in files)
            {
                DateTime t = File.GetLastWriteTimeUtc(f);
                if (newest == null || t > latest)
                {
                    newest = f;
                    latest = t;
                }
            }
            return newest;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
            return (bytes / (1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture) + " MB";
        }

        public static string FindQemu()
        {
            return ProcessUtil.FindOnPath("qemu-system-x86_64.exe");
        }
    }
}
