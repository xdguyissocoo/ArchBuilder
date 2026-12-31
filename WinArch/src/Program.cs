using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WinArch
{
    internal static class Program
    {
        private const uint ATTACH_PARENT_PROCESS = 0xFFFFFFFF;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AllocConsole();

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

            bool cli = false;
            if (args.Length > 0)
            {
                string a0 = args[0].ToLowerInvariant();
                cli = a0 == "--cli" || a0 == "--doctor" || a0 == "-h" || a0 == "--help" || a0 == "--version";
            }
            if (cli)
            {
                AttachParentConsole();
                try
                {
                    return RunCli(args);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("WinArch error: " + ex.Message);
                    Console.Out.Flush();
                    Console.Error.Flush();
                    return 1;
                }
            }

            Application.ThreadException += delegate(object sender, System.Threading.ThreadExceptionEventArgs e)
            {
                MessageBox.Show("Unhandled UI error: " + e.Exception.Message,
                    "WinArch", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                Exception ex = e.ExceptionObject as Exception;
                if (ex != null)
                {
                    MessageBox.Show("Unhandled error: " + ex.Message,
                        "WinArch", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            Application.Run(new MainForm());
            return 0;
        }

        private static void AttachParentConsole()
        {
            if (!AttachConsole(ATTACH_PARENT_PROCESS))
            {
                AllocConsole();
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine("WinArch 1.0 - ArchISO Builder for Windows");
            Console.WriteLine();
            Console.WriteLine("Usage:");
            Console.WriteLine("  WinArch.exe                                   Launch the graphical builder");
            Console.WriteLine("  WinArch.exe --doctor                          Check WSL2 / Docker environment");
            Console.WriteLine("  WinArch.exe --cli build <input> [options]     Build an ISO from a profile or archive");
            Console.WriteLine("  WinArch.exe --cli doctor                      Alias for --doctor");
            Console.WriteLine();
            Console.WriteLine("Build options:");
            Console.WriteLine("  -o, --output <dir>        Output folder (default: <input_parent>\\out)");
            Console.WriteLine("  --backend wsl|docker      Force a backend (default: auto-detect)");
            Console.WriteLine("  --distro <name>           WSL distribution name (default: ArchWinArch or detected Arch distro)");
            Console.WriteLine("  --aur skip|build|error    Missing/AUR package policy (default: skip)");
            Console.WriteLine("  --multilib auto|on|off    [multilib] handling (default: auto when lib32- packages present)");
            Console.WriteLine("  --no-clean                Do not clean old work directories");
            Console.WriteLine("  --yes                     Non-interactive: accept default skip policy without prompts");
            Console.WriteLine();
            Console.WriteLine("Examples:");
            Console.WriteLine("  WinArch.exe --doctor");
            Console.WriteLine("  WinArch.exe --cli build C:\\archiso\\releng -o C:\\iso-out --yes");
            Console.WriteLine("  WinArch.exe --cli build C:\\downloads\\my-profile.tar.zst --aur skip --yes");
        }

        private static int RunCli(string[] args)
        {
            if (args.Length == 0 || args[0] == "--help" || args[0] == "-h")
            {
                PrintHelp();
                return 0;
            }
            if (args[0] == "--version")
            {
                Console.WriteLine("WinArch 1.0.0 (xdguyissocoo)");
                return 0;
            }

            int start = 0;
            string mode = null;
            if (args[0] == "--cli" || args[0] == "--doctor")
            {
                if (args[0] == "--doctor")
                {
                    EnvironmentDoctor.Inspect(ConsoleLog);
                    Console.Out.Flush();
                    return 0;
                }
                start = 1;
                if (args.Length <= start)
                {
                    PrintHelp();
                    return 1;
                }
                mode = args[start].ToLowerInvariant();
                start++;
            }
            else
            {
                mode = args[0].ToLowerInvariant();
                start = 1;
            }

            if (mode == "doctor")
            {
                DoctorReport report = EnvironmentDoctor.Inspect(ConsoleLog);
                Console.Out.Flush();
                return report.RecommendedBackend == "none" ? 1 : 0;
            }
            if (mode != "build")
            {
                Console.Error.WriteLine("Unknown command: " + mode);
                PrintHelp();
                return 1;
            }
            if (start >= args.Length)
            {
                Console.Error.WriteLine("Missing <input> argument.");
                PrintHelp();
                return 1;
            }

            BuildOptions opt = new BuildOptions();
            opt.InputPath = args[start];
            start++;
            for (int i = start; i < args.Length; i++)
            {
                string arg = args[i];
                string lower = arg.ToLowerInvariant();
                if ((lower == "-o" || lower == "--output") && i + 1 < args.Length)
                {
                    opt.OutputDir = args[++i];
                }
                else if (lower == "--backend" && i + 1 < args.Length)
                {
                    string b = args[++i].ToLowerInvariant();
                    if (b == "wsl") opt.Backend = BackendKind.Wsl;
                    else if (b == "docker") opt.Backend = BackendKind.Docker;
                    else if (b == "auto") opt.Backend = BackendKind.Auto;
                    else { Console.Error.WriteLine("Invalid backend: " + b); return 1; }
                }
                else if (lower == "--distro" && i + 1 < args.Length)
                {
                    opt.Distro = args[++i];
                }
                else if (lower == "--aur" && i + 1 < args.Length)
                {
                    string a = args[++i].ToLowerInvariant();
                    if (a == "skip") opt.Aur = AurPolicy.Skip;
                    else if (a == "build") opt.Aur = AurPolicy.Build;
                    else if (a == "error") opt.Aur = AurPolicy.Error;
                    else { Console.Error.WriteLine("Invalid --aur policy: " + a); return 1; }
                }
                else if (lower == "--multilib" && i + 1 < args.Length)
                {
                    string m = args[++i].ToLowerInvariant();
                    if (m == "auto") opt.EnableMultilibAuto = true;
                    else if (m == "on") { opt.EnableMultilibAuto = false; opt.AlwaysMultilib = true; }
                    else if (m == "off") opt.EnableMultilibAuto = false;
                    else { Console.Error.WriteLine("Invalid --multilib value: " + m); return 1; }
                }
                else if (lower == "--no-clean")
                {
                    opt.CleanWorkDir = false;
                }
                else if (lower == "--yes" || lower == "-y")
                {
                    opt.AssumeYes = true;
                }
                else if (lower == "--help" || lower == "-h")
                {
                    PrintHelp();
                    return 0;
                }
                else
                {
                    Console.Error.WriteLine("Unknown option: " + arg);
                    return 1;
                }
            }

            Console.WriteLine("WinArch 1.0 - building from " + opt.InputPath);
            CancellationTokenSource cts = new CancellationTokenSource();
            ConsoleCancelEventHandler handler = delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                Console.WriteLine("Cancelling build...");
                cts.Cancel();
            };
            Console.CancelKeyPress += handler;

            BuildOutcome outcome = BuildEngine.Run(opt, ConsoleLog,
                new Progress<string>(delegate(string s) { Console.WriteLine("[" + s + "]"); }),
                cts.Token, null);

            Console.CancelKeyPress -= handler;
            if (outcome.Success)
            {
                Console.WriteLine();
                Console.WriteLine("=== Build succeeded ===");
                Console.WriteLine("ISO:     " + outcome.IsoPath);
                Console.WriteLine("Size:    " + BuildEngine.FormatSize(outcome.IsoSize));
                Console.WriteLine("SHA-256: " + outcome.Sha256);
                Console.Out.Flush();
                return 0;
            }
            Console.Error.WriteLine();
            Console.Error.WriteLine("=== Build did not succeed ===");
            Console.Error.WriteLine(outcome.Message);
            Console.Out.Flush();
            Console.Error.Flush();
            return outcome.Cancelled ? 130 : 1;
        }

        private static void ConsoleLog(string line, LogKind kind)
        {
            if (kind == LogKind.StdErr || kind == LogKind.Error)
            {
                Console.Error.WriteLine(line);
            }
            else
            {
                Console.WriteLine(line);
            }
        }
    }
}
