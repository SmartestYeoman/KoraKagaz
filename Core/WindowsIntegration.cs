using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Markup;
using Microsoft.Win32;

namespace KoraKagaz;

/// <summary>Formats all user-facing dates and times using the live Windows Regional Date &amp; Time settings.</summary>
public static class WindowsDateTime
{
    private static int _initialized;
    private static UserPreferenceChangedEventHandler? _localeHandler;

    public static void Initialize()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0) return;
        try
        {
            CultureInfo.CurrentCulture.ClearCachedData();
            // Override WPF's default en-US FrameworkElement.Language so native controls honor Windows locale too.
            FrameworkElement.LanguageProperty.OverrideMetadata(
                typeof(FrameworkElement),
                new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag)));
        }
        catch (Exception ex) { AppLogger.Warn("Locale", "WPF default language metadata override skipped", ex.Message); }

        try
        {
            _localeHandler = (_, args) =>
            {
                if (args.Category == UserPreferenceCategory.Locale)
                    CultureInfo.CurrentCulture.ClearCachedData();
            };
            SystemEvents.UserPreferenceChanged += _localeHandler;
        }
        catch (Exception ex) { AppLogger.Warn("Locale", "SystemEvents locale listener skipped", ex.Message); }
    }

    public static void Shutdown()
    {
        UserPreferenceChangedEventHandler? handler = Interlocked.Exchange(ref _localeHandler, null);
        if (handler is null) return;
        try { SystemEvents.UserPreferenceChanged -= handler; }
        catch (Exception ex) { AppLogger.Warn("Locale", "SystemEvents locale listener detach failed", ex.Message); }
    }

    public static string FormatDate(DateTime dt) => dt.ToString("d", CultureInfo.CurrentCulture);
    public static string FormatDateTime(DateTime dt) => dt.ToString("g", CultureInfo.CurrentCulture);
    public static string FormatDateTimeWithSeconds(DateTime dt) => dt.ToString("G", CultureInfo.CurrentCulture);

    public static string FormatStampDateTime(DateTimeOffset dt)
    {
        TimeSpan off = dt.Offset;
        string sign = off < TimeSpan.Zero ? "-" : "+";
        TimeSpan abs = off.Duration();
        return $"{dt.DateTime.ToString("G", CultureInfo.CurrentCulture)} {sign}{abs.Hours:D2}'{abs.Minutes:D2}'";
    }
}

public sealed class SingleInstanceBus : IDisposable
{
    // A copy with a data folder of its own (KORAKAGAZ_DATA_DIR) is an app of its own: it must not take files from the installed one, or hand them to it.
    private static readonly string s_own = Environment.GetEnvironmentVariable("KORAKAGAZ_DATA_DIR") is { Length: > 0 } dir
        ? "_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(dir.Trim().ToUpperInvariant())))[..12] : "";
    private static readonly string MutexName = @"Local\KoraKagaz_SingleInstance_v1" + s_own;
    private static readonly string PipeName = "KoraKagaz_OpenFilePipe_v1" + s_own;
    private const int AsfwAny = -1;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    /// <summary>
    /// Grants Win32 foreground activation permission from this secondary launcher process (which holds Explorer's
    /// foreground token) to the running primary KoraKagaz process before sending paths over IPC.
    /// </summary>
    internal static void GrantForegroundToRunningInstance()
    {
        try
        {
            int myPid = Environment.ProcessId;
            string myName = Process.GetCurrentProcess().ProcessName;
            bool grantedSpecific = false;
            foreach (Process p in Process.GetProcessesByName(myName))
            {
                try
                {
                    if (p.Id != myPid)
                    {
                        AllowSetForegroundWindow(p.Id);
                        grantedSpecific = true;
                    }
                }
                catch (Exception) { /* Process may have exited concurrently */ }
                finally { p.Dispose(); }
            }
            if (!grantedSpecific)
                AllowSetForegroundWindow(AsfwAny);
        }
        catch (Exception)
        {
            try { AllowSetForegroundWindow(AsfwAny); } catch (Exception) { /* Best-effort Win32 foreground handoff */ }
        }
    }

