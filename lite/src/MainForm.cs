using Microsoft.Win32;

namespace KeyShareLite;

/// <summary>
/// KeyShare Lite's only window: share or join, where the other PCs sit, and the switch key.
/// Nothing else: no clipboard, monitors, windows, taskbar, lock screen, keep-awake or updates.
/// </summary>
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
    private readonly FlowLayoutPanel _places = new() { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
    private readonly object _placesGate = new();
    private readonly Label _lblSwitchKey = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 8, 3), Font = new Font("Segoe UI", 9.75f, FontStyle.Bold) };
    private readonly Button _btnSwitchKey = new() { Text = "Change…", AutoSize = true };
    private readonly Button _btnHost = new() { AutoSize = true, MinimumSize = new Size(140, 0) };

    private readonly GroupBox _joinBox = new() { Text = "Join", AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(10) };
    private readonly TextBox _tbCode = new() { Width = 160, CharacterCasing = CharacterCasing.Upper, Font = new Font("Consolas", 14f), PlaceholderText = "XXXX-XXXX" };
    private readonly TextBox _tbAddress = new() { Width = 160, PlaceholderText = "automatic" };
    private readonly Button _btnJoin = new() { AutoSize = true, MinimumSize = new Size(140, 0) };

    private readonly Label _lblStatus = new() { AutoSize = true, MaximumSize = new Size(440, 0), Margin = new Padding(3, 10, 3, 6) };
    private readonly CheckBox _cbStartup = new() { Text = "Start with Windows", AutoSize = true };
    private readonly Label _lblTip = new() { AutoSize = true, MaximumSize = new Size(440, 0), ForeColor = SystemColors.GrayText };

    private readonly NotifyIcon _tray = new();
    private ToolStripItem? _menuSwitch;
    private const int HotKeyId = 1;
    private bool _hotKeyRegistered;

    private HostService? _host;
    private InputCapture? _capture;
    private ClientService? _client;
    private string _baseStatus = "Not running.";

    public MainForm(bool startMinimized)
    {
        _startMinimized = startMinimized;
        Text = "KeyShare Lite";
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
        _tray.Text = "KeyShare Lite";
        _tray.Visible = true;
        _tray.DoubleClick += (_, _) => ShowFromTray();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open KeyShare Lite", null, (_, _) => ShowFromTray());
        _menuSwitch = menu.Items.Add("Switch PC", null, (_, _) => _capture?.Toggle());
        menu.Items.Add("Open log", null, (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Log.WriteNewestFirst()) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Error("Opening log", ex); }
        });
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

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _rbHost.CheckedChanged += (_, _) => { if (_rbHost.Checked) SwitchRole(true); };
        _rbJoin.CheckedChanged += (_, _) => { if (_rbJoin.Checked) SwitchRole(false); };
        _btnCopy.Click += (_, _) => { try { Clipboard.SetText(_settings.HostCode); } catch { } };
        _btnNewCode.Click += (_, _) => NewCode();
        _cbSide.SelectedIndexChanged += (_, _) =>
        {
            _settings.OtherSide = (Side)_cbSide.SelectedIndex;
            _settings.Save();
        };
        RebuildPlaces();

        // Starting KeyShareLite.exe while it runs brings this window up.
        new Thread(() =>
        {
            using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\KeyShareLite-show");
            while (true) { show.WaitOne(); OnUi(ShowFromTray); }
        }) { IsBackground = true, Name = "show window" }.Start();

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
    }

    private void BuildLayout()
    {
        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        root.Controls.Add(_rbHost);
        root.Controls.Add(_rbJoin);

        var hostGrid = Grid();
        hostGrid.Controls.Add(Caption("Share code"), 0, 0);
        hostGrid.Controls.Add(Row(_lblCode, _btnCopy, _btnNewCode), 1, 0);
        hostGrid.Controls.Add(Caption("Other PCs"), 0, 1);
        var placesBox = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        placesBox.Controls.Add(_places);
        placesBox.Controls.Add(Row(new Label { Text = "PCs that join later go to the", AutoSize = true, Margin = new Padding(3, 7, 3, 3) },
            _cbSide, new Label { Text = "of this screen", AutoSize = true, Margin = new Padding(3, 7, 3, 3) }));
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
        _joinBox.Controls.Add(joinGrid);
        root.Controls.Add(_joinBox);

        root.Controls.Add(_lblStatus);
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
        if (wasRunning) StartHost();
    }

    private void StartHost()
    {
        StopAll();
        try
        {
            var host = new HostService(_settings.HostCode, PlaceOf);
            var capture = new InputCapture(host) { SwitchKey = _settings.SwitchKey };
            capture.HooksFailed += _ => OnUi(() => SetStatus("Lost the keyboard and mouse hooks. Click Stop sharing, then Start sharing."));
            // Events from a host that has since been stopped are ignored.
            host.Status += s => OnUi(() => { if (_host == host) SetStatus(s); });
            host.Connected += (name, version) => OnUi(() =>
            {
                if (_host != host) return;
                EnsurePlace(name);
                RebuildPlaces();
                SetStatus(ConnectedStatus(host));
                CheckPeerVersion(name, version);
            });
            host.Disconnected += (name, wasActive) => OnUi(() =>
            {
                if (_host != host) return;
                if (wasActive) _capture?.ForceLocal();
                RebuildPlaces();
                SetStatus(host.IsConnected ? ConnectedStatus(host) : "The other PCs disconnected. Waiting for them to come back…");
            });
            host.StallChanged += (name, stalled) => OnUi(() =>
            {
                if (_host != host) return;
                if (!stalled) { SetStatus(ConnectedStatus(host)); return; }
                // Keep control there through a hiccup. Only after 10 s with no answer does
                // control come home, and then with a note, never silently.
                SetStatus($"The connection to {name} is slow. Waiting for it…");
                _ = Task.Delay(7500).ContinueWith(_ => OnUi(() =>
                {
                    if (_host != host || !host.ActiveStalled || host.ActiveName != name) return;
                    Log.Info($"{name} hasn't answered for 10 s; bringing control back here");
                    _capture?.ReturnToLocal(-1, tellOther: true);
                    SetStatus($"The connection to {name} is stuck. Control is back on this PC; it'll recover by itself.");
                    _tray.ShowBalloonTip(8000, "KeyShare Lite", $"{name} stopped answering, so the keyboard and mouse are back on this PC.", ToolTipIcon.Warning);
                }), TaskScheduler.Default);
            });
            host.ReturnedHome += (side, along) => OnUi(() => { if (_host == host) _capture?.ReturnToLocal(along, tellOther: false, side); });
            capture.RemoteChanged += remote => OnUi(() => SetRemote(remote));

            host.Start();
            _host = host;
            _capture = capture;
            RegisterSwitchHotKey();
            _settings.Running = true;
            _settings.Save();
        }
        catch (Exception ex)
        {
            Log.Error("Start sharing", ex);
            StopAll();
            SetStatus(ex is System.Net.Sockets.SocketException
                ? $"Port {Protocol.TcpPort} is in use. Is another copy of KeyShare Lite running?"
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
        client.HostRemembered += h => OnUi(() =>
        {
            if (_settings.JoinLastHost == h) return;
            _settings.JoinLastHost = h;
            _settings.Save();
        });
        client.Status += s => OnUi(() => { if (_client == client) SetStatus(s); });
        client.Connected += (name, version) => OnUi(() => CheckPeerVersion(name, version));
        client.ActiveChanged += active => OnUi(() => _tray.Text = active ? "KeyShare Lite: controlled remotely" : "KeyShare Lite");
        _client = client;
        client.Start();
        UpdateUi();
    }

    private void StopAll()
    {
        UnregisterSwitchHotKey();
        _capture?.Dispose();
        _capture = null;
        _host?.Dispose();
        _host = null;
        _client?.Dispose();
        _client = null;
        _settings.Running = false;
        _settings.Save();
        SetStatus("Not running.");
        UpdateUi();
    }

    private string? _warnedVersion;

    private void CheckPeerVersion(string name, string version)
    {
        string mine = SecureLink.MyVersion;
        if (version == mine) return;
        string theirs = version.Length > 0 ? version : "an older version";
        Log.Info($"{name} runs KeyShare Lite {theirs}; this PC runs {mine}");
        if (_warnedVersion == version) return;
        _warnedVersion = version;
        _tray.ShowBalloonTip(10_000, "KeyShare Lite versions differ",
            $"{name} runs {theirs}; this PC runs {mine}. Download the same version on both.", ToolTipIcon.Warning);
    }

    // ---- Lock and sleep --------------------------------------------------

    // SystemEvents arrive on their own thread.
    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e) => OnUi(() =>
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
                // Locked while controlling the other PC: bring the mouse home.
                _capture?.ReturnToLocal(-1, tellOther: true);
                Log.Info("Session locked");
                break;
            case SessionSwitchReason.SessionUnlock:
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
            _host?.DropLinks();
            _client?.Reconnect();
        });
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

    // ---- Switch key ----------------------------------------------------------

    private void ShowSwitchKey()
    {
        var key = _settings.SwitchKey;
        _lblSwitchKey.Text = key.ToString();
        _lblTip.Text = $"Move the mouse off the screen edge to switch PCs, or press {key}. " +
                       "Closing the window keeps KeyShare Lite running in the tray.";
        if (_menuSwitch != null) _menuSwitch.Text = $"Switch PC  ({key})";
    }

    private void ChooseSwitchKey()
    {
        var old = _settings.SwitchKey;
        UnregisterSwitchHotKey();
        if (_capture != null) _capture.SwitchKey = new SwitchKey(0, 0, 0); // matches nothing while choosing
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

    /// <summary>Backup route for the switch key, in case the keyboard hook misses it.</summary>
    private void RegisterSwitchHotKey()
    {
        UnregisterSwitchHotKey();
        var key = _settings.SwitchKey;
        if (key.IsMouse) return;
        _hotKeyRegistered = Native.RegisterHotKey(Handle, HotKeyId, key.HotKeyModifiers, (uint)key.Vk);
    }

    private void UnregisterSwitchHotKey()
    {
        if (_hotKeyRegistered) Native.UnregisterHotKey(Handle, HotKeyId);
        _hotKeyRegistered = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY && (int)m.WParam == HotKeyId)
        {
            Log.Info("Switch key arrived by the backup route");
            _capture?.Toggle();
            return;
        }
        base.WndProc(ref m);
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
        var tip = "KeyShare Lite: " + s;
        _tray.Text = tip.Length > 63 ? tip[..62] + "…" : tip;
    }

    private void SetRemote(bool remote)
    {
        _lblStatus.Text = remote ? $"Controlling {_host?.ActiveName ?? "the other PC"}. {_settings.SwitchKey} moves on, and back here after the last PC." : _baseStatus;
        _tray.Text = remote ? "KeyShare Lite: controlling the other PC" : "KeyShare Lite";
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
                : new Place(_settings.OtherSide, 99);
    }

    private static bool TryParsePlace(string s, out Place place)
    {
        place = default;
        var parts = s.Split(':');
        if (parts.Length != 2 || !Enum.TryParse<Side>(parts[0], out var side) || !int.TryParse(parts[1], out int order)) return false;
        place = new Place(side, order);
        return true;
    }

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

    // ---- Plumbing -----------------------------------------------------------

    private void OnUi(Action a)
    {
        if (IsDisposed || Disposing) return;
        try { BeginInvoke(a); } // always deferred, so hook callbacks return right away
        catch (InvalidOperationException) { }
    }

    private bool _exiting;
    private bool _toldAboutTray;

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // The X only hides the window; Exit is in the tray menu.
        if (e.CloseReason == CloseReason.UserClosing && !_exiting)
        {
            e.Cancel = true;
            Hide();
            if (!_toldAboutTray)
            {
                _toldAboutTray = true;
                _tray.ShowBalloonTip(4000, "KeyShare Lite is still running",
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
        base.OnFormClosing(e);
    }

    private static Icon LoadIcon(Size size)
    {
        using var stream = typeof(MainForm).Assembly.GetManifestResourceStream("KeyShare.ico");
        return stream == null ? SystemIcons.Application : new Icon(stream, size);
    }
}
