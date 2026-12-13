using System.Drawing.Drawing2D;
using BusyLight.Core;
using BusyLight.Core.Drivers;
using BusyLight.Core.Logging;

namespace BusyLight.App;

/// <summary>
/// Demo / test light: a round always-on-top window that shows what a real busy light would show.
/// Lets an engineer prove the phone-system connection before any hardware is plugged in.
/// </summary>
internal sealed class ScreenLightDriver : BusyLightDriver
{
    private readonly Control _ui;
    private LightWindow? _window;

    /// <param name="ui">Any control created on the UI thread; used to get back onto that thread.</param>
    public ScreenLightDriver(ILog log, Control ui) : base(log) => _ui = ui;

    public override string DriverType => "screen";
    public override string DisplayName => "On-screen light";
    public override TimeSpan RefreshInterval => TimeSpan.FromMinutes(1);

    protected override Task WriteAsync(LightCommand command, CancellationToken ct)
    {
        var color = command.Effect == LightEffect.Off ? (Color?)null : Color.FromArgb(command.Color.R, command.Color.G, command.Color.B);
        var label = command.State switch
        {
            LightState.Ringing => "Ringing",
            LightState.OnCall => "On a call",
            LightState.Away => "Away / DND",
            LightState.Available => "Available",
            _ => "No connection",
        };
        _ui.BeginInvoke(() =>
        {
            if (_window == null || _window.IsDisposed)
            {
                _window = new LightWindow();
                _window.Show();
            }
            _window.SetLight(color, label);
        });
        return Task.CompletedTask;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        try
        {
            _ui.BeginInvoke(() =>
            {
                _window?.Close();
                _window = null;
            });
        }
        catch (InvalidOperationException) { /* app is closing; the window goes with it */ }
    }

    private sealed class LightWindow : Form
    {
        private const int Diameter = 110;
        private static Point? _lastLocation; // keep the position across reconnects and Settings
        private Color? _color;
        private string _label = "";
        private Point _dragStart;
        private bool _dragging;

        public LightWindow()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(Diameter, Diameter);
            DoubleBuffered = true;
            BackColor = Color.Black;
            using var path = new GraphicsPath();
            path.AddEllipse(0, 0, Diameter, Diameter);
            Region = new Region(path);

            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
            Location = _lastLocation ?? new Point(area.Right - Diameter - 24, area.Bottom - Diameter - 24);

            MouseDown += (_, e) => { _dragging = e.Button == MouseButtons.Left; _dragStart = e.Location; };
            MouseUp += (_, _) => { _dragging = false; _lastLocation = Location; };
            MouseMove += (_, e) =>
            {
                if (_dragging) Location = new Point(Location.X + e.X - _dragStart.X, Location.Y + e.Y - _dragStart.Y);
            };
        }

        // Never take keyboard focus away from what the user is doing.
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW (not in Alt+Tab)
                return cp;
            }
        }

        public void SetLight(Color? color, string label)
        {
            _color = color;
            _label = color == null ? label == "No connection" ? "No\nconnection" : "Off" : label;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var fill = _color ?? Color.FromArgb(45, 45, 45);
            using (var brush = new SolidBrush(fill)) g.FillEllipse(brush, 3, 3, Diameter - 6, Diameter - 6);
            using (var pen = new Pen(Color.FromArgb(120, 120, 120), 3)) g.DrawEllipse(pen, 3, 3, Diameter - 6, Diameter - 6);

            var bright = fill.R * 0.299 + fill.G * 0.587 + fill.B * 0.114 > 140;
            using var text = new SolidBrush(bright ? Color.Black : Color.White);
            using var font = new Font(SystemFonts.MessageBoxFont?.FontFamily ?? FontFamily.GenericSansSerif, 9f, FontStyle.Bold);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(_label, font, text, new RectangleF(0, 0, Diameter, Diameter), format);
        }
    }
}
