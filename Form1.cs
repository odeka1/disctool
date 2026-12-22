namespace ToolDisc;

/// <summary>
/// Main WinForms window built purely in code without a Designer file.
/// </summary>
public sealed class Form1 : Form
{
    private readonly TextBox _txtToken;
    private readonly CheckBox _chkShowToken;
    private readonly ComboBox _cboTokenHistory;
    private readonly Button _btnDeleteHistory;
    private readonly Button _btnClearHistory;
    private readonly CheckBox _chkAutoEnroll;
    private readonly CheckBox _chkIncludeGameQuests;
    private readonly CheckBox _chkSaveHistory;
    private readonly Button _btnStart;
    private readonly Button _btnStop;
    private readonly Label _lblAccount;
    private readonly Label _lblCurrentQuest;
    private readonly ProgressBar _progressBar;
    private readonly TextBox _txtLog;
    private readonly ToolTip _toolTip;

    private readonly TokenHistoryStore _historyStore = new();
    private CancellationTokenSource? _cts;
    private string? _activeToken;
    private bool _isRunning;
    private bool _suppressHistorySelection;

    public Form1()
    {
        Text = "ToolDisc - Discord Quest Auto";
        MinimumSize = new Size(740, 590);
        Size = new Size(820, 650);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Color.FromArgb(244, 246, 250);
        Padding = new Padding(14);
        LoadAppIcon();

        var rootLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            BackColor = Color.Transparent
        };
        rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Token row
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Options & actions row
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Account & Quest progress row
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Log header row
        rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // Dark log console

        // --- Row 0: Account & Token History ---
        var tokenGroup = new GroupBox
        {
            Text = "Account",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(10, 8, 10, 10),
            Margin = new Padding(0, 0, 0, 8)
        };

