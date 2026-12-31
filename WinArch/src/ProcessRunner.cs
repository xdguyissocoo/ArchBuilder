using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace WinArch
{
    public enum LogKind
    {
        Info,
        StdOut,
        StdErr,
        Command,
        Success,
        Warning,
        Error
    }

    public class LogEventArgs : EventArgs
    {
        public readonly string Line;
        public readonly LogKind Kind;

        public LogEventArgs(string line, LogKind kind)
        {
            Line = line;
            Kind = kind;
        }
    }

    public delegate void LogHandler(string line, LogKind kind);

    public class ProcessResult
    {
        public int ExitCode;
        public bool Cancelled;
        public TimeSpan Duration;
        public string FinalLine;
        public bool Succeeded
        {
            get { return !Cancelled && ExitCode == 0; }
        }
    }

    /// <summary>
    /// Helpers for launching Windows/WSL processes without deadlocking on redirected pipes.
    /// </summary>
    public static class ProcessUtil
    {
        // CSI sequences, OSC sequences, and bare carriage returns used by pacman/mkarchiso progress.
        private static readonly Regex AnsiRegex = new Regex(
            "\u001B\\[[0-9;?]*[ -/]*[@-~]|\u001B\\][^\u0007\u001B]*(?:\u0007|\u001B\\\\)|\u001B[()][A-Za-z0-9]",
            RegexOptions.Compiled);

        public static string StripAnsi(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }
            string cleaned = AnsiRegex.Replace(text, string.Empty);
            cleaned = cleaned.Replace("\u0000", string.Empty);
            return cleaned.TrimEnd('\r');
        }

        /// <summary>
        /// wsl.exe -l -q emits UTF-16LE; most other tools emit UTF-8 (or OEM on legacy Windows).
        /// Detect BOM / NUL bytes and decode accordingly.
        /// </summary>
        public static string SmartDecode(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return string.Empty;
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            }
            int nuls = 0;
            for (int i = 1; i < Math.Min(bytes.Length, 64); i += 2)
            {
                if (bytes[i] == 0)
                {
                    nuls++;
                }
            }
            if (nuls > 2)
            {
                return Encoding.Unicode.GetString(bytes).TrimEnd('\0');
            }
            return new UTF8Encoding(false, false).GetString(bytes);
        }

        public static string Capture(string fileName, string arguments, int timeoutMs)
        {
            return Capture(fileName, arguments, null, timeoutMs);
        }

        public static string Capture(string fileName, string arguments, string workingDir, int timeoutMs)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = fileName;
            psi.Arguments = arguments;
            psi.WorkingDirectory = workingDir ?? Environment.CurrentDirectory;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = new UTF8Encoding(false);
            psi.StandardErrorEncoding = new UTF8Encoding(false);

            using (Process p = new Process())
            {
                p.StartInfo = psi;
                if (!p.Start())
                {
                    return string.Empty;
                }
                byte[] stdout = ReadAllBytes(p.StandardOutput.BaseStream);
                byte[] stderr = ReadAllBytes(p.StandardError.BaseStream);
                if (!p.WaitForExit(timeoutMs))
                {
                    KillTree(p.Id);
                    return string.Empty;
                }
                string text = SmartDecode(stdout);
                string err = SmartDecode(stderr);
                if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(err))
                {
                    return StripAnsi(err);
                }
                return StripAnsi(text);
            }
        }

        private static byte[] ReadAllBytes(Stream stream)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int read;
                while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
        }

        /// <summary>
        /// Kill a process and all of its children (taskkill /T /F).
        /// </summary>
        public static void KillTree(int pid)
        {
            try
            {
                string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string taskkill = Path.Combine(windir, "System32", "taskkill.exe");
                if (!File.Exists(taskkill))
                {
                    taskkill = "taskkill.exe";
                }
                ProcessStartInfo psi = new ProcessStartInfo(taskkill, "/PID " + pid + " /T /F");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(5000);
                }
            }
            catch (Exception)
            {
                // Process may already have exited; ignore.
            }
        }

        public static string FindOnPath(string exeName)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string dir in pathEnv.Split(new char[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (Exception)
                {
                    // Invalid PATH entry; skip.
                }
            }
            return null;
        }

        public static void OpenShellTarget(string path)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(path);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Exception)
            {
                // Caller may show a message; never crash on a failed shell open.
            }
        }
    }

    /// <summary>
    /// Asynchronous process runner with redirected stdout/stderr, cancellation and log events.
    /// Uses BeginOutputReadLine/BeginErrorReadLine so neither pipe can fill and deadlock the child.
    /// </summary>
    public class ProcessRunner
    {
        public event EventHandler<LogEventArgs> Line;

        private readonly bool _stripAnsi;
        private Process _activeProcess;
        private readonly object _sync = new object();
        private string _lastLine = string.Empty;

        public ProcessRunner(bool stripAnsi)
        {
            _stripAnsi = stripAnsi;
        }

        public string LastLine
        {
            get { lock (_sync) { return _lastLine; } }
        }

        public void Cancel()
        {
            Process p;
            lock (_sync)
            {
                p = _activeProcess;
            }
            if (p != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        ProcessUtil.KillTree(p.Id);
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        public ProcessResult Run(string fileName, string arguments, string workingDir,
                                 IDictionary<string, string> environment, CancellationToken token)
        {
            return Run(fileName, arguments, workingDir, environment, null, token);
        }

        public ProcessResult Run(string fileName, string arguments, string workingDir,
                                 IDictionary<string, string> environment, string stdin,
                                 CancellationToken token)
        {
            ProcessResult result = new ProcessResult();
            DateTime started = DateTime.UtcNow;

            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = fileName;
            psi.Arguments = arguments ?? string.Empty;
            psi.WorkingDirectory = string.IsNullOrEmpty(workingDir) ? Environment.CurrentDirectory : workingDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardInput = stdin != null;
            psi.StandardOutputEncoding = new UTF8Encoding(false);
            psi.StandardErrorEncoding = new UTF8Encoding(false);
            if (environment != null)
            {
                foreach (KeyValuePair<string, string> kv in environment)
                {
                    psi.EnvironmentVariables[kv.Key] = kv.Value;
                }
            }

            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.EnableRaisingEvents = true;
                p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    Emit(e.Data, LogKind.StdOut);
                };
                p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    Emit(e.Data, LogKind.StdErr);
                };

                lock (_sync)
                {
                    _activeProcess = p;
                }

                try
                {
                    if (!p.Start())
                    {
                        result.ExitCode = -1;
                        return result;
                    }
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    System.Threading.Thread writer = null;
                    if (stdin != null)
                    {
                        string data = stdin;
                        writer = new System.Threading.Thread(delegate()
                        {
                            try
                            {
                                p.StandardInput.Write(data);
                                p.StandardInput.Flush();
                                p.StandardInput.Close();
                            }
                            catch (Exception)
                            {
                                // Child exited early; ignore broken pipe.
                            }
                        });
                        writer.IsBackground = true;
                        writer.Start();
                    }

                    while (!p.WaitForExit(200))
                    {
                        if (token.IsCancellationRequested)
                        {
                            result.Cancelled = true;
                            try
                            {
                                if (!p.HasExited)
                                {
                                    ProcessUtil.KillTree(p.Id);
                                }
                            }
                            catch (Exception)
                            {
                            }
                            break;
                        }
                    }
                    // Give asynchronous pipe readers a moment to flush buffered lines.
                    p.WaitForExit(2000);
                    if (writer != null)
                    {
                        writer.Join(1000);
                    }
                    result.ExitCode = p.HasExited ? p.ExitCode : -1;
                }
                catch (Exception ex)
                {
                    Emit("Process error (" + fileName + "): " + ex.Message, LogKind.Error);
                    result.ExitCode = -1;
                }
                finally
                {
                    lock (_sync)
                    {
                        _activeProcess = null;
                    }
                }
            }
            result.Duration = DateTime.UtcNow - started;
            result.FinalLine = LastLine;
            return result;
        }

        private void Emit(string raw, LogKind kind)
        {
            if (raw == null)
            {
                return;
            }
            string line = _stripAnsi ? ProcessUtil.StripAnsi(raw) : raw.TrimEnd('\r');
            // Handle progress bars that use CR without LF.
            string[] parts = line.Split(new char[] { '\r' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string text = parts[i].TrimEnd();
                if (text.Length == 0)
                {
                    continue;
                }
                lock (_sync)
                {
                    _lastLine = text;
                }
                EventHandler<LogEventArgs> handler = Line;
                if (handler != null)
                {
                    handler(this, new LogEventArgs(text, kind));
                }
            }
        }
    }
}
