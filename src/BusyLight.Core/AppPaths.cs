namespace BusyLight.Core;

/// <summary>Per-user data locations. Everything lives under %LOCALAPPDATA%\3CXBusyLight.</summary>
public static class AppPaths
{
    public const string AppName = "3CXBusyLight";

    /// <summary>Set BUSYLIGHT_DATA_DIR to relocate the data folder (testing, portable use).</summary>
    public static string DataDirectory
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("BUSYLIGHT_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(overridden)) return overridden;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
        }
    }

    public static string DatabasePath => Path.Combine(DataDirectory, "config.db");
    public static string LogDirectory => Path.Combine(DataDirectory, "logs");
}
