using BusyLight.Core.Engine;

namespace BusyLight.App;

/// <summary>
/// Connection Status window: one glance tells whether the app is really connected to the phone
/// system, with the details an engineer needs when it is not. Refreshes every second.
/// </summary>
internal sealed class StatusForm : Form
{
    private readonly Func<ConnectionReport?> _getReport;
    private readonly Label _headline = new()
    {
        Dock = DockStyle.Top, Height = 44, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 0, 0),
        Font = new Font(SystemFonts.MessageBoxFont?.FontFamily ?? FontFamily.GenericSansSerif, 13f, FontStyle.Bold), ForeColor = Color.White,
    };
    private readonly Label _summary = new()
    {
        Dock = DockStyle.Top, Height = 40, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 12, 0), AutoEllipsis = true,
    };
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.None,
        BorderStyle = BorderStyle.None, ShowItemToolTips = true,
    };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private ConnectionReport? _last;

    public StatusForm(Func<ConnectionReport?> getReport, Action reconnect, Action openSettings, Action openLogs)
    {
        _getReport = getReport;
        Text = "3CX Busy Light - Connection Status";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(560, 520);
        MinimumSize = new Size(440, 360);
        MaximizeBox = false;

        _list.Columns.Add("Item", 210);
        _list.Columns.Add("Value", 330);
        _list.Resize += (_, _) => _list.Columns[1].Width = Math.Max(120, _list.ClientSize.Width - _list.Columns[0].Width - 4);

        Button NewButton(string text, Action onClick)
        {
            var button = new Button { Text = text, AutoSize = true };
            button.Click += (_, _) => onClick();
            return button;
        }
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8), FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.Add(NewButton("Close", Close));
        buttons.Controls.Add(NewButton("Open Log Folder", openLogs));
        buttons.Controls.Add(NewButton("Copy Details", CopyDetails));
        buttons.Controls.Add(NewButton("Settings...", openSettings));
        buttons.Controls.Add(NewButton("Reconnect Now", reconnect));

        // Dock order: last added sits at the outside.
        Controls.Add(_list);
        Controls.Add(_summary);
        Controls.Add(_headline);
        Controls.Add(buttons);

        _timer.Tick += (_, _) => RefreshReport();
        _timer.Start();
        RefreshReport();
    }

    private void CopyDetails()
    {
        if (_last == null) return;
        try { Clipboard.SetText(_last.ToText()); } catch (System.Runtime.InteropServices.ExternalException) { /* clipboard busy */ }
    }

    private void RefreshReport()
    {
        var report = _getReport();
        _last = report;
        if (report == null)
        {
            _headline.Text = "Not running";
            _headline.BackColor = Color.Gray;
            _summary.Text = "Monitoring is stopped: the app is not configured yet, or Settings is open.";
            _list.Items.Clear();
            return;
        }

        (_headline.Text, _headline.BackColor) = report.Health switch
        {
            "good" => ("Connection: GOOD", Color.FromArgb(0, 128, 0)),
            "starting" => ("Connecting...", Color.FromArgb(200, 130, 0)),
            _ => ("Connection: PROBLEM", Color.FromArgb(190, 30, 30)),
        };
        _summary.Text = report.Summary;

        // Update in place so the list does not flicker or lose its scroll position every second.
        _list.BeginUpdate();
        while (_list.Items.Count > report.Lines.Count) _list.Items.RemoveAt(_list.Items.Count - 1);
        for (var i = 0; i < report.Lines.Count; i++)
        {
            var (name, value) = (report.Lines[i].Key, report.Lines[i].Value);
            if (i >= _list.Items.Count) _list.Items.Add(new ListViewItem(new[] { name, value }));
            var item = _list.Items[i];
            if (item.Text != name) item.Text = name;
            if (item.SubItems[1].Text != value) item.SubItems[1].Text = value;
            item.ToolTipText = value;
            var bad = value.Contains("PROBLEM", StringComparison.Ordinal) || name is "Problem" or "SIP problem";
            item.ForeColor = bad ? Color.Firebrick : SystemColors.WindowText;
        }
        _list.EndUpdate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
