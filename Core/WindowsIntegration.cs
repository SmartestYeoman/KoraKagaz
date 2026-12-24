using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using TextBlock = System.Windows.Controls.TextBlock;

namespace KoraKagaz;

/// <summary>Formats all user-facing dates and times using the live Windows Regional Date &amp; Time settings.</summary>
public static class WindowsDateTime
{
    private static int _initialized;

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
            SystemEvents.UserPreferenceChanged += (_, args) =>
            {
                if (args.Category == UserPreferenceCategory.Locale)
                    CultureInfo.CurrentCulture.ClearCachedData();
            };
        }
        catch (Exception ex) { AppLogger.Warn("Locale", "SystemEvents locale listener skipped", ex.Message); }
    }

    public static string FormatDate(DateTime dt) => dt.ToString("d", CultureInfo.CurrentCulture);
    public static string FormatDateTime(DateTime dt) => dt.ToString("g", CultureInfo.CurrentCulture);
    public static string FormatDateTimeWithSeconds(DateTime dt) => dt.ToString("G", CultureInfo.CurrentCulture);
    public static string FormatTimeWithSeconds(DateTime dt) => dt.ToString("T", CultureInfo.CurrentCulture);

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
    private const string MutexName = @"Local\KoraKagaz_SingleInstance_v1";
    private const string PipeName = "KoraKagaz_OpenFilePipe_v1";
    private const int AsfwAny = -1;
    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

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
                if (IsIconic(hwnd))
                    ShowWindow(hwnd, SwRestore);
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

    public static bool TryForwardArgsToRunningInstance(string[] args, int timeoutMs = 6000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            int remaining = (int)Math.Max(250, Math.Min(1500, timeoutMs - sw.ElapsedMilliseconds));
            try
            {
                GrantForegroundToRunningInstance();
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(remaining);
                using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
                var pdfs = new List<string>();
                foreach (string a in args)
                {
                    if (pdfs.Count >= MaxPathsPerRequest) break;
                    if (string.IsNullOrWhiteSpace(a) || a.StartsWith("--", StringComparison.Ordinal)) continue;
                    try { pdfs.Add(Path.GetFullPath(a)); }
                    catch (Exception ex) { AppLogger.Warn("IPC", $"Skipped malformed CLI path '{a}'", ex.Message); }
                }
                if (pdfs.Count == 0)
                {
                    writer.WriteLine("__ACTIVATE__");
                }
                else
                {
                    foreach (string p in pdfs)
                        writer.WriteLine(p);
                }
                return true;
            }
            catch
            {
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
                        PipeName, PipeDirection.In, MaxConcurrentClients,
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
                                readCts.CancelAfter(TimeSpan.FromSeconds(3));
                                List<string>? paths = await ReadBoundedPipePayloadAsync(connected, readCts.Token).ConfigureAwait(false);
                                if (paths is not null)
                                    onPathsReceived(paths);
                            }
                        }
                        catch (OperationCanceledException) { }
                        catch (ObjectDisposedException) { }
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
                    try { await Task.Delay(120, ct).ConfigureAwait(false); } catch { break; }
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

    public static bool IsRegisteredForCurrentUser()
    {
        try
        {
            using RegistryKey? k = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ProgId}\shell\open\command");
            string? val = k?.GetValue(null) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch { return false; }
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

        SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
        AppLogger.Action("Shell", $"Registered per-user 'Open with KoraKagaz' -> {exe}");
    }

    public static void UnregisterCurrentUser()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{ProgId}", throwOnMissingSubKey: false); } catch (Exception ex) { AppLogger.Warn("Shell", "Registry ProgId cleanup fallback", ex.Message); }
        try { Registry.CurrentUser.DeleteSubKeyTree(AppExeKey, throwOnMissingSubKey: false); } catch (Exception ex) { AppLogger.Warn("Shell", "Registry AppExeKey cleanup fallback", ex.Message); }
        try
        {
            using RegistryKey? openWith = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.pdf\OpenWithProgids", writable: true);
            openWith?.DeleteValue(ProgId, throwOnMissingValue: false);
        }
        catch (Exception ex) { AppLogger.Warn("Shell", "Registry OpenWithProgids cleanup fallback", ex.Message); }

        SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
        AppLogger.Action("Shell", "Unregistered per-user 'Open with KoraKagaz' shell association");
    }

    public static void OpenWindowsDefaultAppsSettings()
    {
        Process.Start(new ProcessStartInfo { FileName = "ms-settings:defaultapps", UseShellExecute = true });
    }
}

