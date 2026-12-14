using System.Globalization;
using BusyLight.Core;
using BusyLight.Core.Config;
using BusyLight.Core.Drivers;
using BusyLight.Core.Logging;
using BusyLight.Core.Pbx;
using BusyLight.Core.Sip;
using K = BusyLight.Core.Config.SettingDefinitions;

namespace BusyLight.App;

/// <summary>Setup and configuration window. Shown automatically on first run.</summary>
internal sealed class SettingsForm : Form
{
    private const string KeepStoredKey = "(saved - leave blank to keep)";

    private readonly ConfigStore _store;
    private readonly ILog _log;
    private readonly HttpClient _pbxHttp;
    private readonly HttpClient _relayHttp;
    private readonly HttpClient _lightHttp;
    private readonly AppSettings _loaded;

    // Connection tab
    private readonly ComboBox _mode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _relayUrl = new();
    private readonly TextBox _relayKey = new() { UseSystemPasswordChar = true };
    private readonly TextBox _pbxUrl = new();
    private readonly TextBox _clientId = new();
    private readonly TextBox _clientKey = new() { UseSystemPasswordChar = true };
    private readonly TextBox _extension = new();
    private readonly TextBox _sipServer = new();
    private readonly ComboBox _sipTransport = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _sipAuthId = new();
    private readonly TextBox _sipPassword = new() { UseSystemPasswordChar = true };
    private readonly TextBox _sipFromExtension = new();
    private readonly TextBox _sipProxy = new();
    private readonly ComboBox _sipRegister = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private static readonly string[] RegisterModes = { "auto", "never", "always" };
    private readonly NumericUpDown _pollInterval = new() { Minimum = 0.5m, Maximum = 60, DecimalPlaces = 1, Increment = 0.5m };
    private readonly Button _testConnection = new() { Text = "Test Connection", AutoSize = true };
    private readonly Label _connectionResult = new() { AutoSize = true, MaximumSize = new Size(430, 0) };

    // Light tab
    private readonly ComboBox _model = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _modelNotes = new() { AutoSize = true, MaximumSize = new Size(430, 0), ForeColor = SystemColors.GrayText };
    private readonly NumericUpDown _brightness = new() { Minimum = 1, Maximum = 100 };
    private readonly ComboBox _scheme = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _offWhenAvailable = new() { Text = "Keep the light off when Available", AutoSize = true };
    private readonly TextBox _webhookHost = new();
    private readonly TextBox _webhookUserId = new();
    private readonly TextBox _webhookTemplates = new()
    {
        Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, AcceptsReturn = true,
        Font = new Font(FontFamily.GenericMonospace, 8.5f), Height = 150,
    };
    private readonly Button _loadPreset = new() { Text = "Reset Requests to Preset", AutoSize = true };
    private readonly Button _testLight = new() { Text = "Test Light", AutoSize = true };
    private readonly Label _lightResult = new() { AutoSize = true, MaximumSize = new Size(430, 0) };
    private readonly GroupBox _webhookGroup = new() { Text = "Network light (HTTP webhook)", Dock = DockStyle.Top, AutoSize = true };

    // Advanced tab
    private readonly ComboBox _callSource = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _useWebSocket = new() { Text = "Use Call Control WebSocket for instant updates", AutoSize = true };
    private readonly NumericUpDown _presenceInterval = new() { Minimum = 1, Maximum = 300 };
    private readonly TextBox _availableProfiles = new();
    private readonly TextBox _colorRinging = new();
    private readonly CheckBox _ringingBlink = new() { Text = "Blink while ringing", AutoSize = true };
    private readonly TextBox _colorOnCall = new();
    private readonly TextBox _colorAway = new();
    private readonly TextBox _colorAvailable = new();
    private readonly TextBox _colorUnknown = new();
    private readonly NumericUpDown _blinkInterval = new() { Minimum = 100, Maximum = 5000, Increment = 100 };
    private readonly ComboBox _logLevel = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _autoStart = new() { Text = "Start with Windows", AutoSize = true };

