using System.Text;

namespace MechControl.Core.Logging;

public enum LogLevel
{
    Info,
    Warn,
    Error
}

public sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Category, string Message)
{
    public string Formatted => $"{Timestamp:HH:mm:ss.fff} [{Level}] [{Category}] {Message}";
}

/// <summary>
/// 环形内存日志 + 自动轮转文件日志（上限 256KB），供 UI 实时诊断页订阅。
/// </summary>
public sealed class RingLogger
{
    private const int MaxMemoryEntries = 500;
    private const long MaxFileBytes = 256 * 1024;

    private readonly object _lock = new();
    private readonly Queue<LogEntry> _entries = new(MaxMemoryEntries);
    private readonly string _logFilePath;

    public event Action<LogEntry>? EntryAdded;

    public static RingLogger Default { get; } = new();

    public RingLogger(string? logDirectory = null)
    {
        string dir = logDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MechControl", "logs");
        _logFilePath = Path.Combine(dir, "mechcontrol.log");
    }

    public string LogFilePath => _logFilePath;

    public void Info(string category, string message) => Write(LogLevel.Info, category, message);
    public void Warn(string category, string message) => Write(LogLevel.Warn, category, message);
    public void Error(string category, string message) => Write(LogLevel.Error, category, message);

    public IReadOnlyList<LogEntry> GetSnapshot()
    {
        lock (_lock)
        {
            return _entries.ToArray();
        }
    }

    public void ClearMemory()
    {
        lock (_lock)
        {
            _entries.Clear();
        }
    }

    private void Write(LogLevel level, string category, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, category, message);
        lock (_lock)
        {
            if (_entries.Count >= MaxMemoryEntries) _entries.Dequeue();
            _entries.Enqueue(entry);

            try
            {
                string? dir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length > MaxFileBytes)
                {
                    File.WriteAllText(_logFilePath, string.Empty, Encoding.UTF8);
                }

                File.AppendAllText(_logFilePath, entry.Formatted + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // 日志写入失败不应中断主程序
            }
        }

        EntryAdded?.Invoke(entry);
    }
}
