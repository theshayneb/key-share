namespace KeyShare;

/// <summary>A monitor as the Monitors window shows it: name, the inputs it lists, and its raw capabilities.</summary>
internal sealed record MonitorChoice(string Name, bool Primary, List<int> Inputs, string? Capabilities)
{
    public override string ToString() => Primary ? $"{Name} (main display)" : Name;
}

/// <summary>
/// Settings for switching a monitor's input: which monitor, the input for this PC and
/// for each joined PC, and a key that steps through the inputs.
/// </summary>
internal sealed class MonitorDialog : Form
{
    private readonly List<MonitorChoice> _monitors;
    private readonly ComboBox _cbMonitor = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
    private readonly ComboBox _cbHome = InputBox();
    private readonly Dictionary<string, ComboBox> _cbPcs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Label _lblKey = new() { AutoSize = true, Margin = new Padding(3, 7, 8, 3) };
    private SwitchKey? _key;
    private SwitchKey? _rotateKey;
    private readonly Label _lblRotateKey = new() { AutoSize = true, Margin = new Padding(3, 7, 8, 3) };

    public string MonitorName => (_cbMonitor.SelectedItem as MonitorChoice)?.Name ?? "";
    public int HomeInput => Code(_cbHome);
    public Dictionary<string, int> PcInputs => _cbPcs.ToDictionary(p => p.Key, p => Code(p.Value), StringComparer.OrdinalIgnoreCase);
    public SwitchKey? MonitorKey => _key;
    public SwitchKey? RotateKey => _rotateKey;
    public int AwayMode => Math.Max(0, _cbAway.SelectedIndex);
    public bool AutoSwitch => _cbAuto.Checked;
    private readonly CheckBox _cbAuto = new()
    {
        Text = "Switch automatically when the mouse moves to or from those PCs\r\n(off: only the input key and the tray menu switch it)",
        AutoSize = true, Margin = new Padding(3, 8, 3, 3),
    };
    public string MainWhileAway => _cbMainWhileAway.SelectedIndex <= 0 ? "" : _cbMainWhileAway.SelectedItem?.ToString() ?? "";
    private readonly ComboBox _cbMainWhileAway = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
    private readonly ComboBox _cbAway = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420 };

    /// <param name="pcs">Joined PCs to set an input for (empty on a PC that joins another).</param>
    public MonitorDialog(List<MonitorChoice> monitors, string monitorName, int homeInput,
        IEnumerable<string> pcs, IReadOnlyDictionary<string, int> pcInputs, SwitchKey? key, SwitchKey? rotateKey, int awayMode, string mainWhileAway, bool autoSwitch)
    {
        _cbAuto.Checked = autoSwitch;
        _cbAway.Items.AddRange([
            "leave everything as it is",
            "move this PC's windows and main display to another screen",
            "turn the monitor off in Windows (not recommended)",
        ]);
        _cbAway.SelectedIndex = Math.Clamp(awayMode, 0, 2);
        _cbMainWhileAway.Items.Add("(the largest other display)");
        foreach (var m in monitors) _cbMainWhileAway.Items.Add(m.Name);
        int pick = _cbMainWhileAway.Items.Cast<object>().ToList().FindIndex(i => string.Equals(i.ToString(), mainWhileAway, StringComparison.OrdinalIgnoreCase));
        _cbMainWhileAway.SelectedIndex = pick > 0 ? pick : 0;
        _cbAway.SelectedIndexChanged += (_, _) => _cbMainWhileAway.Enabled = _cbAway.SelectedIndex > 0;
        _cbMainWhileAway.Enabled = awayMode > 0;
        _monitors = monitors;
        _key = key;
        _rotateKey = rotateKey;
        Text = "Monitors";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        Font = new Font("Segoe UI", 9.75f);

        var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        void AddRow(string caption, Control control)
        {
            grid.Controls.Add(new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 12, 3) });
            grid.Controls.Add(control);
        }

        if (monitors.Count == 0)
        {
            grid.Controls.Add(new Label
            {
                Text = "No monitors found that can be controlled from this PC.",
                AutoSize = true, Margin = new Padding(3, 3, 3, 12),
            });
            grid.SetColumnSpan(grid.Controls[^1], 2);
        }

        _cbMonitor.Items.AddRange(monitors.ToArray());
        AddRow("Monitor", _cbMonitor);
        AddRow("This PC's input", _cbHome);
        foreach (var pc in pcs.Concat(pcInputs.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n))
        {
            var cb = InputBox();
            _cbPcs[pc] = cb;
            AddRow($"{pc}'s input", cb);
        }

        grid.Controls.Add(_cbAuto);
        grid.SetColumnSpan(_cbAuto, 2);
        AddRow("While the monitor shows another PC", _cbAway);
        AddRow("Move them to (and make main)", _cbMainWhileAway);

        var change = new Button { Text = "Change…", AutoSize = true };
        var clear = new Button { Text = "None", AutoSize = true };
        change.Click += (_, _) =>
        {
            using var dlg = new SwitchKeyDialog("Choose input key", "switch the monitor's input with");
            if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Result != null) { _key = dlg.Result; ShowKey(); }
        };
        clear.Click += (_, _) => { _key = null; ShowKey(); };
        AddRow("Input key", Row(_lblKey, change, clear));
        ShowKey();

        var rotateChange = new Button { Text = "Change…", AutoSize = true };
        var rotateClear = new Button { Text = "None", AutoSize = true };
        rotateChange.Click += (_, _) =>
        {
            using var dlg = new SwitchKeyDialog("Choose rotate key", "turn the screen under the mouse between landscape and portrait with");
            if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Result == null) return;
            if (dlg.Result.IsMouse)
            {
                MessageBox.Show(this, "Please pick a keyboard key (with Ctrl, Alt, Shift or Win if you like) for rotating.", "KeyShare");
                return;
            }
            _rotateKey = dlg.Result;
            ShowKey();
        };
        rotateClear.Click += (_, _) => { _rotateKey = null; ShowKey(); };
        AddRow("Rotate key", Row(_lblRotateKey, rotateChange, rotateClear));
        ShowKey();

        // Try any input number by hand, to find the ones a monitor really uses.
        var testCode = new TextBox { Width = 50, Text = "05", CharacterCasing = CharacterCasing.Upper };
        var testSend = new Button { Text = "Send", AutoSize = true };
        var testResult = new Label { AutoSize = true, MaximumSize = new Size(360, 0), Margin = new Padding(3, 7, 3, 3), ForeColor = SystemColors.GrayText };
        testSend.Click += async (_, _) =>
        {
            if (_cbMonitor.SelectedItem is not MonitorChoice choice ||
                !int.TryParse(testCode.Text.Trim(), System.Globalization.NumberStyles.HexNumber, null, out int value) || value is < 0 or > 0xFF)
            {
                testResult.Text = "Enter a number in hex, such as 05 or 11.";
                return;
            }
            testSend.Enabled = false;
            testResult.Text = "Sending…";
            var outcome = await Monitors.Run(() => Monitors.Find(choice.Name) is { } m ? Monitors.SendInputRaw(m, value) : null);
            string Show(int? v) => v is int x ? (x & 0xFF).ToString("X2") : "no answer";
            testResult.Text = outcome == null ? "This PC doesn't see that monitor right now."
                : !outcome.Sent ? $"Not sent: {outcome.Problem}"
                : $"Sent {value:X2}. The monitor said {Show(outcome.Before)} before, {Show(outcome.After)} after.";
            Log.Info($"Input test on {choice.Name}: {testResult.Text}");
            testSend.Enabled = true;
        };
        AddRow("Test an input number", Row(testCode, testSend, testResult));

        var details = new Button { Text = "Details…", AutoSize = true };
        details.Click += (_, _) => ShowDetails();
        var ok = new Button { Text = "OK", AutoSize = true, DialogResult = DialogResult.OK, MinimumSize = new Size(80, 0) };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel, MinimumSize = new Size(80, 0) };
        AcceptButton = ok;
        CancelButton = cancel;

        var note = new Label
        {
            AutoSize = true, MaximumSize = new Size(520, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 12, 3, 6),
            Text = "The input key steps the monitor between the inputs above, wherever the mouse is; the tray menu's " +
                   "Monitor input picks one. The rotate key turns the screen under the mouse between landscape " +
                   "and portrait (the tray menu's Rotate screen has every orientation). Picture-in-picture isn't controllable yet: Details shows what this monitor " +
                   "says it supports, which helps work out how.",
        };
        grid.Controls.Add(note);
        grid.SetColumnSpan(note, 2);
        var buttons = Row(details, ok, cancel);
        grid.Controls.Add(buttons);
        grid.SetColumnSpan(buttons, 2);
        Controls.Add(grid);

        _cbMonitor.SelectedIndexChanged += (_, _) => FillInputs();
        var selected = monitors.FirstOrDefault(m => string.Equals(m.Name, monitorName, StringComparison.OrdinalIgnoreCase))
                       ?? monitors.FirstOrDefault(m => m.Primary) ?? monitors.FirstOrDefault();
        if (selected != null) _cbMonitor.SelectedItem = selected;
        FillInputs(homeInput, pcInputs);
    }

    private sealed record InputItem(int Code, string Name)
    {
        public override string ToString() => Name;
    }

    private static ComboBox InputBox() => new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };

    private static int Code(ComboBox cb) => (cb.SelectedItem as InputItem)?.Code ?? 0;

    /// <summary>Fills the input lists from the selected monitor, keeping (or setting) what's chosen.</summary>
    private void FillInputs(int? home = null, IReadOnlyDictionary<string, int>? pcs = null)
    {
        var inputs = (_cbMonitor.SelectedItem as MonitorChoice)?.Inputs ?? Monitors.Inputs(null);
        void Fill(ComboBox cb, int code)
        {
            cb.Items.Clear();
            cb.Items.Add(new InputItem(0, "(none)"));
            foreach (int c in inputs) cb.Items.Add(new InputItem(c, Monitors.InputName(c)));
            if (code != 0 && !inputs.Contains(code)) cb.Items.Add(new InputItem(code, Monitors.InputName(code)));
            cb.SelectedItem = cb.Items.Cast<InputItem>().First(i => i.Code == code);
        }
        Fill(_cbHome, home ?? Code(_cbHome));
        foreach (var (pc, cb) in _cbPcs)
            Fill(cb, pcs != null ? (pcs.TryGetValue(pc, out int c) ? c : 0) : Code(cb));
    }

    private void ShowKey()
    {
        _lblKey.Text = _key?.ToString() ?? "(none)";
        _lblRotateKey.Text = _rotateKey?.ToString() ?? "(none)";
    }

    /// <summary>Everything the monitor reports about itself, to copy and send for working out picture-in-picture.</summary>
    private void ShowDetails()
    {
        var text = string.Join("\r\n\r\n", _monitors.Select(m =>
            $"{m.Name}{(m.Primary ? " (main display)" : "")}\r\nInputs: {string.Join(", ", m.Inputs.Select(c => $"{Monitors.InputName(c)} ({c:X2})"))}\r\n" +
            $"Capabilities: {m.Capabilities ?? "(the monitor didn't say; is DDC/CI turned on in its menu?)"}"));
        using var f = new Form
        {
            Text = "Monitor details", Width = 760, Height = 420, StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
        };
        var box = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill, Text = text, Font = new Font("Consolas", 9f), WordWrap = true };
        var copy = new Button { Text = "Copy", Dock = DockStyle.Bottom, Height = 32 };
        copy.Click += (_, _) => { try { Clipboard.SetText(text); } catch { } };
        f.Controls.Add(box);
        f.Controls.Add(copy);
        f.ShowDialog(this);
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        foreach (var c in controls) { c.Anchor = AnchorStyles.Left; p.Controls.Add(c); }
        return p;
    }
}