    public SettingsForm(ConfigStore store, ILog log, HttpClient pbxHttp, HttpClient relayHttp, HttpClient lightHttp)
    {
        _store = store;
        _log = log;
        _pbxHttp = pbxHttp;
        _relayHttp = relayHttp;
        _lightHttp = lightHttp;
        _loaded = AppSettings.Load(store);

        Text = "3CX Busy Light - Settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(500, 690);

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(BuildPbxTab());
        tabs.TabPages.Add(BuildLightTab());
        tabs.TabPages.Add(BuildAdvancedTab());

        var save = new Button { Text = "Save", AutoSize = true, DialogResult = DialogResult.None };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        save.Click += (_, _) => { if (Save()) { DialogResult = DialogResult.OK; Close(); } };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8),
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(save);

        Controls.Add(tabs);
        Controls.Add(buttons);
        AcceptButton = save;
        CancelButton = cancel;

        LoadValues();
    }

    // ---------------------------------------------------------------- layout

    private static TableLayoutPanel NewTable()
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(10),
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return table;
    }

    // Controls that belong to one connection mode; only the selected mode's rows are shown.
    private readonly Dictionary<string, List<Control>> _modeControls = new();
    private string? _rowMode;

    private void AddRow(TableLayoutPanel table, string label, Control control)
    {
        var row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var caption = new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) };
        table.Controls.Add(caption, 0, row);
        if (control is TextBox or ComboBox) control.Dock = DockStyle.Fill;
        table.Controls.Add(control, 1, row);
        Track(caption, control);
    }

    private void AddWide(TableLayoutPanel table, Control control)
    {
        var row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(control, 0, row);
        table.SetColumnSpan(control, 2);
        Track(control);
    }

    private void Track(params Control[] controls)
    {
        if (_rowMode == null) return;
        if (!_modeControls.TryGetValue(_rowMode, out var list)) _modeControls[_rowMode] = list = new List<Control>();
        list.AddRange(controls);
    }

    private static readonly string[] Modes = { "sip", "relay", "direct" };
    private string Mode => Modes[Math.Clamp(_mode.SelectedIndex, 0, Modes.Length - 1)];
    private static readonly string[] Schemes = { "flashing", "simple", "full" };
    private string Scheme => Schemes[Math.Clamp(_scheme.SelectedIndex, 0, Schemes.Length - 1)];

    private TabPage BuildPbxTab()
    {
        var table = NewTable();
        _mode.Items.AddRange(new object[]
        {
            "SIP busy lamp (BLF) - no API, call state only",
            "Busylight relay (3CX API through a central server)",
            "Direct to the 3CX API",
        });
        _sipTransport.Items.AddRange(new object[] { "tcp", "tls", "udp" });
        AddRow(table, "Connect through", _mode);
        AddRow(table, "Extension number", _extension);

        _rowMode = "relay";
        AddWide(table, new Label
        {
            AutoSize = true, MaximumSize = new Size(450, 0), Margin = new Padding(3, 12, 3, 3), ForeColor = SystemColors.GrayText,
            Text = "Relay: this PC holds no phone-system credentials, only a relay key for this site.",
        });
        AddRow(table, "Relay URL", _relayUrl);
        AddRow(table, "Relay key", _relayKey);

        _rowMode = "direct";
        AddWide(table, new Label
        {
            AutoSize = true, MaximumSize = new Size(450, 0), Margin = new Padding(3, 12, 3, 3), ForeColor = SystemColors.GrayText,
            Text = "Direct: needs its own API client in the 3CX Admin Console under Integrations > API (see README).",
        });
        AddRow(table, "PBX URL", _pbxUrl);
        AddRow(table, "Client ID", _clientId);
        AddRow(table, "API key", _clientKey);
        AddRow(table, "Poll interval (sec)", _pollInterval);

        _rowMode = "sip";
        AddWide(table, new Label
        {
            AutoSize = true, MaximumSize = new Size(450, 0), Margin = new Padding(3, 12, 3, 3), ForeColor = SystemColors.GrayText,
            Text = "SIP: watches the extension's busy lamp with SIP credentials from the 3CX Admin Console " +
                   "(Users > the user > IP Phone). No 3CX API licence or API key is needed. " +
                   "Shows on a call / not on a call only (no DND or Away).",
        });
        AddRow(table, "SIP server", _sipServer);
        AddRow(table, "SBC address", _sipProxy);
        AddRow(table, "Transport", _sipTransport);
        AddRow(table, "SIP auth ID", _sipAuthId);
        AddRow(table, "SIP password", _sipPassword);
        AddRow(table, "Credentials ext.", _sipFromExtension);
        _sipRegister.Items.AddRange(new object[]
        {
            "Automatic - register only if the PBX requires it",
            "Never register",
            "Always register",
        });
        AddRow(table, "Registration", _sipRegister);
        _rowMode = null;
        AddWide(table, _testConnection);
        AddWide(table, _connectionResult);
        _pbxUrl.PlaceholderText = "https://mycompany.3cx.us";
        _relayUrl.PlaceholderText = "https://busylight-relay.example.workers.dev";
        _sipServer.PlaceholderText = "mycompany.3cx.us";
        _sipAuthId.PlaceholderText = "authentication ID, not the extension number";
        _sipFromExtension.PlaceholderText = "blank = same extension";
        _sipProxy.PlaceholderText = "blank = straight to the PBX; else the SBC's LAN IP";
        // A 3CX SBC takes UDP from local phones by default, so follow the SBC box unless TLS was chosen.
        _sipProxy.TextChanged += (_, _) =>
        {
            if (_loadingValues) return;
            if (_sipProxy.Text.Trim().Length > 0 && (_sipTransport.SelectedItem as string) == "tcp") _sipTransport.SelectedItem = "udp";
            if (_sipProxy.Text.Trim().Length == 0 && (_sipTransport.SelectedItem as string) == "udp") _sipTransport.SelectedItem = "tcp";
        };
        _testConnection.Click += async (_, _) => await TestConnectionAsync();
        _mode.SelectedIndexChanged += (_, _) =>
        {
            OnModeChanged();
            // SIP only knows on a call / not on a call, so red-or-off is the natural choice there.
            if (_loadingValues) return;
            // SIP knows calls only; the API modes can also show away and available.
            if (Mode == "sip" && Scheme == "full") _scheme.SelectedIndex = 0;
            if (Mode != "sip") _scheme.SelectedIndex = 2;
        };

        var page = new TabPage("Connection") { AutoScroll = true };
        page.Controls.Add(table);
        return page;
    }

    private void OnModeChanged()
    {
        var mode = Mode;
        // Show only the selected mode's fields, so SIP setup never shows API or relay boxes.
        foreach (var (owner, controls) in _modeControls)
            foreach (var control in controls) control.Visible = owner == mode;
        _callSource.Enabled = _useWebSocket.Enabled = _presenceInterval.Enabled = mode == "direct";
        _availableProfiles.Enabled = mode != "sip";
    }

    private TabPage BuildLightTab()
    {
        var table = NewTable();
        AddRow(table, "Busy light", _model);
        AddWide(table, _modelNotes);
        AddRow(table, "Brightness (%)", _brightness);
        _scheme.Items.AddRange(new object[]
        {
            "Flashing: flashes while ringing, lit on a call, otherwise off",
            "Simple: lit while on a call, otherwise off",
            "Full: ringing, on a call, away, available",
        });
        AddRow(table, "Colors", _scheme);
        AddWide(table, _offWhenAvailable);
        _scheme.SelectedIndexChanged += (_, _) => OnSchemeChanged();

        var webhook = NewTable();
        AddRow(webhook, "Light IP / host", _webhookHost);
        AddRow(webhook, "User / webhook ID", _webhookUserId);
        _webhookTemplates.Dock = DockStyle.Fill;
        AddWide(webhook, new Label { Text = "Requests sent for each state (see README):", AutoSize = true });
        AddWide(webhook, _webhookTemplates);
        _webhookTemplates.Width = 440;
        AddWide(webhook, _loadPreset);
        _webhookGroup.Controls.Add(webhook);

        var bottom = NewTable();
        AddWide(bottom, _testLight);
        AddWide(bottom, _lightResult);

        foreach (var model in DriverCatalog.Models) _model.Items.Add(model.DisplayName);
        _model.SelectedIndexChanged += (_, _) => OnModelChanged(userInitiated: true);
        _loadPreset.Click += (_, _) => _webhookTemplates.Text = Crlf(WebhookPresets.Get(SelectedModel.WebhookPreset));
        _testLight.Click += async (_, _) => await TestLightAsync();

        var page = new TabPage("Busy Light") { AutoScroll = true };
        // Dock = Top stacks in reverse order of addition.
        page.Controls.Add(bottom);
        page.Controls.Add(_webhookGroup);
        page.Controls.Add(table);
        return page;
    }

    private void OnSchemeChanged()
    {
        var full = Scheme == "full";
        _offWhenAvailable.Enabled = full;
        _colorAway.Enabled = _colorAvailable.Enabled = full;
        _colorRinging.Enabled = _ringingBlink.Enabled = Scheme != "simple";
    }

    private bool _loadingValues;

    private TabPage BuildAdvancedTab()
    {
        var table = NewTable();
        _callSource.Items.AddRange(new object[] { "auto", "callcontrol", "xapi" });
        _logLevel.Items.AddRange(new object[] { "debug", "info", "warn", "error" });
        AddRow(table, "Call state source", _callSource);
        AddWide(table, _useWebSocket);
        AddRow(table, "Status poll (sec)", _presenceInterval);
        AddRow(table, "Available profiles", _availableProfiles);
        AddWide(table, new Label
        {
            AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 10, 3, 3),
            Text = "Colors are RRGGBB hex (for example FF0000), or the word off.",
        });
        AddRow(table, "Ringing", _colorRinging);
        AddWide(table, _ringingBlink);
        AddRow(table, "On a call", _colorOnCall);
        AddRow(table, "DND / Away", _colorAway);
        AddRow(table, "Available", _colorAvailable);
        AddRow(table, "PBX unreachable", _colorUnknown);
        AddRow(table, "Blink interval (ms)", _blinkInterval);
        AddRow(table, "Log level", _logLevel);
        AddWide(table, _autoStart);
        AddWide(table, new Label
        {
            AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(450, 0), Margin = new Padding(3, 10, 3, 3),
            Text = "Settings are stored in " + AppPaths.DatabasePath,
        });

        var page = new TabPage("Advanced") { AutoScroll = true };
        page.Controls.Add(table);
        return page;
    }

    // ---------------------------------------------------------------- load / save

    private DeviceModel SelectedModel =>
        DriverCatalog.Models[Math.Max(0, _model.SelectedIndex)];

    private static string Crlf(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private void LoadValues()
    {
        _loadingValues = true;
        _sipServer.Text = _loaded.SipServer;
        _sipTransport.SelectedItem = _loaded.SipTransport is "tls" or "udp" ? _loaded.SipTransport : "tcp";
        _sipProxy.Text = _loaded.SipProxy;
        _sipAuthId.Text = _loaded.SipAuthId;
        _sipPassword.PlaceholderText = _loaded.SipPassword.Length > 0 ? KeepStoredKey : "SIP authentication password";
        _sipFromExtension.Text = _loaded.SipFromExtension;
        _sipRegister.SelectedIndex = Math.Max(0, Array.IndexOf(RegisterModes, _loaded.SipRegister));
        _relayUrl.Text = _loaded.RelayUrl;
        _relayKey.PlaceholderText = _loaded.RelayKey.Length > 0 ? KeepStoredKey : "from the password manager";
        _pbxUrl.Text = _loaded.PbxUrl;
        _clientId.Text = _loaded.ClientId;
        _clientKey.PlaceholderText = _loaded.ClientKey.Length > 0 ? KeepStoredKey : "shown once when the API client is created";
        _extension.Text = _loaded.ExtensionNumber;
        _pollInterval.Value = (decimal)_loaded.PollIntervalSec;

        _webhookHost.Text = _loaded.WebhookHost;
        _webhookUserId.Text = _loaded.WebhookUserId;
        _webhookTemplates.Text = Crlf(_loaded.WebhookTemplates);
        _brightness.Value = _loaded.BrightnessPercent;
        _offWhenAvailable.Checked = _loaded.ColorAvailable.IsOff;

        var model = DriverCatalog.Find(_loaded.DeviceModel);
        _model.SelectedIndex = DriverCatalog.Models.ToList().IndexOf(model);
        OnModelChanged(userInitiated: false);

        _callSource.SelectedItem = _loaded.CallSource is "callcontrol" or "xapi" ? _loaded.CallSource : "auto";
        _useWebSocket.Checked = _loaded.UseWebSocket;
        _presenceInterval.Value = (decimal)_loaded.PresencePollIntervalSec;
        _availableProfiles.Text = string.Join(", ", _loaded.AvailableProfiles);
        _colorRinging.Text = ColorText(_loaded.ColorRinging);
        _ringingBlink.Checked = _loaded.RingingBlink;
        _colorOnCall.Text = ColorText(_loaded.ColorOnCall);
        _colorAway.Text = ColorText(_loaded.ColorAway);
        _colorAvailable.Text = ColorText(_loaded.ColorAvailable);
        _colorUnknown.Text = ColorText(_loaded.ColorUnknown);
        _blinkInterval.Value = _loaded.BlinkIntervalMs;
        _logLevel.SelectedItem = _loaded.LogLevel is "debug" or "warn" or "error" ? _loaded.LogLevel : "info";
        _mode.SelectedIndex = Math.Max(0, Array.IndexOf(Modes, _loaded.ConnectionMode));
        OnModeChanged();
        _scheme.SelectedIndex = Math.Max(0, Array.IndexOf(Schemes, _loaded.LightScheme));
        OnSchemeChanged();
        _loadingValues = false;
        _autoStart.Checked = AutoStart.IsEnabled || _loaded.Validate().Count > 0; // default on for a new install

        _offWhenAvailable.CheckedChanged += (_, _) =>
            _colorAvailable.Text = _offWhenAvailable.Checked ? "off" : "00FF00";
    }

    private static string ColorText(RgbColor color) => color.IsOff ? "off" : color.Hex;

    private void OnModelChanged(bool userInitiated)
    {
        var model = SelectedModel;
        _modelNotes.Text = model.Notes;
        _webhookGroup.Visible = model.DriverType == "http_webhook";
        // Picking a different network light loads its ready-made requests; an existing custom set is kept on load.
        if (model.WebhookPreset != null && (userInitiated || _webhookTemplates.Text.Trim().Length == 0))
            _webhookTemplates.Text = Crlf(WebhookPresets.Get(model.WebhookPreset));
    }

    /// <summary>The form's current values as settings, without saving. Null (with a message shown) when invalid.</summary>
    private AppSettings? Collect(bool requirePbx)
    {
        var s = new AppSettings
        {
            ConnectionMode = Mode,
            LightScheme = Scheme,
            SipServer = _sipServer.Text.Trim(),
            SipTransport = _sipTransport.SelectedItem as string ?? "tcp",
            SipProxy = _sipProxy.Text.Trim(),
            SipAuthId = _sipAuthId.Text.Trim(),
            SipPassword = _sipPassword.Text.Length > 0 ? _sipPassword.Text : _loaded.SipPassword,
            SipFromExtension = _sipFromExtension.Text.Trim(),
            SipRegister = RegisterModes[Math.Max(0, _sipRegister.SelectedIndex)],
            RelayUrl = _relayUrl.Text.Trim(),
            RelayKey = _relayKey.Text.Length > 0 ? _relayKey.Text.Trim() : _loaded.RelayKey,
            PbxUrl = _pbxUrl.Text.Trim(),
            ClientId = _clientId.Text.Trim(),
            ClientKey = _clientKey.Text.Length > 0 ? _clientKey.Text : _loaded.ClientKey,
            ExtensionNumber = _extension.Text.Trim(),
            PollIntervalSec = (double)_pollInterval.Value,
            PresencePollIntervalSec = (double)_presenceInterval.Value,
            CallSource = _callSource.SelectedItem as string ?? "auto",
            UseWebSocket = _useWebSocket.Checked,
            DeviceModel = SelectedModel.Id,
            DriverType = SelectedModel.DriverType,
            BrightnessPercent = (int)_brightness.Value,
            RingingBlink = _ringingBlink.Checked,
            BlinkIntervalMs = (int)_blinkInterval.Value,
            WebhookPreset = SelectedModel.WebhookPreset ?? _loaded.WebhookPreset,
            WebhookHost = _webhookHost.Text.Trim(),
            WebhookUserId = _webhookUserId.Text.Trim(),
            WebhookTemplates = _webhookTemplates.Text,
            WebhookTimeoutMs = _loaded.WebhookTimeoutMs,
            LogLevel = _logLevel.SelectedItem as string ?? "info",
        };

        var profiles = _availableProfiles.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        s.AvailableProfiles = profiles.Length > 0 ? profiles : new[] { "Available" };

        var problems = new List<string>();
        RgbColor Parse(TextBox box, string name)
        {
            if (RgbColor.TryParse(box.Text, out var color)) return color;
            problems.Add($"{name} color must be RRGGBB hex or 'off'.");
            return RgbColor.Black;
        }
        s.ColorRinging = Parse(_colorRinging, "Ringing");
        s.ColorOnCall = Parse(_colorOnCall, "On a call");
        s.ColorAway = Parse(_colorAway, "DND / Away");
        s.ColorAvailable = Parse(_colorAvailable, "Available");
        s.ColorUnknown = Parse(_colorUnknown, "PBX unreachable");

        if (requirePbx) problems.AddRange(s.Validate());
        if (s.DriverType == "http_webhook")
        {
            try
            {
                if (HttpWebhookDriver.ParseTemplates(s.WebhookTemplates).Count == 0)
                    problems.Add("Network light: no requests are defined. Click 'Reset Requests to Preset'.");
            }
            catch (FormatException ex)
            {
                problems.Add("Network light requests: " + ex.Message);
            }
            if (s.WebhookTemplates.Contains("{host}") && s.WebhookHost.Length == 0)
                problems.Add("Network light: enter the light's IP address or host name.");
        }

        if (problems.Count == 0) return s;
        MessageBox.Show(this, string.Join(Environment.NewLine, problems), "Please check these settings",
            MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return null;
    }

    private bool Save()
    {
        var s = Collect(requirePbx: true);
        if (s == null) return false;
        try
        {
            string N(double value) => value.ToString(CultureInfo.InvariantCulture);
            _store.Set(K.ConnectionMode, s.ConnectionMode);
            _store.Set(K.LightScheme, s.LightScheme);
            _store.Set(K.SipServer, s.SipServer);
            _store.Set(K.SipTransport, s.SipTransport);
            _store.Set(K.SipProxy, s.SipProxy);
            _store.Set(K.SipAuthId, s.SipAuthId);
            if (_sipPassword.Text.Length > 0) _store.Set(K.SipPassword, _sipPassword.Text);
            _store.Set(K.SipFromExtension, s.SipFromExtension);
            _store.Set(K.SipRegister, s.SipRegister);
            _store.Set(K.RelayUrl, s.RelayUrl);
            if (_relayKey.Text.Length > 0) _store.Set(K.RelayKey, _relayKey.Text.Trim());
            _store.Set(K.PbxUrl, s.PbxUrl);
            _store.Set(K.ClientId, s.ClientId);
            if (_clientKey.Text.Length > 0) _store.Set(K.ClientKey, _clientKey.Text);
            _store.Set(K.ExtensionNumber, s.ExtensionNumber);
            _store.Set(K.PollIntervalSec, N(s.PollIntervalSec));
            _store.Set(K.PresencePollIntervalSec, N(s.PresencePollIntervalSec));
            _store.Set(K.CallSource, s.CallSource);
            _store.Set(K.UseWebSocket, s.UseWebSocket ? "true" : "false");
            _store.Set(K.AvailableProfiles, string.Join(",", s.AvailableProfiles));
            _store.Set(K.DeviceModel, s.DeviceModel);
            _store.Set(K.DriverType, s.DriverType);
            _store.Set(K.BrightnessPercent, s.BrightnessPercent.ToString(CultureInfo.InvariantCulture));
            _store.Set(K.ColorRinging, ColorText(s.ColorRinging));
            _store.Set(K.RingingBlink, s.RingingBlink ? "true" : "false");
            _store.Set(K.ColorOnCall, ColorText(s.ColorOnCall));
            _store.Set(K.ColorAway, ColorText(s.ColorAway));
            _store.Set(K.ColorAvailable, ColorText(s.ColorAvailable));
            _store.Set(K.ColorUnknown, ColorText(s.ColorUnknown));
            _store.Set(K.BlinkIntervalMs, s.BlinkIntervalMs.ToString(CultureInfo.InvariantCulture));
            _store.Set(K.WebhookPreset, s.WebhookPreset);
            _store.Set(K.WebhookHost, s.WebhookHost);
            _store.Set(K.WebhookUserId, s.WebhookUserId);
            _store.Set(K.WebhookTemplates, s.WebhookTemplates);
            _store.Set(K.LogLevel, s.LogLevel);
            AutoStart.Set(_autoStart.Checked);
            _log.Info("Settings saved.");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error("Could not save settings.", ex);
            MessageBox.Show(this, "Could not save settings:\n\n" + ex.Message, "3CX Busy Light",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    // ---------------------------------------------------------------- test buttons

    private async Task TestConnectionAsync()
    {
        var s = Collect(requirePbx: true);
        if (s == null) return;
        _testConnection.Enabled = false;
        _connectionResult.ForeColor = SystemColors.ControlText;
        _connectionResult.Text = "Connecting...";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            if (s.ConnectionMode == "sip")
            {
                await using var sip = new SipBlfMonitor(s.ToSipOptions(), _log);
                PbxSnapshot state;
                while (true)
                {
                    // A PBX that refuses subscribe-only makes the monitor reconnect once and register.
                    try { state = await sip.GetSnapshotAsync(timeout.Token); break; }
                    catch (PbxApiException ex) when (ex.Message.StartsWith("Reconnecting", StringComparison.Ordinal))
                    {
                        await Task.Delay(300, timeout.Token);
                    }
                }
                _connectionResult.ForeColor = Color.DarkGreen;
                _connectionResult.Text =
                    $"Subscribed to extension {s.ExtensionNumber} over SIP ({s.SipTransport.ToUpperInvariant()}" +
                    $"{(s.SipProxy.Length > 0 ? " through the SBC at " + s.SipProxy : "")}). " +
                    $"Right now: {(state.Activity == CallActivity.None ? "not on a call" : state.Activity.ToString())}." +
                    (sip.Registered ? " The PBX required a registration, so the light is registered and declines calls." : "");
                return;
            }
            if (s.ConnectionMode == "relay")
            {
                var relay = new RelayClient(_relayHttp, s.RelayBaseUri!, s.RelayKey, s.ExtensionNumber);
                var snapshot = await relay.GetSnapshotAsync(timeout.Token);
                _connectionResult.ForeColor = Color.DarkGreen;
                _connectionResult.Text =
                    $"Connected through the relay. Extension {s.ExtensionNumber} ({snapshot.DisplayName}), " +
                    $"status \"{snapshot.ProfileName}\", calls: {snapshot.Activity}.";
                return;
            }

            var tokens = new TokenProvider(_pbxHttp, s.PbxBaseUri!, s.ClientId, s.ClientKey, _log);
            var client = new ThreeCxClient(_pbxHttp, tokens, s, _log);
            var presence = await client.GetPresenceAsync(timeout.Token);
            var activity = await client.GetCallActivityAsync(timeout.Token);
            var source = client.ActiveCallSource == "callcontrol"
                ? "Call Control API (fast)"
                : "XAPI ActiveCalls polling (Call Control not granted for this extension)";
            _connectionResult.ForeColor = Color.DarkGreen;
            _connectionResult.Text =
                $"Connected. Extension {presence.Number} ({presence.DisplayName}), status \"{presence.ProfileName}\", " +
                $"calls: {activity}. Call state via {source}.";
        }
        catch (Exception ex)
        {
            _connectionResult.ForeColor = Color.Firebrick;
            _connectionResult.Text = ex is TaskCanceledException or OperationCanceledException
                ? "No answer in time. Check the address and network."
                : ex.Message;
        }
        finally
        {
            _testConnection.Enabled = true;
        }
    }

    private async Task TestLightAsync()
    {
        var s = Collect(requirePbx: false);
        if (s == null) return;
        _testLight.Enabled = false;
        _lightResult.ForeColor = SystemColors.ControlText;
        try
        {
            if (s.DriverType.EndsWith("_usb", StringComparison.Ordinal))
            {
                var found = DriverCatalog.DetectUsb(s.DriverType);
                _lightResult.Text = found.Count > 0 ? "Found: " + string.Join(", ", found) : "No matching USB light detected.";
            }

            await using var driver = DriverCatalog.Create(s, _log, _lightHttp);
            var simple = s.LightScheme != "full";
            var states = s.LightScheme == "simple" ? new[] { LightState.OnCall }
                : s.LightScheme == "flashing" ? new[] { LightState.Ringing, LightState.OnCall }
                : new[] { LightState.Ringing, LightState.OnCall, LightState.Away, LightState.Available };
            foreach (var state in states)
            {
                var command = s.CommandFor(state);
                if (command.Effect == LightEffect.Off) command = new LightCommand(state, new RgbColor(0, 255, 0), LightEffect.Solid);
                await driver.ApplyAsync(command);
                if (driver.LastError != null) break;
                await Task.Delay(1800);
            }
            await driver.TurnOffAsync();

            if (driver.LastError != null)
            {
                _lightResult.ForeColor = Color.Firebrick;
                _lightResult.Text = driver.LastError;
            }
            else if (s.DriverType != "none")
            {
                _lightResult.ForeColor = Color.DarkGreen;
                _lightResult.Text += (_lightResult.Text.Length > 0 ? " " : "") +
                    (simple ? "Test sent: " + (s.LightScheme == "flashing" ? "ringing flash, " : "") + "on-a-call color, then off." : "Test sent: blue blink, red, amber, green.") +
                    " If the light did not change, check the model selection.";
            }
        }
        finally
        {
            _testLight.Enabled = true;
        }
    }
}
