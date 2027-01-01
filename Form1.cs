using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace ToolDisc;

/// <summary>
/// Main WinForms window built purely in code without a Designer file.
/// </summary>
public sealed class Form1 : Form
{
    private const string GitHubLatestReleaseApi = "https://api.github.com/repos/odeka1/disctool/releases/latest";

    private readonly TextBox _txtToken;
    private readonly CheckBox _chkShowToken;
    private readonly ComboBox _cboTokenHistory;
    private readonly Button _btnDeleteHistory;
    private readonly Button _btnClearHistory;
    private readonly CheckBox _chkAutoEnroll;
    private readonly CheckBox _chkIncludeGameQuests;
    private readonly CheckBox _chkSaveHistory;
    private readonly CheckBox _chkMinimizeToTray;
    private readonly Button _btnScan;
    private readonly Button _btnStart;
    private readonly Button _btnSkip;
    private readonly Button _btnStop;
    private readonly Button _btnUpdates;
    private readonly Label _lblAccount;
    private readonly Label _lblCurrentQuest;
    private readonly ProgressBar _progressBar;
    private readonly ListView _lvQuests;
    private readonly TextBox _txtLog;
    private readonly ToolTip _toolTip;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _trayMenu;
    private readonly ToolStripMenuItem _trayStopItem;

    private readonly TokenHistoryStore _historyStore = new();
    private readonly AppSettingsStore _settingsStore = new();
    private readonly List<QuestItemInfo> _scannedQuests = [];
    private string? _scannedToken;
    private bool _scannedIncludeGames;

    private CancellationTokenSource? _cts;
    private DiscordQuestClient? _activeClient;
    private string? _activeToken;
    private bool _isRunning;
    private bool _suppressHistorySelection;
    private bool _suppressSettingsSave;

    public Form1()
    {
        AppSettings settings = _settingsStore.Load();

        Text = $"ToolDisc v{GetAppVersionString()} - Discord Quest Auto";
        MinimumSize = new Size(760, 680);
        Size = new Size(840, 740);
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
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Account, quest list & progress row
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

        // --- Row 1: Options & Buttons ---
        var actionPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, 8)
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

        _suppressSettingsSave = true;
        _chkAutoEnroll = new CheckBox
        {
            Text = "Auto-enroll new quests",
            Checked = settings.AutoEnroll,
            AutoSize = true,
            Margin = new Padding(2, 1, 8, 2)
        };
        _chkIncludeGameQuests = new CheckBox
        {
            Text = "Run desktop game quests (dummy .exe)",
            Checked = settings.IncludeGameQuests,
            AutoSize = true,
            Margin = new Padding(2, 1, 8, 2)
        };
        _chkSaveHistory = new CheckBox
        {
            Text = "Save verified tokens locally",
            Checked = settings.SaveTokenHistory,
            AutoSize = true,
            Margin = new Padding(2, 1, 8, 2)
        };
        _chkMinimizeToTray = new CheckBox
        {
            Text = "Minimize to tray",
            Checked = settings.MinimizeToTray,
            AutoSize = true,
            Margin = new Padding(2, 1, 8, 0)
        };
        _suppressSettingsSave = false;

        _chkAutoEnroll.CheckedChanged += SettingsCheckbox_Changed;
        _chkIncludeGameQuests.CheckedChanged += SettingsCheckbox_Changed;
        _chkSaveHistory.CheckedChanged += SettingsCheckbox_Changed;
        _chkMinimizeToTray.CheckedChanged += SettingsCheckbox_Changed;

        optionsFlow.Controls.Add(_chkAutoEnroll);
        optionsFlow.Controls.Add(_chkIncludeGameQuests);
        optionsFlow.Controls.Add(_chkSaveHistory);
        optionsFlow.Controls.Add(_chkMinimizeToTray);

