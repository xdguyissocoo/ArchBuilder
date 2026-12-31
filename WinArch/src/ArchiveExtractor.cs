using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace WinArch
{
    /// <summary>
    /// Windows-side archive extraction with zip-slip / path-traversal protection.
    /// .zip uses System.IO.Compression; .tar.gz/.tar.xz/.tar.zst use Windows 10+ bsdtar.exe
    /// with a WSL fallback when bsdtar lacks zstd support.
    /// </summary>
    public static class ArchiveExtractor
    {
        public static bool IsArchive(string path)
        {
            string ext = Path.GetExtension(path);
            return ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".tar.gz", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".tgz", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".tar.xz", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".txz", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".tar.zst", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".tzst", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".tar", StringComparison.OrdinalIgnoreCase);
        }

        public static string Extract(string archivePath, string targetDir, LogHandler log)
        {
            if (!File.Exists(archivePath))
            {
                throw new FileNotFoundException("Archive not found", archivePath);
            }
            string ext = Path.GetExtension(archivePath).ToLowerInvariant();
            Directory.CreateDirectory(targetDir);

            if (ext == ".zip")
            {
                ExtractZip(archivePath, targetDir, log);
            }
            else
            {
                ExtractTar(archivePath, targetDir, log);
            }
            return ProfileAnalyzer.FindProfileRoot(targetDir);
        }

        private static void Log(LogHandler log, string msg, LogKind kind)
        {
            if (log != null)
            {
                log(msg, kind);
            }
        }

        private static void ExtractZip(string archivePath, string targetDir, LogHandler log)
        {
            string rootFull = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            int count = 0;
            using (ZipArchive zip = ZipFile.OpenRead(archivePath))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string name = entry.FullName.Replace('/', '\\');
                    if (!IsSafeRelativePath(name, rootFull))
                    {
                        throw new InvalidDataException("Unsafe path in ZIP archive (zip-slip blocked): " + entry.FullName);
                    }
                    string full = Path.GetFullPath(Path.Combine(targetDir, name));
                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(full);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(full));
                    entry.ExtractToFile(full, true);
                    count++;
                }
            }
            Log(log, "Extracted " + count + " file(s) from ZIP archive.", LogKind.Success);
        }

        private static bool IsSafeRelativePath(string relativeName, string rootFull)
        {
            if (string.IsNullOrEmpty(relativeName))
            {
                return false;
            }
            string name = relativeName.Replace('/', '\\');
            if (Path.IsPathRooted(name) || (name.Length >= 2 && name[1] == ':'))
            {
                return false;
            }
            string[] parts = name.Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                return false;
            }
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == "..")
                {
                    return false;
                }
            }
            string candidate;
            try
            {
                candidate = Path.GetFullPath(Path.Combine(rootFull, name));
            }
            catch (Exception)
            {
                return false;
            }
            return candidate.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSafeTarEntry(string entry)
        {
            if (string.IsNullOrEmpty(entry))
            {
                return true;
            }
            string normalized = entry.Replace('/', '\\');
            if (normalized.StartsWith("\\", StringComparison.Ordinal) ||
                (normalized.Length >= 2 && normalized[1] == ':'))
            {
                return false;
            }
            string[] parts = normalized.Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == "..")
                {
                    return false;
                }
            }
            return true;
        }

        private static string WindowsTarPath()
        {
            string candidate = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "tar.exe");
            return File.Exists(candidate) ? candidate : "tar.exe";
        }

        private static void ValidateTarListing(string listing)
        {
            using (StringReader sr = new StringReader(listing))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (!IsSafeTarEntry(line))
                    {
                        throw new InvalidDataException("Unsafe path in tar archive (path traversal blocked): " + line);
                    }
                }
            }
        }

        private static void ExtractTar(string archivePath, string targetDir, LogHandler log)
        {
            string tar = WindowsTarPath();
            string listing = ProcessUtil.Capture(tar, "-tf \"" + archivePath + "\"", targetDir, 120000);
            ValidateTarListing(listing);

            string quote = " -xf \"" + archivePath + "\" -C \"" + targetDir + "\"";
            ProcessResult res = RunSimple(tar, quote, targetDir);
            if (!res.Succeeded)
            {
                string hint = (res.FinalLine ?? string.Empty).ToLowerInvariant();
                bool zstdIssue = hint.Contains("zstd") || hint.Contains("unknown filter") ||
                                 hint.Contains("unrecognized archive format") || hint.Contains("zstandard");
                string ext = Path.GetExtension(archivePath).ToLowerInvariant();
                if (zstdIssue && (ext == ".tar.zst" || ext == ".tzst"))
                {
                    Log(log, "Windows bsdtar cannot read .tar.zst; falling back to WSL tar --zstd...", LogKind.Warning);
                    ExtractZstWithWsl(archivePath, targetDir);
                    Log(log, "Extracted archive via WSL.", LogKind.Success);
                    return;
                }
                throw new IOException("tar.exe failed with exit code " + res.ExitCode + ": " + (res.FinalLine ?? "unknown error"));
            }
            Log(log, "Extracted tar archive with Windows bsdtar.", LogKind.Success);
        }

        private static void ExtractZstWithWsl(string archivePath, string targetDir)
        {
            string wslArchive = ToWslMountPath(archivePath);
            string wslTarget = ToWslMountPath(targetDir);
            string script = "mkdir -p '" + EscapeSh(wslTarget) + "' && tar --zstd -xf '" +
                            EscapeSh(wslArchive) + "' -C '" + EscapeSh(wslTarget) + "'";
            string output = ProcessUtil.Capture("wsl.exe", "-u root -- bash -lc '" + script + "'", 600000);
            if (output != null && output.IndexOf("No distribution", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new InvalidOperationException("No WSL distribution is installed; cannot extract .tar.zst. Install WSL2 or extract the archive manually.");
            }
        }

        /// <summary>
        /// Convert C:\path\to\file to /mnt/c/path/to/file for WSL commands.
        /// </summary>
        public static string ToWslMountPath(string windowsPath)
        {
            string full = Path.GetFullPath(windowsPath).Replace('\\', '/');
            if (full.Length >= 2 && char.IsLetter(full[0]) && full[1] == ':')
            {
                return "/mnt/" + char.ToLowerInvariant(full[0]) + full.Substring(2);
            }
            return full;
        }

        public static string EscapeSh(string value)
        {
            return (value ?? string.Empty).Replace("'", "'\\''");
        }

        private static ProcessResult RunSimple(string file, string arguments, string workingDir)
        {
            ProcessRunner runner = new ProcessRunner(true);
            return runner.Run(file, arguments, workingDir, null, new System.Threading.CancellationToken(false));
        }
    }
}