        var tokenPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 3,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        tokenPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tokenPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        tokenPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tokenPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tokenPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        tokenPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var lblToken = new Label
        {
            Text = "Token:",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 5, 8, 4)
        };

        _txtToken = new TextBox
        {
            Dock = DockStyle.Fill,
            UseSystemPasswordChar = true,
            PlaceholderText = "Paste Discord user token...",
            Margin = new Padding(0, 2, 10, 6)
        };

        _chkShowToken = new CheckBox
        {
            Text = "Show",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 0, 6)
        };
        _chkShowToken.CheckedChanged += (_, _) =>
        {
            _txtToken.UseSystemPasswordChar = !_chkShowToken.Checked;
        };

        var lblHistory = new Label
        {
            Text = "History:",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 5, 8, 0)
        };

        _cboTokenHistory = new ComboBox
        {
            Dock = DockStyle.Fill,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Margin = new Padding(0, 2, 10, 2)
        };
        _cboTokenHistory.SelectedIndexChanged += CboTokenHistory_SelectedIndexChanged;

        var historyButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 1, 0, 0)
        };

        _btnDeleteHistory = new Button
        {
            Text = "Delete",
            Size = new Size(60, 26),
            FlatStyle = FlatStyle.Standard,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 4, 0)
        };
        _btnDeleteHistory.Click += BtnDeleteHistory_Click;

        _btnClearHistory = new Button
        {
            Text = "Clear",
            Size = new Size(60, 26),
            FlatStyle = FlatStyle.Standard,
            Cursor = Cursors.Hand,
            Margin = new Padding(0)
        };
        _btnClearHistory.Click += BtnClearHistory_Click;

        historyButtons.Controls.Add(_btnDeleteHistory);
        historyButtons.Controls.Add(_btnClearHistory);

        var lblSecurityNote = new Label
        {
            Text = "Encrypted locally with Windows DPAPI (CurrentUser). Never share your token.",
            AutoSize = true,
            ForeColor = Color.FromArgb(100, 108, 120),
            Font = new Font("Segoe UI", 8.5f),
            Margin = new Padding(0, 4, 0, 0)
        };

        tokenPanel.Controls.Add(lblToken, 0, 0);
        tokenPanel.Controls.Add(_txtToken, 1, 0);
        tokenPanel.Controls.Add(_chkShowToken, 2, 0);
        tokenPanel.Controls.Add(lblHistory, 0, 1);
        tokenPanel.Controls.Add(_cboTokenHistory, 1, 1);
        tokenPanel.Controls.Add(historyButtons, 2, 1);
        tokenPanel.Controls.Add(lblSecurityNote, 1, 2);
        tokenPanel.SetColumnSpan(lblSecurityNote, 2);
        tokenGroup.Controls.Add(tokenPanel);

        // --- Row 1: Auto-Enroll + Buttons ---
        var actionPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 10)
        };
        actionPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        actionPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var optionsFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Margin = new Padding(0)
        };

        _chkAutoEnroll = new CheckBox
        {
            Text = "Auto-enroll new quests",
            Checked = true,
            AutoSize = true,
            Margin = new Padding(2, 2, 8, 2)
        };

        _chkIncludeGameQuests = new CheckBox
        {
            Text = "Run desktop game quests (dummy .exe)",
            Checked = true,
            AutoSize = true,
            Margin = new Padding(2, 2, 8, 2)
        };

        _chkSaveHistory = new CheckBox
        {
            Text = "Save verified tokens locally",
            Checked = true,
            AutoSize = true,
            Margin = new Padding(2, 2, 8, 0)
        };

        optionsFlow.Controls.Add(_chkAutoEnroll);
        optionsFlow.Controls.Add(_chkIncludeGameQuests);
        optionsFlow.Controls.Add(_chkSaveHistory);

        var buttonFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 6, 0, 0)
        };

        _btnStart = new Button
        {
            Text = "Start",
            Size = new Size(100, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(88, 101, 242),
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 8, 0)
        };
        _btnStart.FlatAppearance.BorderSize = 0;
        _btnStart.Click += BtnStart_Click;

        _btnStop = new Button
        {
            Text = "Stop",
            Size = new Size(92, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(170, 174, 184),
            ForeColor = Color.White,
            Enabled = false,
            Cursor = Cursors.Hand,
            Margin = new Padding(0)
        };
        _btnStop.FlatAppearance.BorderSize = 0;
        _btnStop.Click += BtnStop_Click;

        buttonFlow.Controls.Add(_btnStart);
        buttonFlow.Controls.Add(_btnStop);

        actionPanel.Controls.Add(optionsFlow, 0, 0);
        actionPanel.Controls.Add(buttonFlow, 1, 0);

        // --- Row 2: Account & Progress ---
        var statusGroup = new GroupBox
        {
            Text = "Progress",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(10, 8, 10, 10),
            Margin = new Padding(0, 0, 0, 10)
        };

        var statusPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        statusPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblAccount = new Label
        {
            Text = "Account: Not checked",
            AutoSize = true,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(35, 39, 46),
            Margin = new Padding(0, 0, 0, 6)
        };

        _lblCurrentQuest = new Label
        {
            Text = "Quest: Idle",
            AutoSize = true,
            ForeColor = Color.FromArgb(65, 72, 84),
            Margin = new Padding(0, 0, 0, 8)
        };

        _progressBar = new ProgressBar
        {
            Dock = DockStyle.Fill,
            Height = 22,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Style = ProgressBarStyle.Continuous,
            Margin = new Padding(0, 0, 0, 2)
        };

        statusPanel.Controls.Add(_lblAccount, 0, 0);
        statusPanel.Controls.Add(_lblCurrentQuest, 0, 1);
        statusPanel.Controls.Add(_progressBar, 0, 2);
        statusGroup.Controls.Add(statusPanel);

        // --- Row 3: Log Header ---
        var lblLogHeader = new Label
        {
            Text = "Log:",
            AutoSize = true,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(45, 50, 58),
            Margin = new Padding(2, 0, 0, 4)
        };

        // --- Row 4: Dark Log Console ---
        _txtLog = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            MaxLength = 0,
            BackColor = Color.FromArgb(20, 22, 27),
            ForeColor = Color.FromArgb(220, 226, 234),
            Font = new Font("Consolas", 9.5f),
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0)
        };

        rootLayout.Controls.Add(tokenGroup, 0, 0);
        rootLayout.Controls.Add(actionPanel, 0, 1);
        rootLayout.Controls.Add(statusGroup, 0, 2);
        rootLayout.Controls.Add(lblLogHeader, 0, 3);
        rootLayout.Controls.Add(_txtLog, 0, 4);

        Controls.Add(rootLayout);

        AcceptButton = _btnStart;
        FormClosing += Form1_FormClosing;
        Shown += (_, _) => Program.TrimProcessMemory();

        _toolTip = new ToolTip
        {
            InitialDelay = 250,
            ReshowDelay = 100,
            AutoPopDelay = 10000,
            ShowAlways = true
        };
        _toolTip.SetToolTip(_txtToken, "Paste your Discord user token (HTTPS only).");
        _toolTip.SetToolTip(_chkShowToken, "Show or hide token text.");
        _toolTip.SetToolTip(_cboTokenHistory, "Pick a saved account to auto-fill its token.");
        _toolTip.SetToolTip(_btnDeleteHistory, "Remove the selected token from history.");
        _toolTip.SetToolTip(_btnClearHistory, "Delete all saved tokens on this PC.");
        _toolTip.SetToolTip(_chkAutoEnroll, "Accept unenrolled eligible quests before running them.");
        _toolTip.SetToolTip(_chkIncludeGameQuests, "Run a minimal dummy .exe so Discord Desktop detects the game (requires Discord open).");
        _toolTip.SetToolTip(_chkSaveHistory, "Encrypt and save verified tokens locally with Windows DPAPI.");
        _toolTip.SetToolTip(_btnStart, "Verify token and run eligible quests.");
        _toolTip.SetToolTip(_btnStop, "Stop the current run immediately.");

        LoadTokenHistory(autoSelectFirst: true);
    }

    private void LoadTokenHistory(bool autoSelectFirst, string? selectEntryId = null)
    {
        List<TokenHistoryEntry> entries = _historyStore.Load();
        _suppressHistorySelection = true;
        try
        {
            _cboTokenHistory.Items.Clear();
            foreach (TokenHistoryEntry entry in entries)
            {
                _cboTokenHistory.Items.Add(entry);
            }

            if (entries.Count == 0)
            {
                _cboTokenHistory.SelectedIndex = -1;
                UpdateHistoryButtonStates();
                return;
            }

            int targetIndex = -1;
            if (!string.IsNullOrEmpty(selectEntryId))
            {
                targetIndex = entries.FindIndex(e => string.Equals(e.Id, selectEntryId, StringComparison.OrdinalIgnoreCase));
            }
            else if (autoSelectFirst)
            {
                targetIndex = 0;
            }

            _cboTokenHistory.SelectedIndex = targetIndex;
            if (autoSelectFirst && targetIndex >= 0 && string.IsNullOrWhiteSpace(_txtToken.Text))
            {
                string? decrypted = _historyStore.TryUnprotect(entries[targetIndex]);
                if (!string.IsNullOrEmpty(decrypted))
                {
                    _txtToken.Text = decrypted;
                }
            }
        }
        finally
        {
            _suppressHistorySelection = false;
            UpdateHistoryButtonStates();
        }
    }

    private void CboTokenHistory_SelectedIndexChanged(object? sender, EventArgs e)
    {
        UpdateHistoryButtonStates();
        if (_suppressHistorySelection || _isRunning)
            return;

        if (_cboTokenHistory.SelectedItem is not TokenHistoryEntry entry)
            return;

        string? decrypted = _historyStore.TryUnprotect(entry);
        if (string.IsNullOrEmpty(decrypted))
        {
            AppendLog($"Cannot decrypt token for \"{entry.AccountName}\" (different Windows account?).");
            return;
        }

        _txtToken.Text = decrypted;
        AppendLog($"Loaded token: {entry.AccountName} ({entry.MaskedToken}).");
    }

    private void BtnDeleteHistory_Click(object? sender, EventArgs e)
    {
        if (_isRunning || _cboTokenHistory.SelectedItem is not TokenHistoryEntry entry)
            return;

        string currentId = entry.Id;
        _historyStore.Remove(currentId);
        LoadTokenHistory(autoSelectFirst: false);
        AppendLog($"Removed: {entry.AccountName} ({entry.MaskedToken}).");
    }

    private void BtnClearHistory_Click(object? sender, EventArgs e)
    {
        if (_isRunning || _cboTokenHistory.Items.Count == 0)
            return;

        DialogResult confirm = MessageBox.Show(
            this,
            "Delete all saved tokens on this PC?",
            "Clear History",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (confirm != DialogResult.Yes)
            return;

        _historyStore.Clear();
        LoadTokenHistory(autoSelectFirst: false);
        AppendLog("Cleared all saved tokens.");
    }

    private void UpdateHistoryButtonStates()
    {
        bool hasItems = _cboTokenHistory.Items.Count > 0;
        bool hasSelection = _cboTokenHistory.SelectedIndex >= 0;
        _cboTokenHistory.Enabled = !_isRunning && hasItems;
        _btnDeleteHistory.Enabled = !_isRunning && hasSelection;
        _btnClearHistory.Enabled = !_isRunning && hasItems;
    }

    private void SaveVerifiedTokenToHistory(string token, string accountDisplay)
    {
        try
        {
            List<TokenHistoryEntry> updated = _historyStore.SaveOrUpdate(token, accountDisplay);
            string savedId = updated.Count > 0 ? updated[0].Id : string.Empty;
            SafeUiUpdate(() => LoadTokenHistory(autoSelectFirst: false, selectEntryId: savedId));
        }
        catch (Exception ex)
        {
            AppendLog($"Warning: Failed to save token history ({ex.Message}).");
        }
    }

    private async void BtnStart_Click(object? sender, EventArgs e)
    {
        if (_isRunning)
            return;

        string token = _txtToken.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(token))
        {
            AppendLog("Enter a Discord user token first.");
            MessageBox.Show(
                this,
                "Please enter a Discord user token.",
                "Missing Token",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            _txtToken.Focus();
            return;
        }

        bool autoEnroll = _chkAutoEnroll.Checked;
        bool includeGameQuests = _chkIncludeGameQuests.Checked;
        bool saveHistory = _chkSaveHistory.Checked;
        var runCts = new CancellationTokenSource();
        _cts = runCts;
        _activeToken = token;

        SetRunningState(true);
        UpdateAccountLabel("Checking...");
        UpdateQuestProgress("Starting...", 0, 100);
        AppendLog("Started (1.0x normal speed).");

        var client = new DiscordQuestClient(
            onLog: AppendLog,
            onAccountLoaded: accountDisplay =>
            {
                UpdateAccountLabel(accountDisplay);
                if (saveHistory)
                {
                    SaveVerifiedTokenToHistory(token, accountDisplay);
                }
            },
            onQuestProgress: UpdateQuestProgress);

        try
        {
            await client.RunAsync(token, autoEnroll, includeGameQuests, runCts.Token);
        }
        catch (OperationCanceledException)
        {
            AppendLog("Stopped by user.");
            UpdateQuestProgress("Stopped", 0, 100);
        }
        catch (Exception ex)
        {
            AppendLog($"Unexpected error: {ex.Message}");
        }
        finally
        {
            _activeToken = null;
            if (ReferenceEquals(_cts, runCts))
            {
                _cts = null;
            }
            runCts.Dispose();
            SetRunningState(false);
        }
    }

    private void BtnStop_Click(object? sender, EventArgs e)
    {
        if (_cts is { IsCancellationRequested: false })
        {
            AppendLog("Stopping...");
            _btnStop.Enabled = false;
            _cts.Cancel();
        }
    }

    private void Form1_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_cts is { IsCancellationRequested: false })
        {
            _cts.Cancel();
        }

        _activeToken = null;
        _txtToken.Clear();
    }

    private void SetRunningState(bool running)
    {
        SafeUiUpdate(() =>
        {
            _isRunning = running;
            _txtToken.Enabled = !running;
            _chkAutoEnroll.Enabled = !running;
            _chkIncludeGameQuests.Enabled = !running;
            _chkSaveHistory.Enabled = !running;
            UpdateHistoryButtonStates();
            _btnStart.Enabled = !running;
            _btnStop.Enabled = running;

            _btnStart.BackColor = running
                ? Color.FromArgb(170, 174, 184)
                : Color.FromArgb(88, 101, 242);
            _btnStop.BackColor = running
                ? Color.FromArgb(218, 55, 60)
                : Color.FromArgb(170, 174, 184);
        });
    }

    private void UpdateAccountLabel(string accountDisplay)
    {
        SafeUiUpdate(() =>
        {
            _lblAccount.Text = $"Account: {accountDisplay}";
        });
    }

    private void UpdateQuestProgress(string questName, int currentSeconds, int targetSeconds)
    {
        SafeUiUpdate(() =>
        {
            int safeTarget = Math.Max(1, targetSeconds);
            int safeCurrent = Math.Clamp(currentSeconds, 0, safeTarget);
            int percent = (int)Math.Round(safeCurrent * 100.0 / safeTarget);

            if (_progressBar.Maximum != safeTarget)
            {
                _progressBar.Value = 0;
                _progressBar.Minimum = 0;
                _progressBar.Maximum = safeTarget;
            }

            _progressBar.Value = safeCurrent;
            _lblCurrentQuest.Text = $"Quest: {questName} ({safeCurrent}/{safeTarget}s - {percent}%)";
        });
    }

    private void AppendLog(string message)
    {
        string sanitized = message;
        if (!string.IsNullOrEmpty(_activeToken) &&
            sanitized.Contains(_activeToken, StringComparison.Ordinal))
        {
            sanitized = sanitized.Replace(_activeToken, "[REDACTED]", StringComparison.Ordinal);
        }

        string line = $"[{DateTime.Now:HH:mm:ss}] {sanitized}{Environment.NewLine}";
        SafeUiUpdate(() =>
        {
            if (_txtLog.TextLength > 60_000)
            {
                string current = _txtLog.Text;
                int cutIndex = current.IndexOf('\n', current.Length / 2);
                _txtLog.Text = cutIndex >= 0 ? current[(cutIndex + 1)..] : current[^30_000..];
                _txtLog.SelectionStart = _txtLog.TextLength;
                _txtLog.ScrollToCaret();
            }

            _txtLog.AppendText(line);
        });
    }

    private void SafeUiUpdate(Action action)
    {
        if (IsDisposed || Disposing || !IsHandleCreated)
            return;

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(() =>
                {
                    if (!IsDisposed && !Disposing)
                    {
                        action();
                    }
                });
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        action();
    }

    private void LoadAppIcon()
    {
        try
        {
            using Stream? iconStream = typeof(Form1).Assembly.GetManifestResourceStream("ToolDisc.app.ico");
            if (iconStream is not null)
            {
                Icon = new Icon(iconStream);
                return;
            }

            if (!string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
            {
                Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
            }
        }
        catch
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
        }

        base.Dispose(disposing);
    }
}
