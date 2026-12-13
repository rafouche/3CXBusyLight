using System.Text;

namespace BusyLight.Core.Logging;

public enum LogLevel { Debug, Info, Warn, Error }

public interface ILog
{
    void Write(LogLevel level, string message, Exception? ex = null);
}

public static class LogExtensions
{
    public static void Debug(this ILog log, string message) => log.Write(LogLevel.Debug, message);
    public static void Info(this ILog log, string message) => log.Write(LogLevel.Info, message);
    public static void Warn(this ILog log, string message, Exception? ex = null) => log.Write(LogLevel.Warn, message, ex);
    public static void Error(this ILog log, string message, Exception? ex = null) => log.Write(LogLevel.Error, message, ex);
}

public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();
    public void Write(LogLevel level, string message, Exception? ex = null) { }
}

/// <summary>
/// Size-based rotating log: busylight.log, busylight.1.log ... busylight.N.log.
/// A logging failure must never take the app down, so all IO errors are swallowed.
/// </summary>
public sealed class RollingFileLog : ILog
{
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly int _maxFiles;

    public LogLevel MinimumLevel { get; set; } = LogLevel.Info;

    public RollingFileLog(string directory, long maxBytes = 1_000_000, int maxFiles = 5)
    {
        _directory = directory;
        _maxBytes = maxBytes;
        _maxFiles = Math.Max(1, maxFiles);
    }

    public string CurrentFile => Path.Combine(_directory, "busylight.log");

    public void Write(LogLevel level, string message, Exception? ex = null)
    {
        if (level < MinimumLevel) return;
        var line = new StringBuilder()
            .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
            .Append(" [").Append(level.ToString().ToUpperInvariant()).Append("] ")
            .Append(message);
        if (ex != null) line.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
        line.AppendLine();

        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                RotateIfNeeded();
                File.AppendAllText(CurrentFile, line.ToString(), Encoding.UTF8);
            }
            catch
            {
                // Disk full, folder locked, etc. Nothing useful to do.
            }
        }
    }

    private void RotateIfNeeded()
    {
        var current = new FileInfo(CurrentFile);
        if (!current.Exists || current.Length < _maxBytes) return;

        var oldest = Archive(_maxFiles - 1);
        if (File.Exists(oldest)) File.Delete(oldest);
        for (var i = _maxFiles - 2; i >= 1; i--)
        {
            if (File.Exists(Archive(i))) File.Move(Archive(i), Archive(i + 1));
        }
        if (_maxFiles > 1) File.Move(CurrentFile, Archive(1));
        else File.Delete(CurrentFile);
    }

    private string Archive(int index) => Path.Combine(_directory, $"busylight.{index}.log");
}
