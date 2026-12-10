using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace DataJackUIGui.Services;

public enum LogSource
{
    DataJackUI,
    IceBreaker,
    JackIn
}

public enum LogLevel
{
    Info,
    Warning,
    Error,
    Debug
}

public sealed record LogEntry(
    string Timestamp,
    LogSource Source,
    LogLevel Level,
    string Message)
{
    public string SourceLabel => Source switch
    {
        LogSource.IceBreaker => "IceBreaker",
        LogSource.JackIn => "Jack-in",
        _ => "DataJackUI"
    };

    public string SourceColor => Source switch
    {
        LogSource.IceBreaker => "#38bdf8",
        LogSource.JackIn => "#34d399",
        _ => "#a78bfa"
    };

    public string LevelLabel => Level switch
    {
        LogLevel.Error => "ERR",
        LogLevel.Warning => "WRN",
        LogLevel.Debug => "DBG",
        _ => "INF"
    };

    public string LevelColor => Level switch
    {
        LogLevel.Error => "#f87171",
        LogLevel.Warning => "#fbbf24",
        LogLevel.Debug => "#94a3b8",
        _ => "#e2e8f0"
    };
}

public sealed class UnifiedLogService
{
    private const int MaxEntries = 2000;
    private static readonly object _sync = new();
    private static UnifiedLogService? _instance;

    public ObservableCollection<LogEntry> Entries { get; } = new();
    public event Action? EntriesChanged;

    public UnifiedLogService()
    {
        _instance = this;
        LoadTail(PluginLog.FilePath, 200);
    }

    public static void PublishFromPluginLog(string rawMessage)
    {
        _instance?.AddRaw(rawMessage);
    }

    public void Add(LogSource source, LogLevel level, string message)
    {
        var entry = new LogEntry(
            DateTime.Now.ToString("HH:mm:ss.fff"),
            source,
            level,
            message);
        AppendEntry(entry);
    }

    public void AddRaw(string rawMessage)
    {
        if (string.IsNullOrWhiteSpace(rawMessage)) return;
        var source = DetectSource(rawMessage);
        var level = DetectLevel(rawMessage);
        AppendEntry(new LogEntry(DateTime.Now.ToString("HH:mm:ss.fff"), source, level, rawMessage.Trim()));
    }

    public void Clear()
    {
        void DoClear()
        {
            lock (_sync) { Entries.Clear(); }
            EntriesChanged?.Invoke();
        }
        var disp = Application.Current?.Dispatcher;
        if (disp is not null && !disp.CheckAccess()) disp.BeginInvoke(DoClear);
        else DoClear();
    }

    private void AppendEntry(LogEntry entry)
    {
        void DoAppend()
        {
            lock (_sync)
            {
                Entries.Add(entry);
                while (Entries.Count > MaxEntries)
                    Entries.RemoveAt(0);
            }
            EntriesChanged?.Invoke();
        }
        var disp = Application.Current?.Dispatcher;
        if (disp is not null && !disp.CheckAccess()) disp.BeginInvoke(DoAppend);
        else DoAppend();
    }

    private void LoadTail(string path, int maxLines)
    {
        try
        {
            if (!File.Exists(path)) return;
            var lines = File.ReadLines(path).TakeLast(maxLines);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string ts = DateTime.Now.ToString("HH:mm:ss.fff");
                string msg = line;
                if (line.StartsWith('[') && line.IndexOf(']') is int close && close > 1 && close < 20)
                {
                    ts = line[1..close];
                    msg = line[(close + 1)..].TrimStart();
                }
                Entries.Add(new LogEntry(ts, DetectSource(msg), DetectLevel(msg), msg));
            }
        }
        catch { }
    }

    private static LogSource DetectSource(string msg)
    {
        if (msg.Contains("IceBreaker", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("IPC", StringComparison.OrdinalIgnoreCase))
            return LogSource.IceBreaker;
        if (msg.Contains("Jack-in", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Millennium", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("CEF", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("Workshop", StringComparison.OrdinalIgnoreCase))
            return LogSource.JackIn;
        return LogSource.DataJackUI;
    }

    private static LogLevel DetectLevel(string msg)
    {
        if (msg.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("exception", StringComparison.OrdinalIgnoreCase))
            return LogLevel.Error;
        if (msg.Contains("warn", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            return LogLevel.Warning;
        if (msg.Contains("debug", StringComparison.OrdinalIgnoreCase))
            return LogLevel.Debug;
        return LogLevel.Info;
    }
}