    /// <summary>
    /// Cleanly restores and brings a KoraKagaz window to the foreground with real keyboard focus (no Topmost pulse hack
    /// that leaves keyboard focus trapped in File Explorer or triggers taskbar flashing).
    /// </summary>
    public static void BringWindowToForeground(Window? win)
    {
        if (win is null) return;
        try
        {
            if (win.WindowState == WindowState.Minimized)
                win.WindowState = WindowState.Normal;
            IntPtr hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetForegroundWindow(hwnd);
            }
            win.Activate();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Shell", "BringWindowToForeground fallback", ex.Message);
            try { win.Activate(); } catch (Exception) { /* Best-effort activation */ }
        }
    }
    private const int MaxConcurrentClients = 8;
    internal const int MaxPathsPerRequest = 64;
    private const string EndOfList = "__END__";
    private const byte Taken = 1;
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(20);
    internal const int MaxLineChars = 4096;
    internal const int MaxTotalChars = 65536;

    private Mutex? _mutex;
    private CancellationTokenSource? _cts;
    private SemaphoreSlim? _workerSlots;
    private readonly bool _mutexFailed;
    private bool _disposed;

    public bool IsPrimaryInstance { get; }
    public bool CanForwardToPrimary => !IsPrimaryInstance && !_mutexFailed;

    public SingleInstanceBus()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
            IsPrimaryInstance = createdNew;
        }
        catch (Exception ex)
        {
            // Degraded mode: do not claim primary ownership or start a competing pipe listener.
            _mutexFailed = true;
            IsPrimaryInstance = false;
            AppLogger.Warn("IPC", "Single-instance mutex unavailable; running without IPC listener", ex.Message);
        }
    }

    /// <summary>The files among the arguments, with their full path.</summary>
    internal static List<string> PathsIn(string[] args)
    {
        var paths = new List<string>();
        foreach (string a in args)
        {
            if (string.IsNullOrWhiteSpace(a) || a.StartsWith("--", StringComparison.Ordinal)) continue;
            try { paths.Add(Path.GetFullPath(a)); }
            catch (Exception ex) { AppLogger.Warn("IPC", $"Skipped malformed CLI path '{a}'", ex.Message); }
        }
        return paths;
    }

    /// <summary>Hands the files to the running app, as many at a time as it takes.</summary>
    public static bool TryForwardArgsToRunningInstance(string[] args, int timeoutMs = 6000)
    {
        List<string> paths = PathsIn(args);
        int sent = 0;
        do
        {
            int n = 0, chars = 0;
            while (sent + n < paths.Count && n < MaxPathsPerRequest && (n == 0 || chars + paths[sent + n].Length + 2 < MaxTotalChars)) chars += paths[sent + n++].Length + 2;
            if (!Send(paths.GetRange(sent, n), timeoutMs)) return false;
            sent += n;
        }
        while (sent < paths.Count);
        return true;
    }

    private static bool Send(List<string> pdfs, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            int remaining = (int)Math.Max(250, Math.Min(1500, timeoutMs - sw.ElapsedMilliseconds));
            try
            {
                GrantForegroundToRunningInstance();
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                client.Connect(remaining);
                using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
                if (pdfs.Count == 0)
                {
                    writer.WriteLine("__ACTIVATE__");
                }
                else
                {
                    foreach (string p in pdfs)
                        writer.WriteLine(p);
                }
                writer.WriteLine(EndOfList);
                // Only an answer shows that the files arrived: on a busy computer the running app may need a while. Without one they are sent again, or opened here.
                var answer = new byte[1];
                using var patience = new CancellationTokenSource(AnswerWithin);
                int got = Task.Run(async () => await client.ReadAsync(answer, patience.Token).ConfigureAwait(false)).GetAwaiter().GetResult();
                if (got == 1) return answer[0] == Taken;
            }
            catch
            {
                // Primary instance is still starting: retry until the timeout.
                if (sw.ElapsedMilliseconds >= timeoutMs) break;
                Thread.Sleep(80);
            }
        }
        return false;
    }

    /// <summary>Reads a bounded UTF-8 newline-delimited IPC payload; returns null on empty, malformed, or oversized input.</summary>
    internal static async Task<List<string>?> ReadBoundedPipePayloadAsync(Stream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 2048, leaveOpen: true);
        char[] buf = new char[2048];
        var sb = new StringBuilder(256);
        int totalChars = 0;

        while (true)
        {
            int n = await reader.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            totalChars += n;
            if (totalChars > MaxTotalChars) return null;
            sb.Append(buf, 0, n);
            if (sb.Length > EndOfList.Length && sb.ToString(Math.Max(0, sb.Length - EndOfList.Length - 3), Math.Min(sb.Length, EndOfList.Length + 3)).TrimEnd().EndsWith("\n" + EndOfList, StringComparison.Ordinal) && sb[^1] == '\n') break;
        }

        if (sb.Length == 0) return null;

        var paths = new List<string>();
        bool sawActivate = false;
        foreach (string rawLine in sb.ToString().Split('\n'))
        {
            string line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0) continue;
            if (line.Length > MaxLineChars) return null;
            if (line == "__ACTIVATE__") { sawActivate = true; continue; }
            if (line == EndOfList) break;
            if (paths.Count >= MaxPathsPerRequest) return null;
            paths.Add(line);
        }
        return (sawActivate || paths.Count > 0) ? paths : null;
    }

    public void StartListening(Action<List<string>> onPathsReceived)
    {
        if (!IsPrimaryInstance || _cts is not null) return;
        _cts = new CancellationTokenSource();
        _workerSlots = new SemaphoreSlim(MaxConcurrentClients, MaxConcurrentClients);
        CancellationToken ct = _cts.Token;
        SemaphoreSlim slots = _workerSlots;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                bool slotAcquired = false;
                try
                {
                    await slots.WaitAsync(ct).ConfigureAwait(false);
                    slotAcquired = true;
                    server = new NamedPipeServerStream(
                        PipeName, PipeDirection.InOut, MaxConcurrentClients,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                    // Hand connected client to a bounded worker and loop to accept the next Explorer burst instance
                    NamedPipeServerStream connected = server;
                    server = null;
                    slotAcquired = false;
                    // Pass CancellationToken.None so Dispose(connected) and slots.Release() are guaranteed to run even if ct cancels pre-start.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (connected)
                            {
                                if (ct.IsCancellationRequested) return;
                                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                readCts.CancelAfter(AnswerWithin);
                                List<string>? paths = await ReadBoundedPipePayloadAsync(connected, readCts.Token).ConfigureAwait(false);
                                if (paths is not null)
                                    onPathsReceived(paths);
                                try { await connected.WriteAsync(new[] { paths is null ? (byte)0 : Taken }, readCts.Token).ConfigureAwait(false); }
                                catch (IOException) { /* The other side did not wait for the answer */ }
                            }
                        }
                        catch (OperationCanceledException) { if (!ct.IsCancellationRequested) AppLogger.Warn("IPC", "Files from a second start did not arrive in time"); }
                        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
                        catch (Exception ex) { AppLogger.Warn("IPC", "Pipe client read failed", ex.Message); }
                        finally { try { slots.Release(); } catch (Exception) { /* Best-effort resource teardown */ } }
                    }, CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    server?.Dispose();
                    if (slotAcquired) { try { slots.Release(); } catch (Exception) { /* Best-effort resource teardown */ } }
                    break;
                }
                catch (Exception ex)
                {
                    server?.Dispose();
                    if (slotAcquired) { try { slots.Release(); } catch (Exception) { /* Best-effort resource teardown */ } }
                    AppLogger.Warn("IPC", "Pipe listener transient error", ex.Message);
                    try { await Task.Delay(120, ct).ConfigureAwait(false); } catch { /* Cancelled during back-off: the app is shutting down. */ break; }
                }
            }
        }, ct);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); _cts?.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
        try { _workerSlots?.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
        try
        {
            if (IsPrimaryInstance) _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch (Exception ex) { AppLogger.Warn("Shell", "Single-instance mutex cleanup fallback", ex.Message); }
    }
}

