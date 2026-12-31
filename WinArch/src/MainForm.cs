using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace WinArch
{
    public class MainForm : Form
    {
        private static readonly Color Bg = Color.FromArgb(15, 20, 27);
        private static readonly Color PanelBg = Color.FromArgb(23, 30, 40);
        private static readonly Color Border = Color.FromArgb(42, 54, 70);
        private static readonly Color TextFg = Color.FromArgb(230, 237, 243);
        private static readonly Color Muted = Color.FromArgb(139, 152, 169);
        private static readonly Color Accent = Color.FromArgb(13, 185, 160);
        private static readonly Color Warn = Color.FromArgb(240, 185, 70);
        private static readonly Color Danger = Color.FromArgb(228, 87, 87);
        private static readonly Color LogBg = Color.FromArgb(10, 13, 18);

        private TextBox _inputBox;
        private TextBox _outputBox;
        private ComboBox _presetCombo;
        private ComboBox _aurCombo;
        private CheckBox _multilibCheck;
        private CheckBox _cleanCheck;
        private Label _statusBadge;
        private Label _stageLabel;
        private ProgressBar _progress;
        private RichTextBox _log;
        private Button _buildButton;
        private Button _cancelButton;
        private Button _setupButton;

        private readonly Queue<LogEventArgs> _pendingLogs = new Queue<LogEventArgs>();
        private readonly Timer _logTimer;
        private int _logLineCount;
        private CancellationTokenSource _cts;
        private IBuildBackend _activeBackend;
        private Thread _worker;
        private bool _busy;
        private bool _closing;
        private DoctorReport _doctor;

        public MainForm()
        {
            Text = "WinArch — ArchISO Builder for Windows";
            MinimumSize = new Size(960, 680);
            Size = new Size(1100, 780);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Bg;
            ForeColor = TextFg;
            Font = new Font("Segoe UI", 9F);
            AllowDrop = true;
            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;

            BuildLayout();

            _logTimer = new Timer();
            _logTimer.Interval = 80;
            _logTimer.Tick += FlushLogs;
            _logTimer.Start();

            Shown += delegate(object s, EventArgs e) { RefreshDoctor(); };
            FormClosing += OnFormClosing;
            AppendLog("Welcome to WinArch 1.0 — native ArchISO builder for Windows.", LogKind.Success);
            AppendLog("Drop an ArchISO profile folder or archive (.zip / .tar.gz / .tar.zst) anywhere on this window.", LogKind.Info);
        }

        // -------------------------------------------------------------------
        // Programmatic designer-free layout
        // -------------------------------------------------------------------

        private void BuildLayout()
        {
            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowCount = 8;
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(root);

            // --- Header ---
            Panel header = new Panel();
            header.Dock = DockStyle.Fill;
            header.BackColor = PanelBg;
            header.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(Border))
                {
                    e.Graphics.DrawLine(p, 0, header.Height - 1, header.Width, header.Height - 1);
                }
                using (SolidBrush b = new SolidBrush(Accent))
                {
                    e.Graphics.FillRectangle(b, 0, 0, 4, header.Height);
                }
            };
            Label title = MakeLabel("WinArch — ArchISO Builder for Windows", TextFg, 16F, true);
            title.Location = new Point(22, 14);
            title.AutoSize = true;
            header.Controls.Add(title);
            Label subtitle = MakeLabel("Build bootable Arch Linux ISOs on Windows using WSL2 or Docker", Muted, 9F, false);
            subtitle.Location = new Point(22, 44);
            subtitle.AutoSize = true;
            header.Controls.Add(subtitle);

            _statusBadge = new Label();
            _statusBadge.Text = "Checking environment...";
            _statusBadge.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            _statusBadge.ForeColor = Color.FromArgb(15, 20, 27);
            _statusBadge.BackColor = Warn;
            _statusBadge.TextAlign = ContentAlignment.MiddleCenter;
            _statusBadge.AutoSize = false;
            _statusBadge.Size = new Size(170, 28);
            _statusBadge.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _statusBadge.Location = new Point(header.Width - 192, 25);
            header.Controls.Add(_statusBadge);
            root.Controls.Add(header, 0, 0);

            // --- Input row ---
            TableLayoutPanel inputRow = MakeRow(3, new int[] { 150, 0, 130, 130 });
            inputRow.Controls.Add(MakeLabel("ArchISO profile", TextFg, 9.5F, true), 0, 0);
            _inputBox = MakeTextBox();
            inputRow.Controls.Add(_inputBox, 1, 0);
            Button browseFolder = MakeButton("Browse Folder...", PanelBg, TextFg);
            browseFolder.Click += delegate(object s, EventArgs e) { BrowseFolder(_inputBox, "Select an ArchISO profile folder"); };
            inputRow.Controls.Add(browseFolder, 2, 0);
            Button browseArchive = MakeButton("Browse Archive...", PanelBg, TextFg);
            browseArchive.Click += delegate(object s, EventArgs e) { BrowseArchive(_inputBox); };
            inputRow.Controls.Add(browseArchive, 3, 0);
            root.Controls.Add(inputRow, 0, 1);

            // --- Output row ---
            TableLayoutPanel outputRow = MakeRow(4, new int[] { 150, 0, 110, 110 });
            outputRow.Controls.Add(MakeLabel("Output folder", TextFg, 9.5F, true), 0, 0);
            _outputBox = MakeTextBox();
            outputRow.Controls.Add(_outputBox, 1, 0);
            Button browseOut = MakeButton("Browse...", PanelBg, TextFg);
            browseOut.Click += delegate(object s, EventArgs e) { BrowseFolder(_outputBox, "Select ISO output folder"); };
            outputRow.Controls.Add(browseOut, 2, 0);
            Button openOut = MakeButton("Open", PanelBg, TextFg);
            openOut.Click += delegate(object s, EventArgs e) { OpenOutputFolder(); };
            outputRow.Controls.Add(openOut, 3, 0);
            root.Controls.Add(outputRow, 0, 2);

            // --- Preset row ---
            TableLayoutPanel presetRow = MakeRow(4, new int[] { 150, 210, 150, 0 });
            presetRow.Controls.Add(MakeLabel("New from preset", TextFg, 9.5F, true), 0, 0);
            _presetCombo = MakeCombo(new string[]
            {
                "Minimal Live", "XFCE", "KDE", "GNOME"
            });
            _presetCombo.SelectedIndex = 0;
            presetRow.Controls.Add(_presetCombo, 1, 0);
            Button generate = MakeButton("Generate Profile...", PanelBg, TextFg);
            generate.Click += delegate(object s, EventArgs e) { GeneratePreset(); };
            presetRow.Controls.Add(generate, 2, 0);
            presetRow.Controls.Add(new Panel() { Dock = DockStyle.Fill, BackColor = Bg }, 3, 0);
            root.Controls.Add(presetRow, 0, 3);

            // --- Options row ---
            TableLayoutPanel optionsRow = MakeRow(4, new int[] { 150, 260, 220, 155, 0 });
            optionsRow.Controls.Add(new Panel() { Dock = DockStyle.Fill, BackColor = Bg }, 0, 0);
            _aurCombo = MakeCombo(new string[]
            {
                "Skip missing/AUR packages (recommended)",
                "Build AUR packages with yay (WSL)",
                "Abort on missing packages"
            });
            _aurCombo.SelectedIndex = 0;
            optionsRow.Controls.Add(_aurCombo, 1, 0);
            _multilibCheck = MakeCheck("Auto-enable [multilib] for lib32-", true);
            optionsRow.Controls.Add(_multilibCheck, 2, 0);
            _cleanCheck = MakeCheck("Clean work dir", true);
            optionsRow.Controls.Add(_cleanCheck, 3, 0);
            optionsRow.Controls.Add(new Panel() { Dock = DockStyle.Fill, BackColor = Bg }, 4, 0);
            root.Controls.Add(optionsRow, 0, 4);

            // --- Buttons row ---
            TableLayoutPanel buttonsRow = MakeRow(4, new int[] { 150, 180, 110, 160, 165, 0 });
            buttonsRow.Controls.Add(new Panel() { Dock = DockStyle.Fill, BackColor = Bg }, 0, 0);
            _buildButton = MakeButton("Build ISO", Accent, Color.FromArgb(8, 24, 22));
            _buildButton.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
            _buildButton.Click += delegate(object s, EventArgs e) { StartBuild(); };
            buttonsRow.Controls.Add(_buildButton, 1, 0);
            _cancelButton = MakeButton("Cancel", PanelBg, TextFg);
            _cancelButton.Enabled = false;
            _cancelButton.Click += delegate(object s, EventArgs e) { CancelBuild(); };
            buttonsRow.Controls.Add(_cancelButton, 2, 0);
            Button doctor = MakeButton("Doctor / Check", PanelBg, TextFg);
            doctor.Click += delegate(object s, EventArgs e) { ShowDoctor(); };
            buttonsRow.Controls.Add(doctor, 3, 0);
            _setupButton = MakeButton("Setup WSL Arch", PanelBg, TextFg);
            _setupButton.Click += delegate(object s, EventArgs e) { StartWslSetup(); };
            buttonsRow.Controls.Add(_setupButton, 4, 0);
            Button openFolder = MakeButton("Open Output", PanelBg, TextFg);
            openFolder.Click += delegate(object s, EventArgs e) { OpenOutputFolder(); };
            buttonsRow.Controls.Add(openFolder, 5, 0);
            root.Controls.Add(buttonsRow, 0, 5);

            // --- Progress row ---
            TableLayoutPanel progressRow = MakeRow(2, new int[] { 150, 0 });
            _stageLabel = MakeLabel("Ready", Muted, 9F, false);
            _stageLabel.AutoEllipsis = true;
            progressRow.Controls.Add(_stageLabel, 0, 0);
            _progress = new ProgressBar();
            _progress.Dock = DockStyle.Fill;
            _progress.Minimum = 0;
            _progress.Maximum = 100;
            _progress.Style = ProgressBarStyle.Continuous;
            progressRow.Controls.Add(_progress, 1, 0);
            root.Controls.Add(progressRow, 0, 6);

            // --- Console / log ---
            Panel logPanel = new Panel();
            logPanel.Dock = DockStyle.Fill;
            logPanel.Padding = new Padding(16, 4, 16, 14);
            logPanel.BackColor = Bg;
            _log = new RichTextBox();
            _log.Dock = DockStyle.Fill;
            _log.ReadOnly = true;
            _log.BorderStyle = BorderStyle.FixedSingle;
            _log.BackColor = LogBg;
            _log.ForeColor = TextFg;
            _log.Font = new Font("Consolas", 9.5F);
            _log.ScrollBars = RichTextBoxScrollBars.Vertical;
            _log.WordWrap = false;
            logPanel.Controls.Add(_log);
            root.Controls.Add(logPanel, 0, 7);
        }

        private TableLayoutPanel MakeRow(int[] columnWidths)
        {
            TableLayoutPanel row = new TableLayoutPanel();
            row.Dock = DockStyle.Fill;
            row.ColumnCount = columnWidths.Length;
            row.RowCount = 1;
            row.Margin = new Padding(0);
            row.Padding = new Padding(16, 2, 16, 2);
            for (int i = 0; i < columnWidths.Length; i++)
            {
                if (columnWidths[i] == 0)
                {
                    row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                }
                else
                {
                    row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, columnWidths[i]));
                }
            }
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            return row;
        }

        private static Label MakeLabel(string text, Color color, float size, bool bold)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = color;
            l.Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
            l.AutoSize = false;
            l.Dock = DockStyle.Fill;
            l.TextAlign = ContentAlignment.MiddleLeft;
            return l;
        }

        private static Button MakeButton(string text, Color bg, Color fg)
        {
            Button b = new Button();
            b.Text = text;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = Border;
            b.BackColor = bg;
            b.ForeColor = fg;
            b.Dock = DockStyle.Fill;
            b.UseVisualStyleBackColor = false;
            b.Cursor = Cursors.Hand;
            return b;
        }

        private static TextBox MakeTextBox()
        {
            TextBox t = new TextBox();
            t.Dock = DockStyle.Fill;
            t.BackColor = PanelBg;
            t.ForeColor = TextFg;
            t.BorderStyle = BorderStyle.FixedSingle;
            t.Font = new Font("Consolas", 9F);
            return t;
        }

        private static ComboBox MakeCombo(string[] items)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.Dock = DockStyle.Fill;
            c.Items.AddRange(items);
            c.BackColor = PanelBg;
            c.ForeColor = TextFg;
            c.FlatStyle = FlatStyle.Flat;
            c.Font = new Font("Segoe UI", 9F);
            return c;
        }

        private static CheckBox MakeCheck(string text, bool checkedState)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.Checked = checkedState;
            c.Dock = DockStyle.Fill;
            c.ForeColor = TextFg;
            c.FlatStyle = FlatStyle.Flat;
            c.TextAlign = ContentAlignment.MiddleLeft;
            c.Font = new Font("Segoe UI", 9F);
            return c;
        }

        // -------------------------------------------------------------------
        // Drag & drop, browsing, presets
        // -------------------------------------------------------------------

        private void OnDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effect = DragDropEffects.Copy;
            }
        }

        private void OnDragDrop(object sender, DragEventArgs e)
        {
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0)
            {
                return;
            }
            string path = files[0];
            _inputBox.Text = path;
            if (string.IsNullOrEmpty(_outputBox.Text))
            {
                string parent = Directory.Exists(path) ? Path.GetDirectoryName(path) : Path.GetDirectoryName(path);
                _outputBox.Text = Path.Combine(parent, "out");
            }
            AppendLog("Selected input: " + path, LogKind.Info);
        }

        private static void BrowseFolder(TextBox target, string caption)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = caption;
                dlg.ShowNewFolderButton = true;
                if (!string.IsNullOrEmpty(target.Text) && Directory.Exists(target.Text))
                {
                    dlg.SelectedPath = target.Text;
                }
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    target.Text = dlg.SelectedPath;
                }
            }
        }

        private static void BrowseArchive(TextBox target)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "Select an ArchISO profile archive";
                dlg.Filter = "Archives|*.zip;*.tar.gz;*.tgz;*.tar.xz;*.txz;*.tar.zst;*.tzst;*.tar|All files|*.*";
                dlg.CheckFileExists = true;
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    target.Text = dlg.FileName;
                    string parent = Path.GetDirectoryName(dlg.FileName);
                    string outDir = Path.Combine(parent, "out");
                    // Filled by caller below if output is empty.
                    target.Tag = outDir;
                }
            }
        }

        private void GeneratePreset()
        {
            string preset = _presetCombo.SelectedItem as string;
            if (string.IsNullOrEmpty(preset))
            {
                return;
            }
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string baseDir = Path.Combine(docs, "WinArch", "presets",
                preset.ToLowerInvariant().Replace(" ", "-"));
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Choose where to generate the '" + preset + "' archiso profile";
                dlg.SelectedPath = docs;
                dlg.ShowNewFolderButton = true;
                if (dlg.ShowDialog() != DialogResult.OK)
                {
                    return;
                }
                baseDir = Path.Combine(dlg.SelectedPath, "winarch-" + preset.ToLowerInvariant().Replace(" ", "-"));
            }
            try
            {
                ProfileInfo info = ProfileAnalyzer.GeneratePreset(baseDir, preset, _multilibCheck.Checked, AppendLog);
                _inputBox.Text = baseDir;
                _outputBox.Text = Path.Combine(Path.GetDirectoryName(baseDir), "out");
                MessageBox.Show("Generated '" + preset + "' profile at:\n" + baseDir +
                                "\n\nISO name: " + info.IsoName + "\nPackages: " + info.Packages.Count,
                    "WinArch — Preset Created", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to generate preset: " + ex.Message, "WinArch",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void OpenOutputFolder()
        {
            string dir = _outputBox.Text;
            if (!Directory.Exists(dir))
            {
                MessageBox.Show("Output folder does not exist yet: " + dir, "WinArch",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ProcessUtil.OpenShellTarget(dir);
        }

        // -------------------------------------------------------------------
        // Doctor and WSL setup
        // -------------------------------------------------------------------

        private void RefreshDoctor()
        {
            Thread t = new Thread(delegate()
            {
                try
                {
                    DoctorReport report = EnvironmentDoctor.Inspect(null);
                    if (_closing) return;
                    BeginInvoke(new MethodInvoker(delegate()
                    {
                        _doctor = report;
                        UpdateBadge(report);
                    }));
                }
                catch (Exception)
                {
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void UpdateBadge(DoctorReport report)
        {
            _statusBadge.Text = report.StatusText;
            if (report.WslArchReady)
            {
                _statusBadge.BackColor = Accent;
            }
            else if (report.DockerReady)
            {
                _statusBadge.BackColor = Color.FromArgb(60, 155, 225);
            }
            else
            {
                _statusBadge.BackColor = Warn;
            }
            _statusBadge.ToolTipText = "WSL2 Arch: " + (report.WslArchReady ? "ready" : "not ready") +
                                       " | Docker Desktop: " + (report.DockerReady ? "ready" : "not ready");
        }

        private void ShowDoctor()
        {
            Thread t = new Thread(delegate()
            {
                DoctorReport report = EnvironmentDoctor.Inspect(AppendLog);
                BeginInvoke(new MethodInvoker(delegate()
                {
                    _doctor = report;
                    UpdateBadge(report);
                    using (DoctorForm form = new DoctorForm(report, SetupDialog))
                    {
                        form.ShowDialog(this);
                    }
                }));
            });
            t.IsBackground = true;
            t.Start();
        }

        private void StartWslSetup()
        {
            if (_busy)
            {
                MessageBox.Show("Wait for the current operation to finish.", "WinArch",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DialogResult confirm = MessageBox.Show(
                "WinArch will download the official Arch Linux bootstrap tarball (~180 MB) from\n" +
                "https://geo.mirror.pkgbuild.com/iso/latest/\nand import it as WSL distro '" + WslSetup.DistroName +
                "' at:\n" + WslSetup.InstallDir + "\n\nThen it installs archiso and build tools in that distro.\n\nContinue?",
                "Setup WSL2 Arch Linux", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (confirm != DialogResult.OK)
            {
                return;
            }

            _busy = true;
            _buildButton.Enabled = false;
            _setupButton.Enabled = false;
            _cancelButton.Enabled = true;
            _cts = new CancellationTokenSource();
            _progress.Style = ProgressBarStyle.Marquee;
            _stageLabel.Text = "Setting up WSL Arch...";

            CancellationToken token = _cts.Token;
            Thread t = new Thread(delegate()
            {
                try
                {
                    WslSetup.Run(AppendLog, token, new Progress<string>(SetStage));
                }
                catch (OperationCanceledException)
                {
                    AppendLog("WSL setup cancelled.", LogKind.Warning);
                }
                catch (Exception ex)
                {
                    AppendLog("WSL setup failed: " + ex.Message, LogKind.Error);
                    BeginInvoke(new MethodInvoker(delegate()
                    {
                        MessageBox.Show("WSL setup failed:\n" + ex.Message, "WinArch — Setup Error",
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }));
                }
                finally
                {
                    BeginInvoke(new MethodInvoker(delegate()
                    {
                        _busy = false;
                        _buildButton.Enabled = true;
                        _setupButton.Enabled = true;
                        _cancelButton.Enabled = false;
                        _progress.Style = ProgressBarStyle.Continuous;
                        _progress.Value = 0;
                        _stageLabel.Text = "Ready";
                        RefreshDoctor();
                    }));
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void SetupDialog()
        {
            BeginInvoke(new MethodInvoker(StartWslSetup));
        }

        // -------------------------------------------------------------------
        // Build pipeline
        // -------------------------------------------------------------------

        private void StartBuild()
        {
            if (_busy)
            {
                return;
            }
            string input = _inputBox.Text.Trim();
            if (input.Length == 0)
            {
                MessageBox.Show("Choose an ArchISO profile folder or archive first.", "WinArch",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!Directory.Exists(input) && !File.Exists(input))
            {
                MessageBox.Show("Input path does not exist:\n" + input, "WinArch",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            BuildOptions opt = new BuildOptions();
            opt.InputPath = input;
            opt.OutputDir = _outputBox.Text.Trim();
            if (opt.OutputDir.Length == 0)
            {
                string parent = Path.GetDirectoryName(Path.GetFullPath(input));
                opt.OutputDir = Path.Combine(parent, "out");
                _outputBox.Text = opt.OutputDir;
            }
            opt.Backend = BackendKind.Auto;
            opt.EnableMultilibAuto = _multilibCheck.Checked;
            opt.CleanWorkDir = _cleanCheck.Checked;
            opt.AssumeYes = false;
            if (_aurCombo.SelectedIndex == 0) opt.Aur = AurPolicy.Skip;
            else if (_aurCombo.SelectedIndex == 1) opt.Aur = AurPolicy.Build;
            else opt.Aur = AurPolicy.Error;
            if (_inputBox.Tag is string && string.IsNullOrEmpty(_outputBox.Text))
            {
                opt.OutputDir = (string)_inputBox.Tag;
            }
            if (_doctor != null && _doctor.WslArchReady)
            {
                opt.Distro = _doctor.RecommendedDistro;
            }

            _busy = true;
            _buildButton.Enabled = false;
            _cancelButton.Enabled = true;
            _setupButton.Enabled = false;
            _progress.Value = 0;
            _progress.Style = ProgressBarStyle.Marquee;
            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            AppendLog("=== Starting build ===", LogKind.Command);

            _worker = new Thread(delegate()
            {
                IBuildBackend backend = null;
                try
                {
                    BuildOutcome outcome = BuildEngine.Run(opt, AppendLog,
                        new Progress<string>(SetStage), token,
                        delegate(List<string> missing) { return ShowMissingPackagesDialog(missing, opt.Aur); });
                    BeginInvoke(new MethodInvoker(delegate() { FinishBuild(outcome); }));
                }
                catch (Exception ex)
                {
                    AppendLog("Unexpected build error: " + ex.Message, LogKind.Error);
                    BeginInvoke(new MethodInvoker(delegate() { FinishBuild(new BuildOutcome()); }));
                }
                finally
                {
                    _activeBackend = null;
                    if (backend != null) { }
                }
            });
            _worker.IsBackground = true;
            _worker.Start();
        }

        private AurPolicy ShowMissingPackagesDialog(List<string> missing, AurPolicy current)
        {
            AurPolicy chosen = current;
            MethodInvoker ask = delegate()
            {
                using (MissingPackagesForm form = new MissingPackagesForm(missing, current))
                {
                    form.ShowDialog(this);
                    chosen = form.ChosenPolicy;
                }
            };
            if (InvokeRequired)
            {
                Invoke(ask);
            }
            else
            {
                ask();
            }
            _aurCombo.SelectedIndex = chosen == AurPolicy.Build ? 1 : (chosen == AurPolicy.Error ? 2 : 0);
            return chosen;
        }

        private void FinishBuild(BuildOutcome outcome)
        {
            _busy = false;
            _buildButton.Enabled = true;
            _cancelButton.Enabled = false;
            _setupButton.Enabled = true;
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = outcome.Success ? 100 : 0;
            if (outcome.Success)
            {
                using (BuildResultForm form = new BuildResultForm(outcome))
                {
                    form.ShowDialog(this);
                }
            }
            RefreshDoctor();
        }

        private void CancelBuild()
        {
            if (_cts == null) return;
            DialogResult confirm = MessageBox.Show(
                "Cancel the current build?\n\nIf WSL is used, its Linux distro will be terminated to stop mkarchiso immediately.",
                "WinArch — Cancel Build", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (confirm != DialogResult.Yes) return;
            AppendLog("Cancellation requested...", LogKind.Warning);
            _cts.Cancel();
            if (_activeBackend != null)
            {
                _activeBackend.Cancel();
            }
        }

        private void SetStage(string text)
        {
            if (_closing) return;
            try
            {
                BeginInvoke(new MethodInvoker(delegate() { _stageLabel.Text = text; }));
            }
            catch (Exception)
            {
                // Window may be closing.
            }
        }

        private void AppendLog(string line, LogKind kind)
        {
            lock (_pendingLogs)
            {
                if (_pendingLogs.Count > 3000)
                {
                    while (_pendingLogs.Count > 2500)
                    {
                        _pendingLogs.Dequeue();
                    }
                }
                _pendingLogs.Enqueue(new LogEventArgs(line, kind));
            }
        }

        private void FlushLogs(object sender, EventArgs e)
        {
            List<LogEventArgs> batch = new List<LogEventArgs>();
            lock (_pendingLogs)
            {
                int n = 0;
                while (_pendingLogs.Count > 0 && n < 500)
                {
                    batch.Add(_pendingLogs.Dequeue());
                    n++;
                }
            }
            if (batch.Count == 0) return;

            _log.SuspendLayout();
            foreach (LogEventArgs entry in batch)
            {
                _log.SelectionStart = _log.TextLength;
                _log.SelectionLength = 0;
                _log.SelectionColor = ColorFor(entry.Kind);
                _log.AppendText(entry.Line + Environment.NewLine);
                _logLineCount++;
            }
            // Cap log lines to keep memory bounded during long builds.
            if (_logLineCount > 10000)
            {
                int removeThroughLine = 2000;
                int pos = _log.GetFirstCharIndexFromLine(removeThroughLine);
                if (pos > 0)
                {
                    _log.Select(0, pos);
                    _log.SelectedText = string.Empty;
                    _logLineCount -= removeThroughLine;
                }
            }
            _log.SelectionStart = _log.TextLength;
            _log.SelectionColor = TextFg;
            _log.ScrollToCaret();
            _log.ResumeLayout();
        }

        private static Color ColorFor(LogKind kind)
        {
            switch (kind)
            {
                case LogKind.Success: return Color.FromArgb(80, 220, 150);
                case LogKind.Warning: return Warn;
                case LogKind.Error: return Color.FromArgb(255, 120, 120);
                case LogKind.StdErr: return Color.FromArgb(215, 195, 165);
                case LogKind.Command: return Color.FromArgb(90, 205, 235);
                case LogKind.StdOut: return Color.FromArgb(215, 226, 236);
                default: return Color.FromArgb(160, 180, 200);
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (_busy)
            {
                DialogResult r = MessageBox.Show("A build or setup is running. Stop it and exit?",
                    "WinArch", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (r != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                if (_cts != null) _cts.Cancel();
                if (_activeBackend != null) _activeBackend.Cancel();
            }
            _closing = true;
            _logTimer.Stop();
        }
    }

    // -----------------------------------------------------------------------
    // Dialogs
    // -----------------------------------------------------------------------

    internal class MissingPackagesForm : Form
    {
        public AurPolicy ChosenPolicy = AurPolicy.Skip;

        public MissingPackagesForm(List<string> missing, AurPolicy current)
        {
            Text = "WinArch — Missing / AUR Packages";
            Size = new Size(560, 380);
            MinimumSize = new Size(480, 320);
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(15, 20, 27);
            ForeColor = Color.FromArgb(230, 237, 243);
            Font = new Font("Segoe UI", 9F);

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1;
            root.RowCount = 3;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 74));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            Controls.Add(root);

            Label intro = new Label();
            intro.Dock = DockStyle.Fill;
            intro.Padding = new Padding(14, 12, 14, 4);
            intro.Text = missing.Count + " package(s) were not found in the official Arch Linux repositories.\n" +
                         "They may be AUR packages or typos. Your original profile will never be modified.";
            intro.ForeColor = Color.FromArgb(240, 185, 70);
            root.Controls.Add(intro, 0, 0);

            ListBox list = new ListBox();
            list.Dock = DockStyle.Fill;
            list.Margin = new Padding(14, 4, 14, 4);
            list.BackColor = Color.FromArgb(10, 13, 18);
            list.ForeColor = Color.FromArgb(230, 237, 243);
            list.BorderStyle = BorderStyle.FixedSingle;
            list.Font = new Font("Consolas", 9F);
            foreach (string p in missing) list.Items.Add(p);
            root.Controls.Add(list, 0, 1);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.Padding = new Padding(14, 8, 14, 8);
            root.Controls.Add(buttons, 0, 2);

            Button abort = new Button() { Text = "Abort", Width = 90, DialogResult = DialogResult.Cancel };
            Button build = new Button() { Text = "Build AUR with yay (WSL)", Width = 185 };
            Button skip = new Button() { Text = "Skip missing (recommended)", Width = 200 };

            StyleButton(skip, Color.FromArgb(13, 185, 160), Color.FromArgb(8, 24, 22));
            StyleButton(build, Color.FromArgb(23, 30, 40), Color.FromArgb(230, 237, 243));
            StyleButton(abort, Color.FromArgb(23, 30, 40), Color.FromArgb(230, 237, 243));

            skip.Click += delegate(object s, EventArgs e) { ChosenPolicy = AurPolicy.Skip; DialogResult = DialogResult.OK; Close(); };
            build.Click += delegate(object s, EventArgs e) { ChosenPolicy = AurPolicy.Build; DialogResult = DialogResult.OK; Close(); };
            abort.Click += delegate(object s, EventArgs e) { ChosenPolicy = AurPolicy.Error; DialogResult = DialogResult.Cancel; Close(); };

            buttons.Controls.Add(abort);
            buttons.Controls.Add(build);
            buttons.Controls.Add(skip);
            AcceptButton = skip;
            CancelButton = abort;
        }

        private static void StyleButton(Button b, Color bg, Color fg)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = Color.FromArgb(42, 54, 70);
            b.BackColor = bg;
            b.ForeColor = fg;
            b.UseVisualStyleBackColor = false;
        }
    }

    internal class DoctorForm : Form
    {
        public DoctorForm(DoctorReport report, Action setupAction)
        {
            Text = "WinArch — Environment Doctor";
            Size = new Size(720, 460);
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(15, 20, 27);
            ForeColor = Color.FromArgb(230, 237, 243);
            Font = new Font("Segoe UI", 9F);

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1;
            root.RowCount = 2;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            Controls.Add(root);

            RichTextBox box = new RichTextBox();
            box.Dock = DockStyle.Fill;
            box.Margin = new Padding(14);
            box.ReadOnly = true;
            box.BackColor = Color.FromArgb(10, 13, 18);
            box.ForeColor = Color.FromArgb(215, 226, 236);
            box.BorderStyle = BorderStyle.FixedSingle;
            box.Font = new Font("Consolas", 9.5F);
            box.WordWrap = false;
            foreach (string line in report.Lines)
            {
                box.SelectionColor = line.IndexOf("READY", StringComparison.OrdinalIgnoreCase) >= 0
                    ? Color.FromArgb(80, 220, 150)
                    : (line.IndexOf("Warning", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       line.IndexOf("not ", StringComparison.OrdinalIgnoreCase) >= 0
                       ? Color.FromArgb(240, 185, 70)
                       : Color.FromArgb(215, 226, 236));
                box.AppendText(line + Environment.NewLine);
            }
            root.Controls.Add(box, 0, 0);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.Padding = new Padding(14, 6, 14, 6);
            root.Controls.Add(buttons, 0, 1);

            Button close = new Button() { Text = "Close", Width = 100, DialogResult = DialogResult.OK };
            Button setup = new Button() { Text = "Setup WSL Arch", Width = 150 };
            setup.Enabled = !report.WslArchReady;
            setup.Click += delegate(object s, EventArgs e)
            {
                DialogResult = DialogResult.OK;
                Close();
                setupAction();
            };
            StyleBtn(close);
            StyleBtn(setup);
            buttons.Controls.Add(close);
            buttons.Controls.Add(setup);
        }

        private static void StyleBtn(Button b)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = Color.FromArgb(42, 54, 70);
            b.BackColor = Color.FromArgb(23, 30, 40);
            b.ForeColor = Color.FromArgb(230, 237, 243);
            b.UseVisualStyleBackColor = false;
        }
    }

    internal class BuildResultForm : Form
    {
        public BuildResultForm(BuildOutcome outcome)
        {
            Text = "WinArch — ISO Built Successfully";
            Size = new Size(660, 330);
            MinimumSize = new Size(600, 300);
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(15, 20, 27);
            ForeColor = Color.FromArgb(230, 237, 243);
            Font = new Font("Segoe UI", 9F);

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 2;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowCount = 5;
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
            root.Padding = new Padding(14);
            Controls.Add(root);

            Label header = new Label();
            header.Text = "ISO ready: " + Path.GetFileName(outcome.IsoPath);
            header.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
            header.ForeColor = Color.FromArgb(80, 220, 150);
            header.Dock = DockStyle.Fill;
            header.TextAlign = ContentAlignment.MiddleLeft;
            root.Controls.Add(header, 0, 0);
            root.SetColumnSpan(header, 2);

            string qemu = BuildEngine.FindQemu();
            AddField(root, 1, "ISO path:", outcome.IsoPath, true);
            AddField(root, 2, "Size:", BuildEngine.FormatSize(outcome.IsoSize), false);
            TextBox shaBox = AddField(root, 3, "SHA-256:", outcome.Sha256, false);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.FlowDirection = FlowDirection.RightToLeft;
            root.Controls.Add(buttons, 0, 4);
            root.SetColumnSpan(buttons, 2);

            Button close = Btn("Close", 90);
            Button qemuBtn = Btn("Test in QEMU", 125);
            qemuBtn.Enabled = qemu != null;
            qemuBtn.ToolTipText = qemu ?? "Install QEMU for Windows and add qemu-system-x86_64.exe to PATH";
            Button copy = Btn("Copy SHA256", 125);
            Button open = Btn("Open Folder", 120);

            open.Click += delegate(object s, EventArgs e) { ProcessUtil.OpenShellTarget(Path.GetDirectoryName(outcome.IsoPath)); };
            copy.Click += delegate(object s, EventArgs e)
            {
                try { Clipboard.SetText(outcome.Sha256); }
                catch (Exception) { }
            };
            qemuBtn.Click += delegate(object s, EventArgs e)
            {
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(qemu,
                        "-m 2048 -enable-kvm -cdrom \"" + outcome.IsoPath + "\" -boot d");
                    psi.UseShellExecute = false;
                    System.Diagnostics.Process.Start(psi);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Could not launch QEMU: " + ex.Message, "WinArch",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            buttons.Controls.Add(close);
            buttons.Controls.Add(qemuBtn);
            buttons.Controls.Add(copy);
            buttons.Controls.Add(open);
            AcceptButton = close;
        }

        private static TextBox AddField(TableLayoutPanel root, int row, string label, string value, bool isPath)
        {
            Label l = new Label();
            l.Text = label;
            l.Dock = DockStyle.Fill;
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.ForeColor = Color.FromArgb(139, 152, 169);
            root.Controls.Add(l, 0, row);

            TextBox t = new TextBox();
            t.Text = value;
            t.ReadOnly = true;
            t.Dock = DockStyle.Fill;
            t.BackColor = Color.FromArgb(10, 13, 18);
            t.ForeColor = Color.FromArgb(230, 237, 243);
            t.BorderStyle = BorderStyle.FixedSingle;
            t.Font = new Font("Consolas", 9F);
            root.Controls.Add(t, 1, row);
            return t;
        }

        private static Button Btn(string text, int width)
        {
            Button b = new Button();
            b.Text = text;
            b.Width = width;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = Color.FromArgb(42, 54, 70);
            b.BackColor = Color.FromArgb(23, 30, 40);
            b.ForeColor = Color.FromArgb(230, 237, 243);
            b.UseVisualStyleBackColor = false;
            return b;
        }
    }
}
