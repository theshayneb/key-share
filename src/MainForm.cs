using Microsoft.Win32;

namespace KeyShare;

internal sealed class MainForm : Form
{
    private readonly Settings _settings = Settings.Load();
    private readonly bool _startMinimized;

    private readonly RadioButton _rbHost = new() { Text = "Share this PC's keyboard and mouse", AutoSize = true };
    private readonly RadioButton _rbJoin = new() { Text = "Control this PC from the other one", AutoSize = true };

    private readonly GroupBox _hostBox = new() { Text = "Share", AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(10) };
    private readonly Label _lblCode = new() { AutoSize = true, Font = new Font("Consolas", 22f, FontStyle.Bold), Margin = new Padding(3, 3, 12, 3) };
    private readonly Button _btnCopy = new() { Text = "Copy", AutoSize = true };
    private readonly Button _btnNewCode = new() { Text = "New code", AutoSize = true };
    private readonly ComboBox _cbSide = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    /// <summary>One row per PC that has joined: where it sits.</summary>
    private readonly FlowLayoutPanel _places = new() { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
    private readonly object _placesGate = new();
    private readonly Button _btnHost = new() { AutoSize = true, MinimumSize = new Size(140, 0) };

    private readonly GroupBox _joinBox = new() { Text = "Join", AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(10) };
    private readonly TextBox _tbCode = new() { Width = 160, CharacterCasing = CharacterCasing.Upper, Font = new Font("Consolas", 14f), PlaceholderText = "XXXX-XXXX" };
    private readonly TextBox _tbAddress = new() { Width = 160, PlaceholderText = "automatic" };
    private readonly Button _btnJoin = new() { AutoSize = true, MinimumSize = new Size(140, 0) };
    private readonly Label _lblUnlock = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(22, 0, 3, 3), Anchor = AnchorStyles.Left };
    private readonly LinkLabel _lnkUpdateUnlock = new() { Text = "Update it", AutoSize = true, Visible = false, Margin = new Padding(0, 0, 3, 3), Anchor = AnchorStyles.Left };
    private readonly System.Windows.Forms.Timer _unlockTimer = new() { Interval = 10_000 };
    private volatile bool _unlockOutOfDate;
    private readonly CheckBox _cbUnlock = new()
    {
        Text = "Let the other PC type on this PC's lock screen (asks for admin once)",
        AutoSize = true, AutoCheck = false, Margin = new Padding(3, 8, 3, 3),
    };

    private readonly Label _lblStatus = new() { AutoSize = true, MaximumSize = new Size(440, 0), Margin = new Padding(3, 10, 3, 6) };
    private readonly CheckBox _cbStartup = new() { Text = "Start with Windows", AutoSize = true };
    private readonly CheckBox _cbClipboard = new() { Text = "Share clipboard (text and images)", AutoSize = true };
    private readonly ComboBox _cbRotateScreen = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    private readonly ComboBox _cbRotation = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    private bool _fillingRotation;
    private readonly CheckBox _cbTaskbar = new() { Text = "Bring back missing taskbar icons when monitors change (KVM switch)", AutoSize = true };
    // KVM switches make monitors disappear and reappear in several steps; act once it's quiet.
    private readonly System.Windows.Forms.Timer _displayTimer = new() { Interval = 5000 };
    private readonly ComboBox _cbTaskbarHow = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly CheckBox _cbAwake = new() { Text = "Keep both PCs awake while I'm using either one", AutoSize = true };
    private readonly System.Windows.Forms.Timer _activityTimer = new() { Interval = (int)Power.PingEvery.TotalMilliseconds };

