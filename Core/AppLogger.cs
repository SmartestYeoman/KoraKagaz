using System.Collections.Concurrent;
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
            string baseLine = $"[{Timestamp:HH:mm:ss.fff}] [{Level.ToString().ToUpperInvariant(),-6}] [{Category}] {Message}";
            return string.IsNullOrWhiteSpace(Details) ? baseLine : $"{baseLine}\n    {Details.Replace("\r\n", "\n").Replace("\n", "\n    ")}";
        }
    }
}

public static class AppLogger
{
    private const int MaxMemoryEntries = 4000;
    private static readonly object Sync = new();
    private static readonly object DiskSync = new();
    private static readonly List<AuditLogEntry> Entries = [];
    private static readonly ConcurrentQueue<(string DateStamp, string Line)> PendingDiskLines = new();
    private static readonly AutoResetEvent FlushSignal = new(false);

    private static string? _logFilePath;
    private static string? _sessionLogFilePath;
    private static string? _logFileDateStamp;
    private static bool _usingTempFallback;
    private static volatile bool _initialized;
    private static Thread? _writerThread;

    public static string LogDirectory => AppDataPaths.GetPath("logs");
    public static string SessionLogDirectory => Path.Combine(LogDirectory, "sessions");

    public static string CurrentLogFile
    {
        get
        {
            EnsureInitialized();
            return _logFilePath!;
        }
    }

    public static string CurrentSessionLogFile
    {
        get
        {
            EnsureInitialized();
            return _sessionLogFilePath ?? _logFilePath!;
        }
    }

    public static void Initialize()
    {
        lock (Sync)
        {
            if (_initialized) return;
            DateTime now = DateTime.Now;
            string stamp = now.ToString("yyyyMMdd");
            string sessionStamp = now.ToString("yyyyMMdd_HHmmss");
            int pid = Environment.ProcessId;
            _logFileDateStamp = stamp;
            try
            {
                Directory.CreateDirectory(LogDirectory);
                Directory.CreateDirectory(SessionLogDirectory);
                _logFilePath = Path.Combine(LogDirectory, $"korakagaz_{stamp}.log");
                _sessionLogFilePath = Path.Combine(SessionLogDirectory, $"session_{sessionStamp}_pid{pid}.log");
                _usingTempFallback = false;
                CleanupOldLogs();
            }
            catch
            {
                // The logger itself cannot log: fall back to the temp folder.
                _usingTempFallback = true;
                _logFilePath = Path.Combine(Path.GetTempPath(), $"korakagaz_{stamp}.log");
                _sessionLogFilePath = Path.Combine(Path.GetTempPath(), $"korakagaz_session_{sessionStamp}_pid{pid}.log");
            }
            _initialized = true;

            _writerThread = new Thread(DiskWriterLoop)
            {
                Name = "KoraKagaz.LogWriter",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            _writerThread.Start();
        }

        Info("App", $"KoraKagaz v{AppUpdaterService.CurrentVersion} started | PID={Environment.ProcessId} | OS={RuntimeInformation.OSDescription} | .NET={Environment.Version} | Arch={RuntimeInformation.ProcessArchitecture} | SessionLog={Path.GetFileName(CurrentSessionLogFile)}");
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
        string formatted = entry.FormattedLine;
        string todayStamp = entry.Timestamp.ToString("yyyyMMdd");

        lock (Sync)
        {
            Entries.Add(entry);
            if (Entries.Count > MaxMemoryEntries)
                Entries.RemoveAt(0);
        }

        PendingDiskLines.Enqueue((todayStamp, formatted));
        FlushSignal.Set();

        if (level == AuditLevel.Error)
            Flush();
    }

    public static void Flush()
    {
        if (!_initialized) return;
        DrainPendingToDisk();
    }

    private static void DiskWriterLoop()
    {
        while (true)
        {
            try
            {
                FlushSignal.WaitOne(250);
                DrainPendingToDisk();
            }
            catch
            {
                // Never allow background log flush to crash the app.
            }
        }
    }

    private static void DrainPendingToDisk()
    {
        if (PendingDiskLines.IsEmpty) return;

        lock (DiskSync)
        {
            if (PendingDiskLines.IsEmpty) return;

            var dailyBatches = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
            var sessionBatch = new StringBuilder();

            while (PendingDiskLines.TryDequeue(out var item))
            {
                if (!dailyBatches.TryGetValue(item.DateStamp, out StringBuilder? sb))
                {
                    sb = new StringBuilder();
                    dailyBatches[item.DateStamp] = sb;
                }
                string line = LogPrivacy.Clean(item.Line);
                sb.AppendLine(line);
                sessionBatch.AppendLine(line);
            }

            foreach (var kv in dailyBatches)
            {
                if (!string.Equals(_logFileDateStamp, kv.Key, StringComparison.Ordinal))
                {
                    _logFileDateStamp = kv.Key;
                    string baseDir = _usingTempFallback ? Path.GetTempPath() : LogDirectory;
                    _logFilePath = Path.Combine(baseDir, $"korakagaz_{kv.Key}.log");
                }
                try
                {
                    if (_logFilePath is not null)
                        File.AppendAllText(_logFilePath, kv.Value.ToString(), Encoding.UTF8);
                }
                catch { /* Ignore transient disk locks */ }
            }

            try
            {
                if (_sessionLogFilePath is not null && sessionBatch.Length > 0)
                    File.AppendAllText(_sessionLogFilePath, sessionBatch.ToString(), Encoding.UTF8);
            }
            catch { /* Ignore transient disk locks */ }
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
        sb.AppendLine($"Generated   : {WindowsDateTime.FormatDateTimeWithSeconds(DateTime.Now)}");
        sb.AppendLine($"OS          : {RuntimeInformation.OSDescription}");
        sb.AppendLine($"Runtime     : .NET {Environment.Version} ({RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine($"Daily Log   : {CurrentLogFile}");
        sb.AppendLine($"Session Log : {CurrentSessionLogFile}");
        sb.AppendLine($"Entries     : {snap.Count} (showing last {snap.Count - skip})");
        sb.AppendLine("===========================================");
        for (int i = skip; i < snap.Count; i++)
            sb.AppendLine(snap[i].FormattedLine);
        return LogPrivacy.Clean(sb.ToString());
    }

    public static void OpenLogFolder()
    {
        EnsureInitialized();
        Flush();
        try
        {
            Directory.CreateDirectory(LogDirectory);
            Outside.Start(new ProcessStartInfo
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
            DateTime cutoff = DateTime.Now.AddDays(-14);
            foreach (string file in Directory.GetFiles(LogDirectory, "korakagaz_*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                        File.Delete(file);
                }
                catch { /* Skip locked log file */ }
            }
            if (Directory.Exists(SessionLogDirectory))
            {
                foreach (string file in Directory.GetFiles(SessionLogDirectory, "session_*.log"))
                {
                    try
                    {
                        if (File.GetLastWriteTime(file) < cutoff)
                            File.Delete(file);
                    }
                    catch { /* Skip locked session log */ }
                }
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[AppLogger] CleanupOldLogs skipped: {ex.Message}"); }
    }
}
