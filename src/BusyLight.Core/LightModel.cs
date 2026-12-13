using System.Globalization;

namespace BusyLight.Core;

/// <summary>The states the light can show. Ordered only for readability.</summary>
public enum LightState
{
    /// <summary>PBX unreachable or not configured.</summary>
    Unknown,
    Available,
    /// <summary>Do Not Disturb, Away, or any other non-available status profile.</summary>
    Away,
    OnCall,
    Ringing
}

public enum LightEffect { Off, Solid, Blink }

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static readonly RgbColor Black = new(0, 0, 0);

    public bool IsOff => R == 0 && G == 0 && B == 0;

    /// <summary>RRGGBB, upper case, no leading '#'.</summary>
    public string Hex => $"{R:X2}{G:X2}{B:X2}";

    public RgbColor Scale(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        return new RgbColor((byte)(R * percent / 100), (byte)(G * percent / 100), (byte)(B * percent / 100));
    }

    /// <summary>Accepts "RRGGBB", "#RRGGBB" or "off".</summary>
    public static bool TryParse(string? text, out RgbColor color)
    {
        color = Black;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (text.Equals("off", StringComparison.OrdinalIgnoreCase)) return true;
        if (text.StartsWith('#')) text = text[1..];
        if (text.Length != 6) return false;
        if (!int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return false;
        color = new RgbColor((byte)(value >> 16), (byte)(value >> 8), (byte)value);
        return true;
    }
}

/// <summary>What a driver is asked to show. State is carried so webhook drivers can pick a per-state request.</summary>
public sealed record LightCommand(LightState State, RgbColor Color, LightEffect Effect)
{
    public static LightCommand Off(LightState state = LightState.Unknown) => new(state, RgbColor.Black, LightEffect.Off);
}