    private readonly ClipboardSync _clip = new();
    private readonly System.Windows.Forms.Timer _clipTimer = new() { Interval = 200 };
    private long _ignoreClipboardUntil;
    private volatile bool _shareClipboard;
    private readonly Label _lblTip = new()
    {
        AutoSize = true, MaximumSize = new Size(440, 0), ForeColor = SystemColors.GrayText,
    };
    private readonly Label _lblSwitchKey = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 8, 3), Font = new Font("Segoe UI", 9.75f, FontStyle.Bold) };
    private readonly Button _btnSwitchKey = new() { Text = "Change…", AutoSize = true };
    private ToolStripItem? _menuSwitch;
    private const int HotKeyId = 1;
    private bool _hotKeyRegistered;

    private readonly NotifyIcon _tray = new();
    private ToolStripItem? _menuUpdate;
    private Updater.Release? _update;
    private HostService? _host;
    private InputCapture? _capture;
    private ClientService? _client;
    private string _baseStatus = "Not running.";

    public MainForm(bool startMinimized)
    {
        _startMinimized = startMinimized;
        Text = "KeyShare";
        Icon = LoadIcon(SystemInformation.IconSize);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        StartPosition = FormStartPosition.CenterScreen;
        Padding = new Padding(12);
        Font = new Font("Segoe UI", 9.75f);

        BuildLayout();

        _tray.Icon = LoadIcon(SystemInformation.SmallIconSize);
        _tray.Text = "KeyShare";
        _tray.Visible = true;
        _tray.DoubleClick += (_, _) => ShowFromTray();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open KeyShare", null, (_, _) => ShowFromTray());
        _menuSwitch = menu.Items.Add("Switch PC", null, (_, _) => _capture?.Toggle());
        menu.Items.Add("Refresh taskbar icons", null, (_, _) => _ = FixTaskbarAsync("from the tray menu"));
        menu.Items.Add("Restart taskbar", null, (_, _) => _ = TaskbarFixer.RestartExplorerAsync("from the tray menu"));
        menu.Items.Add("Open log", null, (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Log.WriteNewestFirst()) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Error("Opening log", ex); }
        });
        var monitorMenu = new ToolStripMenuItem("Monitor input");
        monitorMenu.DropDownItems.Add("(looking for monitors…)").Enabled = false;
        monitorMenu.DropDownOpening += (_, _) => FillMonitorMenu(monitorMenu);
        menu.Items.Add(monitorMenu);
        var turnBackOn = new ToolStripMenuItem("Turn display back on") { Visible = false };
        turnBackOn.Click += (_, _) => _ = Task.Run(() => { DisplayLayout.TurnBackOn(); WindowMover.RestoreAll(); });
        menu.Items.Add(turnBackOn);
        menu.Opening += (_, _) =>
        {
            turnBackOn.Visible = DisplayLayout.OffName != null;
            turnBackOn.Text = $"Put {DisplayLayout.OffName} back as it was";
        };
        var rotateMenu = new ToolStripMenuItem("Rotate screen");
        rotateMenu.DropDownItems.Add("(…)").Enabled = false;
        rotateMenu.DropDownOpening += (_, _) => FillRotateMenu(rotateMenu);
        menu.Items.Add(rotateMenu);
        menu.Items.Add("Monitors…", null, async (_, _) => await ShowMonitorDialogAsync());
        _menuUpdate = menu.Items.Add("Check for updates", null, async (_, _) => await UpdateFromMenuAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;

        _lblCode.Text = _settings.HostCode;
        _btnSwitchKey.Click += (_, _) => ChooseSwitchKey();
        ShowSwitchKey();
        _cbSide.Items.AddRange(["Left", "Right", "Above", "Below"]);
        _cbSide.SelectedIndex = (int)_settings.OtherSide;
        _tbCode.Text = _settings.JoinCode;
        _tbAddress.Text = _settings.JoinAddress;
        (_settings.IsHost ? _rbHost : _rbJoin).Checked = true;
        try { _cbStartup.Checked = Settings.StartsWithWindows; } catch { }
        _cbClipboard.Checked = _shareClipboard = _settings.ShareClipboard;
        _cbClipboard.CheckedChanged += (_, _) =>
        {
            _shareClipboard = _settings.ShareClipboard = _cbClipboard.Checked;
            _settings.Save();
        };
        _clipTimer.Tick += (_, _) => SendClipboard();

        _cbAwake.Checked = Power.Enabled = _settings.StayAwakeTogether;
        _cbAwake.CheckedChanged += (_, _) =>
        {
            Power.Enabled = _settings.StayAwakeTogether = _cbAwake.Checked;
            _settings.Save();
        };
        _activityTimer.Tick += (_, _) => SendActivity();
        _activityTimer.Start();

        _cbUnlock.Checked = UnlockService.IsInstalled();
        _cbUnlock.Click += async (_, _) => await ToggleUnlockServiceAsync();
        _lnkUpdateUnlock.LinkClicked += async (_, _) => await UpdateUnlockServiceAsync();
        _unlockTimer.Tick += (_, _) => RefreshUnlockStatus();
        _unlockTimer.Start();
        _ = CheckUnlockVersionAsync();

        // In-app updates: a little after start, and once a day after that.
        // Only a click on the update note updates (the title passed to ShowBalloonTip isn't
        // kept in BalloonTipTitle, so remember which note is showing ourselves).
        _tray.BalloonTipClicked += async (_, _) => { if (_update != null && _noteIsUpdate) await InstallUpdateAsync(_update); };
        _tray.BalloonTipClosed += (_, _) => _noteIsUpdate = false;
        var updateTimer = new System.Windows.Forms.Timer { Interval = 15_000 };
        updateTimer.Tick += async (_, _) => { updateTimer.Interval = 24 * 60 * 60 * 1000; await CheckForUpdateAsync(quiet: true); };
        updateTimer.Start();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        WindowMover.InstallShowHook(); // moves windows that open on a monitor showing another PC

        _cbTaskbar.Checked = _settings.FixTaskbarOnDisplayChange;
        _cbTaskbarHow.Items.AddRange(["switching a taskbar setting off and on (quick)", "restarting the taskbar (always works; screen blinks)"]);
        _cbTaskbarHow.SelectedIndex = _settings.FixTaskbarByRestart ? 1 : 0;
        _cbTaskbarHow.SelectedIndexChanged += (_, _) =>
        {
            _settings.FixTaskbarByRestart = _cbTaskbarHow.SelectedIndex == 1;
            _settings.Save();
        };
        _cbTaskbar.CheckedChanged += (_, _) =>
        {
            _settings.FixTaskbarOnDisplayChange = _cbTaskbar.Checked;
            _settings.Save();
        };
        _displayTimer.Tick += (_, _) =>
        {
            _displayTimer.Stop();
            if (_settings.FixTaskbarOnDisplayChange) _ = FixTaskbarAsync("monitors changed");
            _ = RefreshMonitorsAsync();
            FillRotateScreens();
        };
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        _rbHost.CheckedChanged += (_, _) => { if (_rbHost.Checked) SwitchRole(true); };
        _rbJoin.CheckedChanged += (_, _) => { if (_rbJoin.Checked) SwitchRole(false); };
        _btnCopy.Click += (_, _) => { try { Clipboard.SetText(_settings.HostCode); } catch { } };
        _btnNewCode.Click += (_, _) => NewCode();
        _cbSide.SelectedIndexChanged += (_, _) =>
        {
            _settings.OtherSide = (Side)_cbSide.SelectedIndex; // where newly joined PCs go
            _settings.Save();
        };
        RebuildPlaces();

        // Starting KeyShare.exe while it runs brings this window up (the tray may be out of sight).
        new Thread(() =>
        {
            using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\KeyShare-show");
            while (true) { show.WaitOne(); OnUi(ShowFromTray); }
        }) { IsBackground = true, Name = "show window" }.Start();

        DisplayLayout.SavedChanged += saved => OnUi(() => { _settings.DisplayLayoutSaved = saved; _settings.Save(); });
        if (_settings.DisplayLayoutSaved.Length > 0)
        {
            string saved = _settings.DisplayLayoutSaved;
            _ = Task.Run(() => DisplayLayout.RestoreSaved(saved));
        }

        foreach (var o in Enum.GetValues<Orientation>()) _cbRotation.Items.Add(new RotationItem(o));
        _cbRotateScreen.DropDown += (_, _) => FillRotateScreens();
        _cbRotateScreen.SelectedIndexChanged += (_, _) => ShowRotation();
        _cbRotation.SelectedIndexChanged += (_, _) =>
        {
            if (_fillingRotation || _cbRotateScreen.SelectedItem is not MonitorInfo screen || _cbRotation.SelectedItem is not RotationItem r) return;
            Rotate(screen.Device, r.Orientation);
            ShowRotation(); // shows what actually happened, if Windows refused
        };
        FillRotateScreens();
        _btnHost.Click += (_, _) => { if (_host == null) StartHost(); else StopAll(); };
        _btnJoin.Click += (_, _) => { if (_client == null) StartClient(); else StopAll(); };
        _tbCode.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; if (_client == null) StartClient(); } };
        _cbStartup.CheckedChanged += (_, _) =>
        {
            try { Settings.StartsWithWindows = _cbStartup.Checked; }
            catch (Exception ex) { Log.Error("Startup setting", ex); }
        };
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) Hide(); };

        UpdateUi();
        StallMonitor.Watch("window thread", a => { if (IsHandleCreated) BeginInvoke(a); else a(); }, () => IsDisposed);
    }

    private void BuildLayout()
    {
        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };

        root.Controls.Add(_rbHost);
        root.Controls.Add(_rbJoin);

        var hostGrid = Grid();
        hostGrid.Controls.Add(Caption("Share code"), 0, 0);
        var codeRow = Row(_lblCode, _btnCopy, _btnNewCode);
        hostGrid.Controls.Add(codeRow, 1, 0);
        hostGrid.Controls.Add(Caption("Other PCs"), 0, 1);
        var placesBox = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        placesBox.Controls.Add(_places);
        placesBox.Controls.Add(Row(new Label { Text = "PCs that join later go to the", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) },
            _cbSide, new Label { Text = "of this screen", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) }));
        hostGrid.Controls.Add(placesBox, 1, 1);
        hostGrid.Controls.Add(Caption("Switch key"), 0, 2);
        hostGrid.Controls.Add(Row(_lblSwitchKey, _btnSwitchKey), 1, 2);
        hostGrid.Controls.Add(_btnHost, 1, 3);
        _hostBox.Controls.Add(hostGrid);
        root.Controls.Add(_hostBox);

        var joinGrid = Grid();
        joinGrid.Controls.Add(Caption("Share code"), 0, 0);
        joinGrid.Controls.Add(_tbCode, 1, 0);
        joinGrid.Controls.Add(Caption("Host address"), 0, 1);
        joinGrid.Controls.Add(Row(_tbAddress, new Label { Text = "(optional IP)", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 6, 3, 3) }), 1, 1);
        joinGrid.Controls.Add(_btnJoin, 1, 2);
        joinGrid.Controls.Add(_cbUnlock, 0, 3);
        joinGrid.SetColumnSpan(_cbUnlock, 2);
        var unlockRow = Row(_lblUnlock, _lnkUpdateUnlock);
        joinGrid.Controls.Add(unlockRow, 0, 4);
        joinGrid.SetColumnSpan(unlockRow, 2);
        _joinBox.Controls.Add(joinGrid);
        root.Controls.Add(_joinBox);

        root.Controls.Add(_lblStatus);
        root.Controls.Add(_cbClipboard);
        root.Controls.Add(_cbAwake);
        root.Controls.Add(Row(_cbTaskbar));
        root.Controls.Add(Row(new Label { Text = "by", AutoSize = true, Margin = new Padding(22, 7, 3, 3) }, _cbTaskbarHow));
        root.Controls.Add(Row(new Label { Text = "Rotate", AutoSize = true, Margin = new Padding(3, 10, 6, 3) },
            _cbRotateScreen, _cbRotation));
        var monitorsButton = new Button { Text = "Monitors…", AutoSize = true, Margin = new Padding(3, 6, 3, 3) };
        monitorsButton.Click += async (_, _) => await ShowMonitorDialogAsync();
        root.Controls.Add(Row(monitorsButton, new Label
        {
            Text = "Switch a monitor's input when the mouse moves to another PC", AutoSize = true,
            ForeColor = SystemColors.GrayText, Margin = new Padding(3, 12, 3, 3),
        }));
        root.Controls.Add(_cbStartup);
        root.Controls.Add(_lblTip);
        Controls.Add(root);

        foreach (var box in new[] { _hostBox, _joinBox }) box.MinimumSize = new Size(440, 0);
    }

    private static TableLayoutPanel Grid() => new() { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };

    private static Label Caption(string text) =>
        new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 12, 3) };

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        foreach (var c in controls) { c.Anchor = AnchorStyles.Left; p.Controls.Add(c); }
        return p;
    }

    protected override void SetVisibleCore(bool value)
    {
        // Start in the tray when launched with Windows.
        if (_startMinimized && !IsHandleCreated)
        {
            CreateHandle();
            value = false;
            OnShownOnce();
        }
        base.SetVisibleCore(value);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        OnShownOnce();
    }

    private bool _resumed;

    private void OnShownOnce()
    {
        if (_resumed) return;
        _resumed = true;
        if (!_settings.Running) return;
        BeginInvoke(() =>
        {
            if (_settings.IsHost) StartHost();
            else if (Protocol.IsValidCode(Protocol.Normalize(_settings.JoinCode))) StartClient();
        });
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    // ---- Roles ----------------------------------------------------------

    private void SwitchRole(bool host)
    {
        if (_settings.IsHost == host) { UpdateUi(); return; }
        StopAll();
        _settings.IsHost = host;
        _settings.Save();
        UpdateUi();
    }

    private void NewCode()
    {
        bool wasRunning = _host != null;
        if (wasRunning) StopAll();
        _settings.HostCode = Protocol.NewCode();
        _settings.Save();
        _lblCode.Text = _settings.HostCode;
        _btnSwitchKey.Click += (_, _) => ChooseSwitchKey();
        ShowSwitchKey();
        if (wasRunning) StartHost();
    }

    private void StartHost()
    {
        StopAll();
        try
        {
            var host = new HostService(_settings.HostCode, PlaceOf);
            var capture = new InputCapture(host) { SwitchKey = _settings.SwitchKey, MonitorKey = _settings.MonitorKey };
            capture.MonitorKeyPressed += () => OnUi(() => _ = StepMonitorInputAsync());
            host.ActiveChanged += OnActiveChanged;
            capture.ReturnedByKey += () => OnUi(CursorLocator.ShowAtCursor);
            capture.HooksFailed += _ => OnUi(() => SetStatus("Lost the keyboard and mouse hooks. Click Stop sharing, then Start sharing."));
            // Events from a host that has since been stopped are ignored (no more notes after Stop sharing).
            host.Status += s => OnUi(() => { if (_host == host) SetStatus(s); });
            host.Connected += (name, version) => OnUi(() =>
            {
                if (_host != host) return;
                host.SendAll(Protocol.SharedKey(_settings.MonitorKey)); // so the key works on its keyboard too
                EnsurePlace(name);
                RebuildPlaces();
                SetStatus(ConnectedStatus(host));
                bool warned = CheckPeerVersion(name, version);
                if (!warned) AnnounceConnected(name);
            });
            host.Disconnected += (name, wasActive) => OnUi(() =>
            {
                if (_host != host) return;
                _lastSeen[name] = Environment.TickCount64;
                if (wasActive) _capture?.ForceLocal();
                RebuildPlaces();
                SetStatus(host.IsConnected ? ConnectedStatus(host) : "The other PCs disconnected. Waiting for them to come back…");
            });
            host.StallChanged += (name, stalled) => OnUi(() =>
            {
                if (_host != host) return;
                if (stalled)
                {
                    // Keep control there through a hiccup: typing arriving a little late on the
                    // right PC beats it landing on this one. Only after 10 s with no answer does
                    // control come home, and then with a note, never silently.
                    SetStatus($"The connection to {name} is slow (Wi-Fi or VPN?). Waiting for it…");
                    long since = Environment.TickCount64;
                    _ = Task.Delay(7500).ContinueWith(_ => OnUi(() =>
                    {
                        if (_host != host || !host.ActiveStalled || host.ActiveName != name) return;
                        Log.Info($"{name} hasn't answered for 10 s; bringing control back here");
                        _capture?.ReturnToLocal(-1, tellOther: true);
                        SetStatus($"The connection to {name} is stuck. Control is back on this PC; it'll recover by itself.");
                        ShowNote(8000, "KeyShare", $"{name} stopped answering, so the keyboard and mouse are back on this PC.", ToolTipIcon.Warning, connection: true);
                    }), TaskScheduler.Default);
                }
                else SetStatus(ConnectedStatus(host));
            });
            host.MonitorWillSwitch += (from, monitor, input) => OnUi(async () =>
            {
                if (_host != host) return;
                if (input != _settings.MonitorHomeInput) { await MarkAwayAsync(monitor, away: true); return; }
                await MarkAwayAsync(monitor, away: false);
                Log.Info($"{from} is switching {monitor} to this PC; putting the layout and windows back first");
                if (DisplayLayout.OffName != null) await TurnMonitorBackOnAsync(DisplayLayout.OffName);
                _ = WindowMover.RestoreAllAsync();
            });
            host.SharedKeyPressed += name => OnUi(() =>
            {
                if (_host != host) return;
                Log.Info($"Input key pressed on {name}'s keyboard");
                _ = StepMonitorInputAsync();
            });
            host.NoticeReceived += (name, text) => OnUi(() =>
            {
                if (_host != host) return;
                Log.Info($"Note from {name}: {text}");
                long now = Environment.TickCount64;
                if (now - _lastNoticeAt < 30_000) return; // one note at a time, not a flood
                _lastNoticeAt = now;
                ShowNote(8000, $"KeyShare: {name}", text, ToolTipIcon.Warning, connection: true);
            });
            host.ReturnedHome += (side, along) => OnUi(() => { if (_host == host) _capture?.ReturnToLocal(along, tellOther: false, side); });
            host.ClipboardChunk += ReceiveClipboard;
            capture.RemoteChanged += remote => OnUi(() => SetRemote(remote));

            host.Start();
            RegisterSwitchHotKey();
            _host = host;
            _capture = capture;
            UpdateMonitorHotKey();
            _settings.Running = true;
            _settings.Save();
        }
        catch (Exception ex)
        {
            Log.Error("Start sharing", ex);
            StopAll();
            SetStatus(ex is System.Net.Sockets.SocketException
                ? $"Port {Protocol.TcpPort} is in use. Is another copy of KeyShare (or another app) using it?"
                : $"Couldn't start: {ex.Message}");
        }
        UpdateUi();
    }

    private void StartClient()
    {
        string code = Protocol.Normalize(_tbCode.Text);
        _tbCode.Text = code;
        if (!Protocol.IsValidCode(code))
        {
            SetStatus("Enter the 8-character share code shown on the other PC.");
            _tbCode.Focus();
            return;
        }
        StopAll();
        _settings.JoinCode = code;
        _settings.JoinAddress = _tbAddress.Text.Trim();
        _settings.Running = true;
        _settings.Save();

        var client = new ClientService(code, _settings.JoinAddress, _settings.JoinLastHost);
        client.HostRemembered += host => OnUi(() =>
        {
            if (_settings.JoinLastHost == host) return;
            _settings.JoinLastHost = host;
            _settings.Save();
        });
        client.Status += s => OnUi(() => SetStatus(s));
        client.ClipboardChunk += ReceiveClipboard;
        client.Connected += (name, version) => OnUi(() => CheckPeerVersion(name, version));
        client.SharedKeyChanged += key => OnUi(() => RegisterSharedKey(key));
        client.ArrivedByKey += () => OnUi(CursorLocator.ShowAtCursor);
        client.ActiveChanged += active => OnUi(() => _tray.Text = active ? "KeyShare: controlled remotely" : "KeyShare");
        _client = client;
        client.Start();
        UpdateUi();
    }

    private void StopAll()
    {
        if (DisplayLayout.OffName != null) DisplayLayout.TurnBackOn();
        UnregisterSwitchHotKey();
        if (_sharedKeyRegistered) { Native.UnregisterHotKey(Handle, SharedKeyId); _sharedKeyRegistered = false; }
        _capture?.Dispose();
        _capture = null;
        _host?.Dispose();
        _host = null;
        _client?.Dispose();
        _client = null;
        _settings.Running = false;
        _settings.Save();
        UpdateMonitorHotKey();
        SetStatus("Not running.");
        UpdateUi();
    }

    // ---- Sleep, lock and idle --------------------------------------------

    private void SendActivity()
    {
        // Only "this PC is being used" goes out; the other PC decides whether to act on it.
        if (!Power.Enabled || !Power.InUse()) return;
        _host?.SendAll(Protocol.Activity);
        _client?.Send(Protocol.Activity);
    }

    // SystemEvents arrive on their own thread.
    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e) => OnUi(() =>
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
                InputSink.SessionLocked = true; // hand received keys to the lock-screen helper
                // Locked while controlling the other PC: bring the mouse home so nothing stays parked.
                _capture?.ReturnToLocal(-1, tellOther: true);
                Log.Info("Session locked");
                break;
            case SessionSwitchReason.SessionUnlock:
                InputSink.SessionLocked = false;
                Log.Info("Session unlocked");
                ReinstallHooks();
                break;
        }
    });

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        Log.Info("Woke from sleep");
        OnUi(() =>
        {
            _capture?.ForceLocal();
            ReinstallHooks();
            _host?.DropLinks();    // the old connections didn't survive sleep
            _client?.Reconnect();  // so start a fresh one now instead of waiting for a timeout
        });
    }

    private async Task ToggleUnlockServiceAsync()
    {
        bool install = !_cbUnlock.Checked;
        _cbUnlock.Enabled = false;
        try
        {
            await UnlockService.RunElevatedAsync(install ? "--install-service" : "--uninstall-service");
        }
        catch (Exception ex)
        {
            Log.Error("Lock-screen setting", ex);
        }
        finally
        {
            _cbUnlock.Checked = UnlockService.IsInstalled();
            _cbUnlock.Enabled = true;
            await CheckUnlockVersionAsync();
        }
    }

    private async Task UpdateUnlockServiceAsync()
    {
        _lnkUpdateUnlock.Enabled = false;
        try { await UnlockService.RunElevatedAsync("--install-service"); }
        catch (Exception ex) { Log.Error("Updating lock-screen helper", ex); }
        finally
        {
            _lnkUpdateUnlock.Enabled = true;
            await CheckUnlockVersionAsync();
        }
    }

    private async Task CheckUnlockVersionAsync()
    {
        _unlockOutOfDate = await Task.Run(UnlockService.IsOutOfDate);
        RefreshUnlockStatus();
    }

    /// <summary>Shows whether lock-screen typing will work, and connects to the helper ahead of time.</summary>
    private void RefreshUnlockStatus()
    {
        if (!_cbUnlock.Checked)
        {
            _lblUnlock.Text = "";
            _lnkUpdateUnlock.Visible = false;
            return;
        }
        // Checks again on every refresh, so the message clears as soon as the service runs this version.
        _ = Task.Run(() =>
        {
            _unlockOutOfDate = UnlockService.IsOutOfDate();
            return InputSink.TryConnect();
        }).ContinueWith(t => OnUi(() =>
        {
            bool ready = t.IsCompletedSuccessfully && t.Result;
            _lnkUpdateUnlock.Visible = _unlockOutOfDate;
            _lblUnlock.Text = _unlockOutOfDate ? "The lock-screen helper is out of date."
                : ready ? "Ready: you can type on this PC's lock screen."
                : "The lock-screen helper isn't responding. Untick and tick the box to restart it.";
        }), TaskScheduler.Default);
    }

    // ---- Switch key ----------------------------------------------------------

    private void ShowSwitchKey()
    {
        var key = _settings.SwitchKey;
        _lblSwitchKey.Text = key.ToString();
        _lblTip.Text = $"Move the mouse off the screen edge to switch PCs, or press {key}. " +
                       "In full-screen games, use the switch key. Closing or minimizing the window keeps KeyShare running in the tray.";
        if (_menuSwitch != null) _menuSwitch.Text = $"Switch PC  ({key})";
    }

    private void ChooseSwitchKey()
    {
        // The current key would switch PCs while you press it in the dialog; pause it.
        var old = _settings.SwitchKey;
        UnregisterSwitchHotKey();
        if (_capture != null) _capture.SwitchKey = new SwitchKey(0, 0, 0); // matches nothing
        try
        {
            using var dlg = new SwitchKeyDialog();
            if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Result != null)
            {
                _settings.SwitchKey = dlg.Result;
                _settings.Save();
                Log.Info($"Switch key changed from {old} to {dlg.Result}");
            }
        }
        finally
        {
            if (_capture != null) _capture.SwitchKey = _settings.SwitchKey;
            if (_host != null) RegisterSwitchHotKey();
            ShowSwitchKey();
        }
    }

    /// <summary>
    /// Second route for the switch key, through Windows' own hotkey system. The
    /// keyboard hook normally handles the key first and swallows it, so this
    /// only fires if the hook didn't get it.
    /// </summary>
    private void RegisterSwitchHotKey()
    {
        UnregisterSwitchHotKey();
        var key = _settings.SwitchKey;
        if (key.IsMouse) return;
        _hotKeyRegistered = Native.RegisterHotKey(Handle, HotKeyId, key.HotKeyModifiers, (uint)key.Vk);
        if (!_hotKeyRegistered)
            Log.Info($"Backup hotkey {key} unavailable (another app uses it); the keyboard hook still handles it");
    }

    private void UnregisterSwitchHotKey()
    {
        if (_hotKeyRegistered) Native.UnregisterHotKey(Handle, HotKeyId);
        _hotKeyRegistered = false;
    }

    // ---- Monitor input (DDC/CI) ----------------------------------------------------

    private const int MonitorHotKeyId = 2;
    private const int SharedKeyId = 4;
    private bool _sharedKeyRegistered;

    /// <summary>
    /// On a PC that joined another: listen for the sharing PC's input key on this PC's own
    /// keyboard, and pass presses on, so the key works from every keyboard.
    /// </summary>
    private void RegisterSharedKey(SwitchKey key)
    {
        if (_sharedKeyRegistered) Native.UnregisterHotKey(Handle, SharedKeyId);
        _sharedKeyRegistered = false;
        if (!key.IsValid || key.IsMouse) return;
        _sharedKeyRegistered = Native.RegisterHotKey(Handle, SharedKeyId, key.HotKeyModifiers, (uint)key.Vk);
        Log.Info(_sharedKeyRegistered ? $"Listening for the sharing PC's input key ({key})" : $"The sharing PC's input key ({key}) is in use by another app here");
    }
    private bool _monitorHotKeyRegistered;
    private List<MonitorChoice> _monitorCache = [];

    /// <summary>
    /// The input key. While sharing, the keyboard hook catches it (so it works even
    /// while controlling another PC); otherwise Windows' hotkey system does.
    /// </summary>
    private void UpdateMonitorHotKey()
    {
        if (_monitorHotKeyRegistered) Native.UnregisterHotKey(Handle, MonitorHotKeyId);
        _monitorHotKeyRegistered = false;
        UpdateRotateHotKey();
        if (_capture != null) { _capture.MonitorKey = _settings.MonitorKey; return; }
        if (_settings.MonitorKey is not { IsMouse: false } key) return;
        _monitorHotKeyRegistered = Native.RegisterHotKey(Handle, MonitorHotKeyId, key.HotKeyModifiers, (uint)key.Vk);
        if (!_monitorHotKeyRegistered) Log.Info($"Input key {key} unavailable (another app uses it)");
    }

    // ---- Rotating screens -----------------------------------------------------------

    private const int RotateHotKeyId = 3;
    private bool _rotateHotKeyRegistered;

    /// <summary>
    /// The rotate key, through Windows' hotkey system on every PC. While controlling another
    /// PC, the key goes to that PC, so it turns the screen the mouse is actually on.
    /// </summary>
    private void UpdateRotateHotKey()
    {
        if (_rotateHotKeyRegistered) Native.UnregisterHotKey(Handle, RotateHotKeyId);
        _rotateHotKeyRegistered = false;
        if (_settings.RotateKey is not { } key) return;
        _rotateHotKeyRegistered = Native.RegisterHotKey(Handle, RotateHotKeyId, key.HotKeyModifiers, (uint)key.Vk);
        if (!_rotateHotKeyRegistered) Log.Info($"Rotate key {key} unavailable (another app uses it)");
    }

    /// <summary>The rotate key: the screen under the mouse goes from landscape to portrait, or back.</summary>
    private void RotateScreenUnderMouse()
    {
        string? device = DisplayRotation.DeviceUnderMouse();
        if (device == null) return;
        var now = DisplayRotation.Get(device) ?? Orientation.Landscape;
        var to = now is Orientation.Landscape or Orientation.LandscapeFlipped ? Orientation.Portrait : Orientation.Landscape;
        Rotate(device, to);
    }

    private void Rotate(string device, Orientation to)
    {
        string? problem = DisplayRotation.Set(device, to);
        if (problem != null) ShowNote(5000, "KeyShare", $"Couldn't rotate the screen: {problem}", ToolTipIcon.Warning);
    }

    private sealed record RotationItem(Orientation Orientation)
    {
        public override string ToString() => DisplayRotation.Name(Orientation);
    }

    /// <summary>Lists the screens in the Rotate drop-down, keeping the one picked.</summary>
    private void FillRotateScreens()
    {
        string? picked = (_cbRotateScreen.SelectedItem as MonitorInfo)?.Device;
        var screens = Monitors.List();
        _cbRotateScreen.Items.Clear();
        foreach (var screen in screens) _cbRotateScreen.Items.Add(screen);
        var select = screens.FirstOrDefault(m => m.Device == picked) ?? screens.FirstOrDefault(m => m.Primary) ?? screens.FirstOrDefault();
        if (select != null) _cbRotateScreen.SelectedItem = select;
        ShowRotation();
    }

    /// <summary>Shows the picked screen's current rotation, without rotating anything.</summary>
    private void ShowRotation()
    {
        _fillingRotation = true;
        try
        {
            var current = _cbRotateScreen.SelectedItem is MonitorInfo screen ? DisplayRotation.Get(screen.Device) : null;
            _cbRotation.Enabled = current != null;
            _cbRotation.SelectedItem = current is { } o ? _cbRotation.Items.Cast<RotationItem>().First(i => i.Orientation == o) : null;
        }
        finally
        {
            _fillingRotation = false;
        }
    }

    private void FillRotateMenu(ToolStripMenuItem menu)
    {
        menu.DropDownItems.Clear();
        var screens = Monitors.List();
        if (screens.Count == 0) { menu.DropDownItems.Add("(no screens found)").Enabled = false; return; }
        foreach (var screen in screens)
        {
            var sub = new ToolStripMenuItem(screen.ToString());
            var current = DisplayRotation.Get(screen.Device);
            foreach (var o in Enum.GetValues<Orientation>())
            {
                var item = new ToolStripMenuItem(DisplayRotation.Name(o)) { Checked = current == o };
                string device = screen.Device;
                item.Click += (_, _) => Rotate(device, o);
                sub.DropDownItems.Add(item);
            }
            // One screen: show its orientations directly, without a level in between.
            if (screens.Count == 1) { while (sub.DropDownItems.Count > 0) menu.DropDownItems.Add(sub.DropDownItems[0]); }
            else menu.DropDownItems.Add(sub);
        }
    }

    /// <summary>Re-reads the monitors and what they support (slow: about a second per monitor).</summary>
    private async Task RefreshMonitorsAsync()
    {
        try
        {
            _monitorCache = await Monitors.Run(() => Monitors.List().Select(m =>
            {
                string? caps = Monitors.Capabilities(m);
                return new MonitorChoice(m.Name, m.Primary, Monitors.Inputs(caps), caps);
            }).ToList());
        }
        catch (Exception ex)
        {
            Log.Error("Reading monitors", ex);
        }
    }

    private void FillMonitorMenu(ToolStripMenuItem menu)
    {
        menu.DropDownItems.Clear();
        if (_monitorCache.Count == 0)
        {
            menu.DropDownItems.Add("(no monitors found yet; try again in a moment)").Enabled = false;
            _ = RefreshMonitorsAsync();
            return;
        }
        foreach (var monitor in _monitorCache)
        {
            var sub = new ToolStripMenuItem(monitor.ToString());
            foreach (int code in monitor.Inputs)
            {
                int input = code;
                sub.DropDownItems.Add(Monitors.InputName(input), null, (_, _) => _ = SwitchMonitorAsync(monitor.Name, input, "from the tray menu"));
            }
            menu.DropDownItems.Add(sub);
        }
    }

    private async Task ShowMonitorDialogAsync()
    {
        UseWaitCursor = true;
        await RefreshMonitorsAsync();
        UseWaitCursor = false;
        List<string> pcs;
        lock (_placesGate) pcs = _settings.Places.Keys.ToList();
        using var dlg = new MonitorDialog(_monitorCache, _settings.MonitorName, _settings.MonitorHomeInput,
            pcs, _settings.MonitorPcInputs, _settings.MonitorKey, _settings.RotateKey, _settings.AwayMode, _settings.MainWhileAway, _settings.MonitorAutoSwitch);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _settings.MonitorName = dlg.MonitorName;
        _settings.MonitorHomeInput = dlg.HomeInput;
        // Replaced whole, never changed in place: other threads read it without a lock.
        _settings.MonitorPcInputs = new Dictionary<string, int>(dlg.PcInputs.Where(p => p.Value != 0), StringComparer.OrdinalIgnoreCase);
        _settings.MonitorKey = dlg.MonitorKey;
        _host?.SendAll(Protocol.SharedKey(_settings.MonitorKey));
        _settings.RotateKey = dlg.RotateKey;
        _settings.AwayMode = dlg.AwayMode;
        _settings.MonitorAutoSwitch = dlg.AutoSwitch;
        _settings.MainWhileAway = dlg.MainWhileAway;
        _settings.Save();
        UpdateMonitorHotKey();
        Log.Info($"Monitor settings: {_settings.MonitorName}, this PC {Monitors.InputName(_settings.MonitorHomeInput)}, " +
                 string.Join(", ", _settings.MonitorPcInputs.Select(p => $"{p.Key} {Monitors.InputName(p.Value)}")));
    }

    /// <summary>Control moved between PCs (hook or network thread): switch the monitor if a rule says so.</summary>
    private void OnActiveChanged(string? from, string? to)
    {
        if (!_settings.MonitorAutoSwitch) return; // switching only with the input key or the tray menu
        var rules = _settings.MonitorPcInputs;
        int input;
        if (to != null && rules.TryGetValue(to, out int forPc) && forPc != 0) input = forPc;
        else if (to == null && _settings.MonitorHomeInput != 0 &&
                 ((from != null && rules.ContainsKey(from)) || DisplayLayout.OffName != null)) input = _settings.MonitorHomeInput; // home, from any PC, if the monitor was away
        else return;
        _ = SwitchMonitorAsync(_settings.MonitorName, input, $"control moved to {to ?? "this PC"}");
    }

    /// <summary>
    /// The input key: steps the monitor to the next input, among the ones the rules use
    /// (or all it has, if the rules name fewer than two).
    /// </summary>
    private async Task StepMonitorInputAsync()
    {
        Log.Info("Input key: switching the monitor to its next input");
        string name = await PinMonitorNameAsync(_settings.MonitorName);
        var cycle = new[] { _settings.MonitorHomeInput }.Concat(_settings.MonitorPcInputs.Values).Where(c => c != 0).Distinct().ToList();
        if (cycle.Count < 2)
            cycle = _monitorCache.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))?.Inputs ?? Monitors.Inputs(null);
        // The monitor answers in its own numbering (Samsung: 07 for DisplayPort); compare in the standard one.
        int? current = await Monitors.Run(() => Monitors.Find(name) is { } m && Monitors.Get(m, Monitors.InputSource) is int raw
            ? Monitors.FromWire(name, raw & 0xFF) : (int?)null);
        int next;
        if (current is int c && cycle.IndexOf(c) is int i and >= 0) next = cycle[(i + 1) % cycle.Count];
        else if (current == null && _settings.MonitorHomeInput != 0) next = _settings.MonitorHomeInput; // no answer: it's showing another PC, so come home
        else next = cycle[0];
        Log.Info($"Input key: the monitor says {(current is int x ? Monitors.InputName(x) : "nothing (showing another PC?)")}; switching to {Monitors.InputName(next)}");
        await SwitchMonitorAsync(name, next, "input key");
    }

    /// <summary>"" means this PC's main display: work out its name, and remember it so later switches find it.</summary>
    private async Task<string> PinMonitorNameAsync(string name)
    {
        if (name.Length > 0) return name;
        string? primary = await Monitors.Run(() => Monitors.List().FirstOrDefault(m => m.Primary)?.Name);
        if (primary == null) return "";
        OnUi(() =>
        {
            if (_settings.MonitorName.Length > 0) return;
            _settings.MonitorName = primary;
            _settings.Save();
            Log.Info($"Monitor for input switching: {primary}");
        });
        return primary;
    }

    /// <summary>
    /// Switches a monitor's input from this PC. If this PC can't reach the monitor (once it
    /// shows another PC, Windows may drop it), asks the joined PCs to do it over their cable.
    /// </summary>
    private async Task SwitchMonitorAsync(string name, int input, string why)
    {
        name = await PinMonitorNameAsync(name);
        if (name.Length == 0) { Log.Info("No monitor to switch"); return; }
        bool home = input == _settings.MonitorHomeInput;
        int generation = Interlocked.Increment(ref _monitorSwitches);

        if (_host == null && _client is { IsConnected: true } client)
        {
            // On a PC that joined another: tell the sharing PC first, so that if it had turned
            // this monitor off while it was away, it turns it back on before the switch.
            client.Send(Protocol.MonitorWillSwitch(name, input));
            await Task.Delay(3000);
        }

        // Coming back to this PC: turn the display back on in Windows first, and wait until
        // it's really on, so there's a picture for the monitor to switch to.
        if (home)
        {
            if (DisplayLayout.OffName != null) await TurnMonitorBackOnAsync(name);
            _ = WindowMover.RestoreAllAsync(); // and the windows back where they were (if any were moved); takes a few seconds
        }

        await SendMonitorSwitchAsync(name, input, why);
        await MarkAwayAsync(name, away: !home);

        // Going to another PC: turn the display off here, so Windows moves this PC's windows,
        // taskbar buttons and main display to the screens you can still see.
        if (!home && _host != null && _settings.AwayMode != 0)
        {
            await Task.Delay(2000); // let the monitor finish switching first
            // Only if nothing has switched since (coming straight back within those seconds
            // must never leave the display off with the monitor on this PC's input).
            // (Not whether the mouse is here: with the input key it usually is.)
            if (generation != Volatile.Read(ref _monitorSwitches))
            {
                Log.Info($"Not moving things off {name}: it was switched again meanwhile");
                return;
            }
            string newMain = _settings.MainWhileAway;
            string? problem = _settings.AwayMode == 1
                ? await Task.Run(() => MoveAwayFrom(name, newMain))
                : await Task.Run(() => DisplayLayout.TurnOff(name, newMain));
            if (problem != null) Log.Info($"Didn't move things off {name}: {problem}");
        }
    }

    private int _monitorSwitches;

    /// <summary>Tells the mouse whether <paramref name="name"/> is showing another PC (so it goes around it).</summary>
    private static async Task MarkAwayAsync(string name, bool away)
    {
        if (!away) { InputCapture.SetAway(null); return; }
        string? device = await Monitors.Run(() => Monitors.Find(name)?.Device);
        if (device != null) InputCapture.SetAway(device);
    }

    /// <summary>
    /// Moves this PC's windows from <paramref name="name"/> to the chosen display (or the largest
    /// other one), then makes that display the main one, so the taskbar, tray and Start menu
    /// come too. The monitor stays on in Windows. Null on success, otherwise why not.
    /// </summary>
    private static string? MoveAwayFrom(string name, string newMain)
    {
        var all = Monitors.List();
        var from = all.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        if (from == null) return $"{name} isn't on in Windows";
        var others = all.Where(m => m != from).ToList();
        if (others.Count == 0) return "there's no other display";
        Rectangle Bounds(MonitorInfo m) => Screen.AllScreens.FirstOrDefault(s => s.DeviceName == m.Device)?.Bounds ?? Rectangle.Empty;
        var to = others.FirstOrDefault(m => newMain.Length > 0 && string.Equals(m.Name, newMain, StringComparison.OrdinalIgnoreCase))
                 ?? others.OrderByDescending(m => (long)Bounds(m).Width * Bounds(m).Height).First();
        WindowMover.MoveAll(from.Device, to.Device);
        return DisplayLayout.MakeOtherMain(name, to.Name);
    }

    /// <summary>Turns the display back on and waits (up to 10 s) until Windows shows it again.</summary>
    private async Task TurnMonitorBackOnAsync(string name)
    {
        string? problem = await Task.Run(DisplayLayout.TurnBackOn);
        if (problem != null) OnUi(() => ShowNote(10_000, "KeyShare", $"Couldn't turn {name} back on: {problem}", ToolTipIcon.Warning));
        for (int i = 0; i < 20; i++)
        {
            if (await Monitors.Run(() => Monitors.Find(name) != null)) break;
            await Task.Delay(500);
        }
        await Task.Delay(1500); // and a moment for the picture to start
    }

    private async Task SendMonitorSwitchAsync(string name, int input, string why)
    {
        try
        {
            bool byHand = why is "from the tray menu" or "input key";
            // Many monitors only listen on the cable of the input they're showing, so this PC's
            // command may be ignored while another PC is on screen. Ask the joined PCs to send it
            // over their cables too; whichever the monitor is listening to gets it through, and
            // sending the same input twice does no harm.
            bool asked = false;
            if (_host is { IsConnected: true } joined)
            {
                joined.SendAll(Protocol.MonitorInput(name, input));
                asked = true;
            }
            var outcome = await Monitors.Run(() => Monitors.Find(name) is { } m ? Monitors.SetInputDetailed(m, input) : null);
            if (outcome is { Sent: true })
            {
                string Show(int? v) => v is int c ? $"{Monitors.InputName(c & 0xFF)} ({c:X})" : "no answer";
                Log.Info($"Switched {name} to {Monitors.InputName(input)} ({why}); it reported {Show(outcome.Before)} before and {Show(outcome.After)} after");
                // It took the command and says it's still on the same input: it ignored it.
                if (byHand && outcome.After is int a && outcome.Before is int b && (a & 0xFF) == (b & 0xFF) && (a & 0xFF) != input)
                    ShowNote(10_000, "KeyShare: monitor didn't switch",
                        $"{name} accepted the command but stayed on {Monitors.InputName(a & 0xFF)}. In the monitor's own menu, " +
                        "check that DDC/CI is on, and try turning off Auto Source Switch.", ToolTipIcon.Warning);
                return;
            }
            if (outcome?.Problem is { } problem) Log.Info($"Couldn't switch {name} from here: {problem}");
            if (asked)
            {
                Log.Info($"Can't reach {name} from here; the other PCs were asked to switch it to {Monitors.InputName(input)} ({why})");
            }
            else
            {
                Log.Info($"Couldn't switch {name} to {Monitors.InputName(input)} ({why}): {(outcome == null ? "this PC doesn't see that monitor" : "it didn't respond")}");
                if (byHand)
                    ShowNote(10_000, "KeyShare: monitor didn't switch",
                        outcome == null
                            ? $"This PC doesn't see {name} right now."
                            : $"{name} didn't respond. In the monitor's own menu, check that DDC/CI is turned on.", ToolTipIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Switching monitor input", ex);
        }
    }

    private Task FixTaskbarAsync(string why) => _settings.FixTaskbarByRestart
        ? TaskbarFixer.RestartExplorerAsync(why)
        : TaskbarFixer.RefreshAsync(why);

    // Arrives on SystemEvents' own thread; restarts the settle timer on the window thread.
    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => OnUi(() =>
    {
        _displayTimer.Stop();
        _displayTimer.Start();
    });

    private string? _warnedVersion;

    /// <summary>
    /// Warns (once per version seen) when the other PC runs a different KeyShare.
    /// Mismatched versions are a common cause of extra disconnects: older ones
    /// gave up on the connection much sooner.
    /// </summary>
    /// <returns>true if it showed a warning.</returns>
    private bool CheckPeerVersion(string name, string version)
    {
        string mine = SecureLink.MyVersion;
        if (version == mine) return false;
        string theirs = version.Length > 0 ? version : "an older version";
        Log.Info($"{name} runs KeyShare {theirs}; this PC runs {mine}");
        SetStatus($"Connected to {name}, but it runs KeyShare {theirs} and this PC runs {mine}. Update both to the same version " +
                  "(tray menu, Check for updates) for the steadiest connection.");
        if (_warnedVersion == version) return true;
        _warnedVersion = version;
        ShowNote(10_000, "KeyShare versions differ",
            $"{name} runs KeyShare {theirs}; this PC runs {mine}. Update the older one (tray menu, Check for updates).", ToolTipIcon.Warning, connection: true);
        return true;
    }

    private void ReinstallHooks()
    {
        try { _capture?.Reinstall(); }
        catch (Exception ex)
        {
            Log.Error("Reinstalling hooks", ex);
            SetStatus("Lost the keyboard and mouse hooks. Click Stop sharing, then Start sharing.");
        }
    }

    // ---- Clipboard -------------------------------------------------------

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BeginInvoke((Action)UpdateMonitorHotKey);
        _ = Task.Delay(5000).ContinueWith(_ => RefreshMonitorsAsync(), TaskScheduler.Default); // ready for the tray menu
        Native.AddClipboardFormatListener(Handle);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        Native.RemoveClipboardFormatListener(Handle);
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY && (int)m.WParam == RotateHotKeyId)
        {
            RotateScreenUnderMouse();
            return;
        }
        if (m.Msg == Native.WM_HOTKEY && (int)m.WParam == SharedKeyId)
        {
            Log.Info("The sharing PC's input key was pressed here; passing it on");
            _client?.Send(Protocol.SharedKeyPressed);
            return;
        }
        if (m.Msg == Native.WM_HOTKEY && (int)m.WParam == MonitorHotKeyId)
        {
            _ = StepMonitorInputAsync();
            return;
        }
        if (m.Msg == Native.WM_HOTKEY && (int)m.WParam == HotKeyId)
        {
            // Only reaches us if the keyboard hook missed the key (it swallows it otherwise),
            // for example while a program running as administrator has focus.
            Log.Info("Switch key arrived by the backup route");
            _capture?.Toggle();
            return;
        }
        if (m.Msg == Native.WM_CLIPBOARDUPDATE && Volatile.Read(ref _settingClipboard) == 0 &&
            Environment.TickCount64 >= Interlocked.Read(ref _ignoreClipboardUntil))
        {
            // Apps often update the clipboard several times in a row; send once it settles.
            _clipTimer.Stop();
            _clipTimer.Start();
        }
        base.WndProc(ref m);
    }

    private int _clipboardBusy;        // a read is running
    private bool _clipboardReadAgain;  // another copy happened meanwhile
    private int _settingClipboard;     // we are putting the other PC's copy on the clipboard

    private void SendClipboard()
    {
        _clipTimer.Stop();
        if (!_shareClipboard) return;
        Action<byte[]>? send = null;
        if (_host is { IsConnected: true } h) send = h.SendBulkAll;
        else if (_client is { IsConnected: true } c) send = c.SendBulk;
        if (send == null) return;

        if (Interlocked.Exchange(ref _clipboardBusy, 1) == 1) { _clipboardReadAgain = true; return; }
        _ = StaWorker.Run("Reading clipboard", () =>
        {
            var (text, rtf, image) = ClipboardSync.Read();
            try
            {
                var chunks = _clip.Pack(text, rtf, image);
                if (chunks != null) foreach (var chunk in chunks) send(chunk);
            }
            finally { image?.Dispose(); }
        }, TimeSpan.FromSeconds(10)).ContinueWith(_ =>
        {
            Interlocked.Exchange(ref _clipboardBusy, 0);
            OnUi(() =>
            {
                if (!_clipboardReadAgain) return;
                _clipboardReadAgain = false;
                _clipTimer.Start();
            });
        }, TaskScheduler.Default);
    }

    /// <summary>Called on a network thread for each clipboard chunk from the other PC.</summary>
    private void ReceiveClipboard(byte[] chunk)
    {
        if (!_shareClipboard) return;
        var bundle = _clip.Accept(chunk);
        if (bundle == null) return;
        try
        {
            _clip.NoteReceived(bundle);
            var (text, rtf, image) = ClipboardSync.Unpack(bundle);
            Interlocked.Increment(ref _settingClipboard); // don't send it straight back
            _ = StaWorker.Run("Setting clipboard", () => ClipboardSync.Set(text, rtf, image), TimeSpan.FromSeconds(10))
                .ContinueWith(_ =>
                {
                    Interlocked.Exchange(ref _ignoreClipboardUntil, Environment.TickCount64 + 1000);
                    Interlocked.Decrement(ref _settingClipboard);
                }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            Log.Error("Receiving clipboard", ex);
        }
    }

    // ---- UI -------------------------------------------------------------

    private void UpdateUi()
    {
        bool host = _rbHost.Checked;
        _hostBox.Visible = host;
        _joinBox.Visible = !host;
        _btnHost.Text = _host == null ? "Start sharing" : "Stop sharing";
        _btnJoin.Text = _client == null ? "Connect" : "Disconnect";
        _tbCode.Enabled = _tbAddress.Enabled = _client == null;
    }

    private void SetStatus(string s)
    {
        _baseStatus = s;
        _lblStatus.Text = s;
        var tip = "KeyShare: " + s;
        _tray.Text = tip.Length > 63 ? tip[..62] + "…" : tip;
    }

    private void SetRemote(bool remote)
    {
        _lblStatus.Text = remote ? $"Controlling {_host?.ActiveName ?? "the other PC"}. {_settings.SwitchKey} moves on, and back here after the last PC." : _baseStatus;
        _tray.Text = remote ? "KeyShare: controlling the other PC" : "KeyShare";
    }

    private static string SideWord(Side side) => side switch
    {
        Side.Left => "left", Side.Right => "right", Side.Top => "top", _ => "bottom",
    };

    // ---- Where the joined PCs sit ---------------------------------------------

    /// <summary>A PC's place. Called from network and hook threads, so it only reads.</summary>
    private Place PlaceOf(string name)
    {
        lock (_placesGate)
            return _settings.Places.TryGetValue(name, out var p) && TryParsePlace(p, out var place)
                ? place
                : new Place(_settings.OtherSide, 99); // not placed yet: EnsurePlace runs on connect
    }

    private static bool TryParsePlace(string s, out Place place)
    {
        place = default;
        var parts = s.Split(':');
        if (parts.Length != 2 || !Enum.TryParse<Side>(parts[0], out var side) || !int.TryParse(parts[1], out int order)) return false;
        place = new Place(side, order);
        return true;
    }

    /// <summary>A PC joining for the first time goes after the others on the default side.</summary>
    private void EnsurePlace(string name)
    {
        lock (_placesGate)
        {
            if (_settings.Places.ContainsKey(name)) return;
            int next = 1 + _settings.Places.Values
                .Select(v => TryParsePlace(v, out var p) && p.Side == _settings.OtherSide ? p.Order : 0)
                .DefaultIfEmpty(0).Max();
            _settings.Places[name] = $"{_settings.OtherSide}:{next}";
        }
        _settings.Save();
        Log.Info($"{name} placed: {PlaceOf(name).Side}, number {PlaceOf(name).Order}");
    }

    private void SetPlace(string name, Place place)
    {
        lock (_placesGate) _settings.Places[name] = $"{place.Side}:{place.Order}";
        _settings.Save();
    }

    private static readonly string[] OrderNames = ["next to this screen", "2nd in the row", "3rd in the row", "4th in the row"];

    /// <summary>Rebuilds the list of joined PCs with their side and position.</summary>
    private void RebuildPlaces()
    {
        var connected = new HashSet<string>(_host?.PeerNames ?? [], StringComparer.OrdinalIgnoreCase);
        List<string> names;
        lock (_placesGate) names = _settings.Places.Keys.OrderBy(n => n).ToList();

        _places.SuspendLayout();
        var old = _places.Controls.Cast<Control>().ToArray();
        _places.Controls.Clear();
        foreach (var c in old) c.Dispose();
        if (names.Count == 0)
            _places.Controls.Add(new Label { Text = "None yet. They appear here when they join.", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 7, 3, 3) });
        foreach (var name in names)
        {
            var place = PlaceOf(name);
            var side = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 80 };
            side.Items.AddRange(["Left", "Right", "Above", "Below"]);
            side.SelectedIndex = (int)place.Side;
            var order = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150 };
            order.Items.AddRange(OrderNames);
            order.SelectedIndex = Math.Clamp(place.Order - 1, 0, OrderNames.Length - 1);
            void Changed(object? _, EventArgs __) => SetPlace(name, new Place((Side)side.SelectedIndex, order.SelectedIndex + 1));
            side.SelectedIndexChanged += Changed;
            order.SelectedIndexChanged += Changed;
            var forget = new LinkLabel { Text = "Forget", AutoSize = true, Margin = new Padding(3, 7, 3, 3), Visible = !connected.Contains(name) };
            forget.LinkClicked += (_, _) =>
            {
                lock (_placesGate) _settings.Places.Remove(name);
                _settings.Save();
                RebuildPlaces();
            };
            var label = new Label
            {
                Text = connected.Contains(name) ? name : name + " (not connected)",
                AutoSize = true, MinimumSize = new Size(120, 0), Margin = new Padding(3, 7, 3, 3),
                ForeColor = connected.Contains(name) ? SystemColors.ControlText : SystemColors.GrayText,
            };
            _places.Controls.Add(Row(label, side, new Label { Text = "of this screen,", AutoSize = true, Margin = new Padding(3, 7, 3, 3) }, order, forget));
        }
        _places.ResumeLayout();
    }

    private string ConnectedStatus(HostService host)
    {
        var names = host.PeerNames;
        if (names.Count == 0) return "Waiting for the other PCs to join…";
        var sides = names.Select(n => PlaceOf(n).Side).Distinct().Select(SideWord);
        return $"Connected to {string.Join(" and ", names)}. Move the mouse off the {string.Join(" or ", sides)} edge to control {(names.Count == 1 ? "it" : "them")}.";
    }

    // ---- Notes in the corner -----------------------------------------------------

    private long _lastNoticeAt = long.MinValue / 2;
    private readonly Dictionary<string, long> _lastSeen = new(StringComparer.OrdinalIgnoreCase);
    private long _lastBalloonAt = long.MinValue / 2;

    /// <summary>
    /// "X connected", but only when it's news: not after a quick reconnect, and never
    /// more than one note a minute, so a flaky link can't flood the notification area.
    /// </summary>
    private void AnnounceConnected(string name)
    {
        long now = Environment.TickCount64;
        if (_lastSeen.TryGetValue(name, out long seen) && now - seen < 10 * 60_000) return;
        if (now - _lastBalloonAt < 60_000) return;
        _lastBalloonAt = now;
        ShowNote(3000, "KeyShare", $"{name} connected.", ToolTipIcon.Info, connection: true);
    }

    private void OnUi(Action a)
    {
        if (IsDisposed || Disposing) return;
        try
        {
            // Always deferred, even on the UI thread, so hook callbacks return right away.
            BeginInvoke(a);
        }
        catch (InvalidOperationException)
        {
            // Window is closing.
        }
    }

    private bool _exiting;
    private bool _toldAboutTray;

    /// <summary>Really quits (tray menu Exit, or an update), unlike the window's X.</summary>
    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if ((e.CloseReason != CloseReason.UserClosing || _exiting) && DisplayLayout.OffName != null) DisplayLayout.TurnBackOn();
        // The X only hides the window; KeyShare keeps running in the tray. Exit is in the tray menu.
        if (e.CloseReason == CloseReason.UserClosing && !_exiting)
        {
            e.Cancel = true;
            Hide();
            if (!_toldAboutTray)
            {
                _toldAboutTray = true;
                ShowNote(4000, "KeyShare is still running",
                    "It's in the tray, by the clock. To quit, right-click its icon and choose Exit.", ToolTipIcon.Info);
            }
            return;
        }
        bool wasRunning = _host != null || _client != null;
        _capture?.Dispose();
        _host?.Dispose();
        _client?.Dispose();
        _capture = null; _host = null; _client = null;
        _settings.Running = wasRunning; // resume next time
        _settings.Save();
        _tray.Visible = false;
        _tray.Dispose();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        base.OnFormClosing(e);
    }

    private bool _noteIsUpdate;

    /// <summary>Shows a note by the clock. <paramref name="isUpdate"/>: clicking it installs the update.</summary>
    private void ShowNote(int ms, string title, string text, ToolTipIcon icon, bool isUpdate = false, bool connection = false)
    {
        // Notes about the connection only during the working day (8:30 to 18:00, this PC's clock);
        // outside those hours they only go in the log, so evenings and weekends stay quiet.
        var now = DateTime.Now.TimeOfDay;
        if (connection && (now < new TimeSpan(8, 30, 0) || now >= new TimeSpan(18, 0, 0)))
        {
            Log.Info($"Note not shown (outside 8:30-18:00): {title}: {text}");
            return;
        }
        _noteIsUpdate = isUpdate;
        _tray.ShowBalloonTip(ms, title, text, icon);
    }

    /// <summary>
    /// Looks for a newer release. Checking from the menu asks straight away whether to update;
    /// the background check shows a note by the clock instead (click it to update).
    /// </summary>
    private async Task CheckForUpdateAsync(bool quiet)
    {
        try { _update = await Updater.CheckAsync(); }
        catch (Exception ex)
        {
            Log.Info($"Update check failed: {ex.Message}");
            if (!quiet) MessageBox.Show(this, "Couldn't reach GitHub to check for updates.", "KeyShare");
            return;
        }
        if (_update != null && !quiet)
        {
            if (_menuUpdate != null) _menuUpdate.Text = $"Update to {_update.Version.ToString(3)}";
            if (MessageBox.Show(this, $"KeyShare {_update.Version.ToString(3)} is available (this is {Updater.Current.ToString(3)}). Update now?",
                    "KeyShare update", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                await InstallUpdateAsync(_update);
        }
        else if (_update != null)
        {
            if (_menuUpdate != null) _menuUpdate.Text = $"Update to {_update.Version.ToString(3)}";
            ShowNote(10_000, "KeyShare update", $"Version {_update.Version.ToString(3)} is ready. Click here to update.", ToolTipIcon.Info, isUpdate: true);
        }
        else if (!quiet)
        {
            MessageBox.Show(this, $"KeyShare {Updater.Current.ToString(3)} is the newest version.", "KeyShare");
        }
    }

    private async Task UpdateFromMenuAsync()
    {
        if (_update == null) await CheckForUpdateAsync(quiet: false);
        else await InstallUpdateAsync(_update);
    }

    private async Task InstallUpdateAsync(Updater.Release release)
    {
        if (_menuUpdate != null) { _menuUpdate.Text = "Updating…"; _menuUpdate.Enabled = false; }
        try
        {
            await Updater.InstallAsync(release);
            Log.Info($"Updated to {release.Version.ToString(3)}; restarting");
            ExitApp(); // the new copy is starting
        }
        catch (Exception ex)
        {
            Log.Error("Update", ex);
            if (_menuUpdate != null) { _menuUpdate.Text = $"Update to {release.Version.ToString(3)}"; _menuUpdate.Enabled = true; }
            MessageBox.Show(this, $"The update didn't work: {ex.Message}", "KeyShare");
        }
    }

    /// <summary>The app icon at the closest size to <paramref name="size"/>.</summary>
    private static Icon LoadIcon(Size size)
    {
        using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("KeyShare.ico");
        return stream == null ? SystemIcons.Application : new Icon(stream, size);
    }
}