public static class WindowsShellRegistrar
{
    private const string ProgId = "KoraKagaz.Document";
    private const string AppExeKey = @"Software\Classes\Applications\KoraKagaz.exe";
    private const string CapabilitiesKey = @"Software\KoraKagaz\Capabilities";
    private const string RegisteredAppsKey = @"Software\RegisteredApplications";
    public const string PdfDocIconFileName = "KoraKagaz_Doc.ico";

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static string GetCurrentExecutablePath()
    {
        string? proc = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(proc) && File.Exists(proc)) return proc;
        return Path.Combine(AppContext.BaseDirectory, "KoraKagaz.exe");
    }

    public static string GetPdfDocumentIconValue(string? exePath = null)
    {
        string exe = string.IsNullOrWhiteSpace(exePath) ? GetCurrentExecutablePath() : exePath;
        string dir = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
        string docIcon = Path.Combine(dir, PdfDocIconFileName);
        if (File.Exists(docIcon)) return $"\"{docIcon}\",0";
        return $"\"{exe}\",0";
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(int flags, int what, string extension, string? verb, System.Text.StringBuilder? answer, ref uint length);

    /// <summary>The program for PDFs as Windows itself answers. The two registry keys behind it can disagree, so they are only read when Windows gives no answer.</summary>
    public static string? GetCurrentDefaultPdfProgId()
    {
        const int progId = 20;   // ASSOCSTR_PROGID
        uint length = 260;
        var answer = new System.Text.StringBuilder((int)length);
        if (AssocQueryStringW(0, progId, ".pdf", null, answer, ref length) == 0 && answer.Length > 0) return answer.ToString();
        try
        {
            using RegistryKey? latest = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoiceLatest\ProgId");
            if (latest?.GetValue("ProgId") is string latestProg && !string.IsNullOrWhiteSpace(latestProg))
                return latestProg;
        }
        catch { /* Key absent or protected on this Windows build: try the older UserChoice key. */ }
        try
        {
            using RegistryKey? uc = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoice");
            if (uc?.GetValue("ProgId") is string ucProg && !string.IsNullOrWhiteSpace(ucProg))
                return ucProg;
        }
        catch { /* Key absent or protected: report no known default handler. */ }
        return null;
    }

    public static bool IsDefaultPdfHandler()
    {
        string? prog = GetCurrentDefaultPdfProgId();
        return string.Equals(prog, ProgId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(prog, @"Applications\KoraKagaz.exe", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRegisteredForCurrentUser()
    {
        try
        {
            using RegistryKey? k = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ProgId}\shell\open\command");
            string? val = k?.GetValue(null) as string;
            using RegistryKey? regApp = Registry.CurrentUser.OpenSubKey(RegisteredAppsKey);
            string? cap = regApp?.GetValue("KoraKagaz") as string;
            return !string.IsNullOrWhiteSpace(val) && !string.IsNullOrWhiteSpace(cap);
        }
        catch { /* Registry unreadable: treat as not registered. */ return false; }
    }

    public static void RegisterCurrentUser()
    {
        string exe = GetCurrentExecutablePath();
        string cmd = $"\"{exe}\" \"%1\"";
        string pdfIcon = GetPdfDocumentIconValue(exe);

        using (RegistryKey prog = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}"))
        {
            prog.SetValue(null, "PDF Document (KoraKagaz)");
            using RegistryKey icon = prog.CreateSubKey("DefaultIcon");
            icon.SetValue(null, pdfIcon);
            using RegistryKey openCmd = prog.CreateSubKey(@"shell\open\command");
            openCmd.SetValue(null, cmd);
        }

        using (RegistryKey appKey = Registry.CurrentUser.CreateSubKey(AppExeKey))
        {
            appKey.SetValue("FriendlyAppName", "KoraKagaz");
            // Keeps Explorer PDF files on the dedicated document icon even when associated via Applications\KoraKagaz.exe
            using RegistryKey appIcon = appKey.CreateSubKey("DefaultIcon");
            appIcon.SetValue(null, pdfIcon);
            using RegistryKey openCmd = appKey.CreateSubKey(@"shell\open\command");
            openCmd.SetValue(null, cmd);
            using RegistryKey types = appKey.CreateSubKey("SupportedTypes");
            types.SetValue(".pdf", "");
        }

        using (RegistryKey openWith = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.pdf\OpenWithProgids"))
        {
            openWith.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.Binary);
        }

        // Windows 11 Default Apps Capabilities + RegisteredApplications (required for UserChoiceLatest binding)
        using (RegistryKey caps = Registry.CurrentUser.CreateSubKey(CapabilitiesKey))
        {
            caps.SetValue("ApplicationName", "KoraKagaz");
            caps.SetValue("ApplicationDescription", "Open-source, local-first native PDF studio for Windows");
            using RegistryKey assoc = caps.CreateSubKey("FileAssociations");
            assoc.SetValue(".pdf", ProgId);
        }
        using (RegistryKey regApps = Registry.CurrentUser.CreateSubKey(RegisteredAppsKey))
        {
            regApps.SetValue("KoraKagaz", CapabilitiesKey);
        }

        SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
        AppLogger.Action("Shell", $"Registered per-user 'Open with KoraKagaz' + Windows 11 Default Apps Capabilities -> {exe}");
    }

    public static void UnregisterCurrentUser()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{ProgId}", throwOnMissingSubKey: false); } catch (Exception ex) { AppLogger.Warn("Shell", "Registry ProgId cleanup fallback", ex.Message); }
        try { Registry.CurrentUser.DeleteSubKeyTree(AppExeKey, throwOnMissingSubKey: false); } catch (Exception ex) { AppLogger.Warn("Shell", "Registry AppExeKey cleanup fallback", ex.Message); }
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\KoraKagaz", throwOnMissingSubKey: false); } catch (Exception ex) { AppLogger.Warn("Shell", "Registry Capabilities cleanup fallback", ex.Message); }
        try
        {
            using RegistryKey? openWith = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.pdf\OpenWithProgids", writable: true);
            openWith?.DeleteValue(ProgId, throwOnMissingValue: false);
        }
        catch (Exception ex) { AppLogger.Warn("Shell", "Registry OpenWithProgids cleanup fallback", ex.Message); }
        try
        {
            using RegistryKey? regApps = Registry.CurrentUser.OpenSubKey(RegisteredAppsKey, writable: true);
            regApps?.DeleteValue("KoraKagaz", throwOnMissingValue: false);
        }
        catch (Exception ex) { AppLogger.Warn("Shell", "Registry RegisteredApplications cleanup fallback", ex.Message); }

        SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
        AppLogger.Action("Shell", "Unregistered per-user 'Open with KoraKagaz' shell association");
    }

    public static void OpenWindowsDefaultAppsSettings()
    {
        try
        {
            if (!IsRegisteredForCurrentUser())
                RegisterCurrentUser();
            Outside.Start(new ProcessStartInfo { FileName = "ms-settings:defaultapps?registeredAppUser=KoraKagaz", UseShellExecute = true });
        }
        catch
        {
            // Older Windows builds reject the per-app link: open the general page.
            Outside.Start(new ProcessStartInfo { FileName = "ms-settings:defaultapps", UseShellExecute = true });
        }
    }
}
