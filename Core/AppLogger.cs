using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace KoraKagaz;

public enum AuditLevel { Info, Action, Warn, Error }

public sealed record AuditLogEntry(
    DateTime Timestamp,
    AuditLevel Level,
    string Category,
    string Message,
    string? Details = null)
{
    public string FormattedLine
    {
        get
        {
            string baseLine = $"[{WindowsDateTime.FormatTimeWithSeconds(Timestamp)}] [{Level.ToString().ToUpperInvariant(),-6}] [{Category}] {Message}";
            return string.IsNullOrWhiteSpace(Details) ? baseLine : $"{baseLine}\n    {Details.Replace("\r\n", "\n").Replace("\n", "\n    ")}";
        }
    }
}

public static class AppLogger
{
    private const int MaxMemoryEntries = 1000;
    private static readonly object Sync = new();
    private static readonly List<AuditLogEntry> Entries = [];
    private static string? _logFilePath;
    private static string? _logFileDateStamp;
    private static bool _usingTempFallback;
    private static volatile bool _initialized;

    public static event Action<AuditLogEntry>? EntryAdded;

    public static string LogDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoraKagaz", "logs");

    public static string CurrentLogFile
    {
        get
        {
            EnsureInitialized();
            return _logFilePath!;
        }
    }

    public static void Initialize()
    {
        lock (Sync)
        {
            if (_initialized) return;
            string stamp = DateTime.Now.ToString("yyyyMMdd");
            _logFileDateStamp = stamp;
            try
            {
                Directory.CreateDirectory(LogDirectory);
                _logFilePath = Path.Combine(LogDirectory, $"korakagaz_{stamp}.log");
                _usingTempFallback = false;
                CleanupOldLogs();
            }
            catch
            {
                _usingTempFallback = true;
                _logFilePath = Path.Combine(Path.GetTempPath(), $"korakagaz_{stamp}.log");
            }
            _initialized = true;
        }

        Info("App", $"KoraKagaz started | OS={RuntimeInformation.OSDescription} | .NET={Environment.Version} | Arch={RuntimeInformation.ProcessArchitecture}");
    }

    private static void EnsureInitialized()
    {
        if (!_initialized) Initialize();
    }

    public static void Info(string category, string message, string? details = null)
        => Write(AuditLevel.Info, category, message, details);

    public static void Action(string category, string message, string? details = null)
        => Write(AuditLevel.Action, category, message, details);

    public static void Warn(string category, string message, string? details = null)
        => Write(AuditLevel.Warn, category, message, details);

    public static void Error(string category, string message, Exception? ex = null)
        => Write(AuditLevel.Error, category, message, ex?.ToString());

    public static void Write(AuditLevel level, string category, string message, string? details = null)
    {
        EnsureInitialized();
        var entry = new AuditLogEntry(DateTime.Now, level, category, message, details);
        lock (Sync)
        {
            Entries.Add(entry);
            if (Entries.Count > MaxMemoryEntries)
                Entries.RemoveAt(0);

            string todayStamp = entry.Timestamp.ToString("yyyyMMdd");
            if (!string.Equals(_logFileDateStamp, todayStamp, StringComparison.Ordinal))
            {
                _logFileDateStamp = todayStamp;
                string baseDir = _usingTempFallback ? Path.GetTempPath() : LogDirectory;
                _logFilePath = Path.Combine(baseDir, $"korakagaz_{todayStamp}.log");
            }

            try
            {
                if (_logFilePath is not null)
                    File.AppendAllText(_logFilePath, entry.FormattedLine + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Never allow logging I/O failure to crash the app.
            }
        }

        Action<AuditLogEntry>? handlers = EntryAdded;
        if (handlers is not null)
        {
            foreach (Delegate d in handlers.GetInvocationList())
            {
                try { ((Action<AuditLogEntry>)d)(entry); }
                catch { /* Isolate throwing log UI listeners so other subscribers still receive entries */ }
            }
        }
    }

    public static List<AuditLogEntry> GetSnapshot()
    {
        lock (Sync)
        {
            return [.. Entries];
        }
    }

    public static void ClearMemory()
    {
        lock (Sync)
        {
            Entries.Clear();
        }
    }

    public static string BuildAuditReport(int maxEntries = 200)
    {
        List<AuditLogEntry> snap = GetSnapshot();
        int skip = Math.Max(0, snap.Count - maxEntries);

        var sb = new StringBuilder();
        sb.AppendLine("=== KORAKAGAZ AUDIT & DIAGNOSTIC REPORT ===");
        sb.AppendLine($"Generated : {WindowsDateTime.FormatDateTimeWithSeconds(DateTime.Now)}");
        sb.AppendLine($"OS        : {RuntimeInformation.OSDescription}");
        sb.AppendLine($"Runtime   : .NET {Environment.Version} ({RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine($"Log File  : {CurrentLogFile}");
        sb.AppendLine($"Entries   : {snap.Count} (showing last {snap.Count - skip})");
        sb.AppendLine("==========================================");
        for (int i = skip; i < snap.Count; i++)
            sb.AppendLine(snap[i].FormattedLine);
        return sb.ToString();
    }

    public static void OpenLogFolder()
    {
        EnsureInitialized();
        try
        {
            Directory.CreateDirectory(LogDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = LogDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Error("App", "Failed to open log directory", ex);
        }
    }

    private static void CleanupOldLogs()
    {
        try
        {
            DateTime cutoff = DateTime.Now.AddDays(-7);
            foreach (string file in Directory.GetFiles(LogDirectory, "korakagaz_*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                        File.Delete(file);
                }
                catch { /* Skip locked log file and continue cleaning older logs */ }
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[AppLogger] CleanupOldLogs skipped: {ex.Message}"); }
    }
}