public sealed class WindowsIntegrationDialog : FluentWindow
{
    private readonly TextBlock _statusText;
    private readonly Border _statusBadge;
    private readonly Button _registerBtn;
    private readonly Button _unregisterBtn;

    public WindowsIntegrationDialog()
    {
        Grid body = DialogChrome.CreateShell(this, "Windows Shell & Default PDF Integration", 560);
        var stack = new StackPanel();

        stack.Children.Add(new TextBlock
        {
            Text = "Register KoraKagaz in Windows Explorer (per-user, zero Admin rights required) so double-clicking PDFs opens them directly as new tabs in your active KoraKagaz window.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.84,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 14)
        };
        card.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

        var cardStack = new StackPanel();
        var topRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        _statusBadge = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        _statusText = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        topRow.Children.Add(_statusBadge);
        topRow.Children.Add(_statusText);
        cardStack.Children.Add(topRow);

        cardStack.Children.Add(new TextBlock
        {
            Text = $"Executable: {WindowsShellRegistrar.GetCurrentExecutablePath()}",
            FontSize = 11.5,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        });
        cardStack.Children.Add(new TextBlock
        {
            Text = "Single-Instance Tab Forwarding: Active  •  Multi-Window Tab Detach & Re-attach: Active",
            FontSize = 11.5,
            Opacity = 0.78
        });
        card.Child = cardStack;
        stack.Children.Add(card);

        var actionsRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        _registerBtn = new Button { Content = "Register 'Open with KoraKagaz'", Padding = new Thickness(12, 6, 12, 6), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 6) };
        _unregisterBtn = new Button { Content = "Remove Registration", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 6) };
        var defAppsBtn = new Button { Content = "Windows Default Apps...", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 0, 6) };
        actionsRow.Children.Add(_registerBtn);
        actionsRow.Children.Add(_unregisterBtn);
        actionsRow.Children.Add(defAppsBtn);
        stack.Children.Add(actionsRow);

        var closeBtn = new Button { Content = "Close", IsDefault = true, IsCancel = true, Padding = new Thickness(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Right };
        stack.Children.Add(closeBtn);
        body.Children.Add(stack);

        _registerBtn.Click += (_, _) =>
        {
            try { WindowsShellRegistrar.RegisterCurrentUser(); RefreshStatus(); }
            catch (Exception ex) { MessageBox.Show(this, $"Registration failed: {ex.Message}", "Windows Integration", MessageBoxButton.OK, MessageBoxImage.Error); }
        };
        _unregisterBtn.Click += (_, _) =>
        {
            try { WindowsShellRegistrar.UnregisterCurrentUser(); RefreshStatus(); }
            catch (Exception ex) { MessageBox.Show(this, $"Unregister failed: {ex.Message}", "Windows Integration", MessageBoxButton.OK, MessageBoxImage.Error); }
        };
        defAppsBtn.Click += (_, _) =>
        {
            try { WindowsShellRegistrar.OpenWindowsDefaultAppsSettings(); }
            catch (Exception ex) { MessageBox.Show(this, $"Could not open Settings: {ex.Message}", "Default Apps", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };

        RefreshStatus();
    }

    private void RefreshStatus()
    {
        bool reg = WindowsShellRegistrar.IsRegisteredForCurrentUser();
        _statusText.Text = reg ? "Registered in Windows Explorer (Current User)" : "Not yet registered in Windows Explorer";
        _statusBadge.Background = new SolidColorBrush(reg ? Color.FromRgb(34, 197, 94) : Color.FromRgb(148, 163, 184));
        _unregisterBtn.IsEnabled = reg;
    }
}
