using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace BusyLight.App;

/// <summary>Draws the round tray icon in the current light colour.</summary>
internal static class IconFactory
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    public static Icon Create(Color fill)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var brush = new SolidBrush(fill);
            using var outline = new Pen(Color.FromArgb(200, 40, 40, 40), 2f);
            g.FillEllipse(brush, 3, 3, 26, 26);
            g.DrawEllipse(outline, 3, 3, 26, 26);
        }

        // GetHicon allocates an unmanaged handle; clone into a managed Icon and free the handle.
        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }
}