        var rightActionsPanel = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 2,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 4, 0, 0)
        };
        rightActionsPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        rightActionsPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightActionsPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var buttonFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 0, 0, 6)
        };

        _btnScan = new Button
        {
            Text = "Scan",
            Size = new Size(76, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(78, 93, 120),
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 6, 0)
        };
        _btnScan.FlatAppearance.BorderSize = 0;
        _btnScan.Click += BtnScan_Click;

        _btnStart = new Button
        {
            Text = "Start",
            Size = new Size(86, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(88, 101, 242),
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 6, 0)
        };
        _btnStart.FlatAppearance.BorderSize = 0;
        _btnStart.Click += BtnStart_Click;

        _btnSkip = new Button
        {
            Text = "Skip",
            Size = new Size(72, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(170, 174, 184),
            ForeColor = Color.White,
            Enabled = false,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 6, 0)
        };
        _btnSkip.FlatAppearance.BorderSize = 0;
        _btnSkip.Click += BtnSkip_Click;

        _btnStop = new Button
        {
            Text = "Stop",
            Size = new Size(76, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(170, 174, 184),
            ForeColor = Color.White,
            Enabled = false,
            Cursor = Cursors.Hand,
            Margin = new Padding(0)
        };
        _btnStop.FlatAppearance.BorderSize = 0;
        _btnStop.Click += BtnStop_Click;

        buttonFlow.Controls.Add(_btnScan);
        buttonFlow.Controls.Add(_btnStart);
        buttonFlow.Controls.Add(_btnSkip);
        buttonFlow.Controls.Add(_btnStop);

        _btnUpdates = new Button
        {
            Text = "Updates",
            Size = new Size(82, 26),
            FlatStyle = FlatStyle.Standard,
            Anchor = AnchorStyles.Right,
            Cursor = Cursors.Hand,
            Margin = new Padding(0)
        };
        _btnUpdates.Click += BtnUpdates_Click;

        rightActionsPanel.Controls.Add(buttonFlow, 0, 0);
        rightActionsPanel.Controls.Add(_btnUpdates, 0, 1);

        actionPanel.Controls.Add(optionsFlow, 0, 0);
        actionPanel.Controls.Add(rightActionsPanel, 1, 0);

        // --- Row 2: Account, Quest List & Progress ---
        var statusGroup = new GroupBox
        {
            Text = "Quests & Progress",
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(10, 8, 10, 10),
            Margin = new Padding(0, 0, 0, 8)
        };

        var statusPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        statusPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _lblAccount = new Label
        {
            Text = "Account: Not checked",
            AutoSize = true,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(35, 39, 46),
            Margin = new Padding(0, 0, 0, 4)
        };

        _lblCurrentQuest = new Label
        {
            Text = "Quest: Idle",
            AutoSize = true,
            ForeColor = Color.FromArgb(65, 72, 84),
            Margin = new Padding(0, 0, 0, 6)
        };

        _progressBar = new ProgressBar
        {
            Dock = DockStyle.Fill,
            Height = 20,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Style = ProgressBarStyle.Continuous,
            Margin = new Padding(0, 0, 0, 8)
        };

        _lvQuests = new ListView
        {
            Dock = DockStyle.Fill,
            Height = 132,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            GridLines = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            HideSelection = false,
            Margin = new Padding(0)
        };
        _lvQuests.Columns.Add("Quest", 380);
        _lvQuests.Columns.Add("Type", 80);
        _lvQuests.Columns.Add("Progress", 130);
        _lvQuests.Columns.Add("Status", 120);

        statusPanel.Controls.Add(_lblAccount, 0, 0);
        statusPanel.Controls.Add(_lblCurrentQuest, 0, 1);
        statusPanel.Controls.Add(_progressBar, 0, 2);
        statusPanel.Controls.Add(_lvQuests, 0, 3);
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

        // --- System Tray ---
        _trayMenu = new ContextMenuStrip();
        var trayOpenItem = new ToolStripMenuItem("Open");
        trayOpenItem.Click += (_, _) => RestoreFromTray();
        _trayStopItem = new ToolStripMenuItem("Stop") { Enabled = false };
        _trayStopItem.Click += (_, _) => BtnStop_Click(this, EventArgs.Empty);
        var trayExitItem = new ToolStripMenuItem("Exit");
        trayExitItem.Click += (_, _) => Close();
        _trayMenu.Items.Add(trayOpenItem);
        _trayMenu.Items.Add(_trayStopItem);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(trayExitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = Icon ?? SystemIcons.Application,
            Text = "ToolDisc",
            ContextMenuStrip = _trayMenu,
            Visible = false
        };
        _notifyIcon.DoubleClick += (_, _) => RestoreFromTray();

        AcceptButton = _btnStart;
        FormClosing += Form1_FormClosing;
        Resize += Form1_Resize;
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
        _toolTip.SetToolTip(_chkMinimizeToTray, "Hide to system tray when minimized and show desktop notifications.");
        _toolTip.SetToolTip(_btnScan, "Check token and list eligible quests without running them.");
        _toolTip.SetToolTip(_btnStart, "Run checked quests (or scan and run all if not scanned).");
        _toolTip.SetToolTip(_btnSkip, "Skip the currently running quest and move to the next one.");
        _toolTip.SetToolTip(_btnStop, "Stop the current run immediately.");
        _toolTip.SetToolTip(_btnUpdates, "Check GitHub releases for a newer version.");
        _toolTip.SetToolTip(_lvQuests, "Uncheck any quest you want to skip before clicking Start.");

        LoadTokenHistory(autoSelectFirst: true);
    }

    private void SettingsCheckbox_Changed(object? sender, EventArgs e)
    {
        if (_suppressSettingsSave)
            return;

        _settingsStore.Save(new AppSettings(
            AutoEnroll: _chkAutoEnroll.Checked,
            IncludeGameQuests: _chkIncludeGameQuests.Checked,
            SaveTokenHistory: _chkSaveHistory.Checked,
            MinimizeToTray: _chkMinimizeToTray.Checked));
    }

    private void Form1_Resize(object? sender, EventArgs e)
    {
        if (WindowState == FormWindowState.Minimized && _chkMinimizeToTray.Checked)
        {
            _notifyIcon.Visible = true;
            Hide();
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        _notifyIcon.Visible = false;
    }

    private void ShowTrayBalloon(string title, string text, ToolTipIcon icon)
    {
        SafeUiUpdate(() =>
        {
            if (Visible && WindowState != FormWindowState.Minimized)
                return;

            _notifyIcon.Visible = true;
            _notifyIcon.ShowBalloonTip(4000, title, text, icon);
        });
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

    private void PopulateQuestList(IReadOnlyList<QuestItemInfo> quests, string token, bool includeGameQuests)
    {
        SafeUiUpdate(() =>
        {
            _scannedQuests.Clear();
            _scannedQuests.AddRange(quests);
            _scannedToken = token;
            _scannedIncludeGames = includeGameQuests;

            _lvQuests.BeginUpdate();
            try
            {
                _lvQuests.Items.Clear();
                foreach (QuestItemInfo q in quests)
                {
                    int curSec = Math.Clamp((int)Math.Floor(q.InitialProgressSeconds), 0, Math.Max(1, q.TargetSeconds));
                    var item = new ListViewItem(q.Name)
                    {
                        Checked = true,
                        Tag = q
                    };
                    item.SubItems.Add(q.Kind == QuestKind.Video ? "Video" : "Game");
                    item.SubItems.Add($"{curSec}/{q.TargetSeconds}s");
                    item.SubItems.Add("Pending");
                    _lvQuests.Items.Add(item);
                }
            }
            finally
            {
                _lvQuests.EndUpdate();
            }
        });
    }

    private void UpdateQuestRowStatus(string questId, string status, int currentSeconds, int targetSeconds)
    {
        SafeUiUpdate(() =>
        {
            int safeTarget = Math.Max(1, targetSeconds);
            int safeCurrent = Math.Clamp(currentSeconds, 0, safeTarget);

            foreach (ListViewItem item in _lvQuests.Items)
            {
                if (item.Tag is QuestItemInfo q && string.Equals(q.Id, questId, StringComparison.Ordinal))
                {
                    item.SubItems[2].Text = $"{safeCurrent}/{safeTarget}s";
                    item.SubItems[3].Text = status;
                    break;
                }
            }

            if (string.Equals(status, "Running", StringComparison.Ordinal) && _isRunning)
            {
                _btnSkip.Enabled = true;
                _btnSkip.BackColor = Color.FromArgb(224, 154, 42);
            }
        });
    }

    private bool TryGetValidatedToken(out string token)
    {
        token = _txtToken.Text.Trim().Trim('"');
        if (!string.IsNullOrWhiteSpace(token))
            return true;

        AppendLog("Enter a Discord user token first.");
        MessageBox.Show(
            this,
            "Please enter a Discord user token.",
            "Missing Token",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);
        _txtToken.Focus();
        return false;
    }

    private async void BtnScan_Click(object? sender, EventArgs e)
    {
        if (_isRunning || !TryGetValidatedToken(out string token))
            return;

        bool includeGameQuests = _chkIncludeGameQuests.Checked;
        bool saveHistory = _chkSaveHistory.Checked;
        var runCts = new CancellationTokenSource();
        _cts = runCts;
        _activeToken = token;

        SetRunningState(true, allowSkip: false);
        UpdateAccountLabel("Checking...");
        UpdateQuestProgress("Scanning...", 0, 100);
        AppendLog("Scanning eligible quests...");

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
            onQuestProgress: UpdateQuestProgress,
            onQuestsDiscovered: quests => PopulateQuestList(quests, token, includeGameQuests),
            onQuestStatusChanged: UpdateQuestRowStatus);

        try
        {
            ScanResult? result = await client.ScanQuestsAsync(token, includeGameQuests, runCts.Token);
            if (result is null && client.LastFatalError is not null)
            {
                ShowTrayBalloon("ToolDisc - Auth Error", client.LastFatalError, ToolTipIcon.Error);
            }
            else if (result is not null)
            {
                UpdateQuestProgress($"Scanned {result.Quests.Count} quest(s)", 0, 100);
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog("Scan canceled.");
            UpdateQuestProgress("Canceled", 0, 100);
        }
        catch (Exception ex)
        {
            AppendLog($"Scan error: {ex.Message}");
        }
        finally
        {
            _activeToken = null;
            if (ReferenceEquals(_cts, runCts))
            {
                _cts = null;
            }
            runCts.Dispose();
            SetRunningState(false, allowSkip: false);
        }
    }

    private async void BtnStart_Click(object? sender, EventArgs e)
    {
        if (_isRunning || !TryGetValidatedToken(out string token))
            return;

        bool autoEnroll = _chkAutoEnroll.Checked;
        bool includeGameQuests = _chkIncludeGameQuests.Checked;
        bool saveHistory = _chkSaveHistory.Checked;

        List<QuestItemInfo>? preselected = null;
        if (_lvQuests.Items.Count > 0 &&
            string.Equals(_scannedToken, token, StringComparison.Ordinal) &&
            _scannedIncludeGames == includeGameQuests)
        {
            preselected = [];
            foreach (ListViewItem item in _lvQuests.Items)
            {
                if (item.Checked && item.Tag is QuestItemInfo q)
                {
                    preselected.Add(q);
                    item.SubItems[3].Text = "Pending";
                }
                else
                {
                    item.SubItems[3].Text = "Unchecked";
                }
            }

            if (preselected.Count == 0)
            {
                MessageBox.Show(
                    this,
                    "Select at least one quest to run.",
                    "No Quests Selected",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }
        }

        var runCts = new CancellationTokenSource();
        _cts = runCts;
        _activeToken = token;

        SetRunningState(true, allowSkip: true);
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
            onQuestProgress: UpdateQuestProgress,
            onQuestsDiscovered: quests => PopulateQuestList(quests, token, includeGameQuests),
            onQuestStatusChanged: UpdateQuestRowStatus);
        _activeClient = client;

        try
        {
            await client.RunAsync(token, autoEnroll, includeGameQuests, runCts.Token, preselected);

            if (client.LastFatalError is not null)
            {
                ShowTrayBalloon("ToolDisc - Auth Error", client.LastFatalError, ToolTipIcon.Error);
            }
            else if (client.LastTotalCount > 0)
            {
                ShowTrayBalloon(
                    "ToolDisc - Done",
                    $"Completed {client.LastCompletedCount}/{client.LastTotalCount} quest(s).",
                    ToolTipIcon.Info);
            }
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
            _activeClient = null;
            _activeToken = null;
            if (ReferenceEquals(_cts, runCts))
            {
                _cts = null;
            }
            runCts.Dispose();
            SetRunningState(false, allowSkip: false);
        }
    }

    private void BtnSkip_Click(object? sender, EventArgs e)
    {
        if (_activeClient is null)
            return;

        AppendLog("Skipping current quest...");
        _btnSkip.Enabled = false;
        _btnSkip.BackColor = Color.FromArgb(170, 174, 184);
        _activeClient.SkipCurrentQuest();
    }

    private void BtnStop_Click(object? sender, EventArgs e)
    {
        if (_cts is { IsCancellationRequested: false })
        {
            AppendLog("Stopping...");
            _btnStop.Enabled = false;
            _btnSkip.Enabled = false;
            _cts.Cancel();
        }
    }

    private async void BtnUpdates_Click(object? sender, EventArgs e)
    {
        _btnUpdates.Enabled = false;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"ToolDisc/{GetAppVersionString()}");
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using HttpResponseMessage resp = await http.GetAsync(GitHubLatestReleaseApi);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                AppendLog("Updates: No GitHub releases published yet.");
                MessageBox.Show(this, "No GitHub releases published yet.", "Updates", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (!resp.IsSuccessStatusCode)
            {
                AppendLog($"Updates: Check failed (HTTP {(int)resp.StatusCode}).");
                MessageBox.Show(this, $"Update check failed (HTTP {(int)resp.StatusCode}).", "Updates", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string? tagName = root.TryGetProperty("tag_name", out JsonElement tagProp) ? tagProp.GetString() : null;
            string? htmlUrl = root.TryGetProperty("html_url", out JsonElement urlProp) ? urlProp.GetString() : null;

            string currentStr = GetAppVersionString();
            Version currentVer = NormalizeVersion(Version.TryParse(currentStr, out Version? cv) ? cv : new Version(1, 0, 0));

            string cleanTag = (tagName ?? string.Empty).Trim().TrimStart('v', 'V');
            if (!Version.TryParse(cleanTag, out Version? latestVer))
            {
                AppendLog($"Updates: Current v{currentStr} (latest tag: {tagName ?? "unknown"}).");
                MessageBox.Show(this, $"Current version: v{currentStr}.", "Updates", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            latestVer = NormalizeVersion(latestVer);
            if (latestVer > currentVer &&
                !string.IsNullOrWhiteSpace(htmlUrl) &&
                htmlUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            {
                AppendLog($"Update available: v{latestVer} (current v{currentStr}).");
                DialogResult open = MessageBox.Show(
                    this,
                    $"New version v{latestVer} is available (current: v{currentStr}).\nOpen release page?",
                    "Update Available",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Information);

                if (open == DialogResult.Yes)
                {
                    Process.Start(new ProcessStartInfo(htmlUrl) { UseShellExecute = true });
                }
            }
            else
            {
                AppendLog($"Updates: You are on the latest version (v{currentStr}).");
                MessageBox.Show(this, $"You are on the latest version (v{currentStr}).", "Updates", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Updates: Check failed ({ex.Message}).");
            MessageBox.Show(this, $"Could not check for updates:\n{ex.Message}", "Updates", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            SafeUiUpdate(() => _btnUpdates.Enabled = true);
        }
    }

    private void Form1_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_cts is { IsCancellationRequested: false })
        {
            _cts.Cancel();
        }

        _notifyIcon.Visible = false;
        _activeClient = null;
        _activeToken = null;
        _txtToken.Clear();
    }

    private void SetRunningState(bool running, bool allowSkip)
    {
        SafeUiUpdate(() =>
        {
            _isRunning = running;
            _txtToken.Enabled = !running;
            _chkAutoEnroll.Enabled = !running;
            _chkIncludeGameQuests.Enabled = !running;
            _chkSaveHistory.Enabled = !running;
            _lvQuests.Enabled = !running;
            UpdateHistoryButtonStates();
            _btnScan.Enabled = !running;
            _btnStart.Enabled = !running;
            _btnSkip.Enabled = running && allowSkip;
            _btnStop.Enabled = running;
            _trayStopItem.Enabled = running;

            _btnScan.BackColor = running
                ? Color.FromArgb(170, 174, 184)
                : Color.FromArgb(78, 93, 120);
            _btnStart.BackColor = running
                ? Color.FromArgb(170, 174, 184)
                : Color.FromArgb(88, 101, 242);
            _btnSkip.BackColor = running && allowSkip
                ? Color.FromArgb(224, 154, 42)
                : Color.FromArgb(170, 174, 184);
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

    private static string GetAppVersionString()
    {
        Version? ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver is null)
            return "1.1.0";

        return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
    }

    private static Version NormalizeVersion(Version v)
    {
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _trayMenu.Dispose();
            _toolTip.Dispose();
        }

        base.Dispose(disposing);
    }
}
