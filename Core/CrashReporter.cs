using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace KoraKagaz;

/// <summary>
/// Centralized crash-report writer and resilient user-facing error dialog for unhandled exceptions
/// (DispatcherUnhandledException, AppDomain.UnhandledException, TaskScheduler.UnobservedTaskException).
/// Writes diagnostic crash reports to %LocalAppData%\KoraKagaz\crashes (or portable .\Data\crashes)
/// without ever logging private document text.
/// </summary>
public static class CrashReporter
{
    private static readonly object FileSync = new();
    private static int _dialogOpen;

    public static string CrashDirectory => AppDataPaths.GetPath("crashes");

    internal static string? LastCrashReportPath { get; private set; }
    internal static int CrashReportCount { get; private set; }

    /// <summary>
    /// Optional test hook used by --self-test to verify the non-test crash dialog path
    /// without blocking on a modal ShowDialog().
    /// </summary>
    internal static Action<string, Exception, string?>? DialogInterceptForTest { get; set; }

    public static string? WriteCrashReport(
        string source,
        Exception? exception,
        bool isTerminating = false,
        string? extraContext = null)
    {
        string safeSource = SanitizeFileToken(string.IsNullOrWhiteSpace(source) ? "Unknown" : source);
        string reportText = BuildCrashReportText(safeSource, exception, isTerminating, extraContext);

        try
        {
            AppLogger.Error(safeSource, $"Unhandled exception ({(isTerminating ? "terminating" : "recovered")}): {exception?.Message ?? "Unknown error"}", exception);
            AppLogger.Flush();
        }
        catch (Exception logEx)
        {
            Debug.WriteLine($"[CrashReporter] AppLogger write skipped during crash handling: {logEx.Message}");
        }

        string fileName = $"crash_{DateTime.Now:yyyyMMdd_HHmmss_fff}_pid{Environment.ProcessId}_{safeSource}.log";
        string? writtenPath = null;

        lock (FileSync)
        {
            writtenPath = TryWriteCrashFile(CrashDirectory, fileName, reportText)
                          ?? TryWriteCrashFile(Path.Combine(Path.GetTempPath(), "KoraKagaz_crashes"), fileName, reportText);
            if (writtenPath is not null)
            {
                LastCrashReportPath = writtenPath;
                CrashReportCount++;
            }
            PruneOldCrashReports();
        }

        return writtenPath;
    }

    public static string BuildCrashReportText(
        string source,
        Exception? exception,
        bool isTerminating = false,
        string? extraContext = null)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("=== KORAKAGAZ CRASH REPORT ===");
        sb.AppendLine($"Timestamp   : {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff zzz}");
        sb.AppendLine($"Version     : {AppUpdaterService.CurrentVersion}");
        sb.AppendLine($"PID         : {Environment.ProcessId}");
        sb.AppendLine($"OS          : {RuntimeInformation.OSDescription}");
        sb.AppendLine($"Runtime     : .NET {Environment.Version} ({RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine($"Source      : {source}");
        sb.AppendLine($"Terminating : {isTerminating}");
        if (!string.IsNullOrWhiteSpace(extraContext))
            sb.AppendLine($"Context     : {extraContext}");
        sb.AppendLine();

        if (exception is not null)
        {
            sb.AppendLine("--- Exception Details ---");
            sb.AppendLine(exception.ToString());
        }
        else
        {
            sb.AppendLine("--- Exception Details ---");
            sb.AppendLine("(No managed Exception object available)");
        }

        try
        {
            List<AuditLogEntry> tail = AppLogger.GetSnapshot();
            if (tail.Count > 0)
            {
                int start = Math.Max(0, tail.Count - 35);
                sb.AppendLine();
                sb.AppendLine($"--- Recent Audit Trail (last {tail.Count - start} entries) ---");
                for (int i = start; i < tail.Count; i++)
                    sb.AppendLine(tail[i].FormattedLine);
            }
        }
        catch (Exception tailEx)
        {
            sb.AppendLine($"(Audit trail unavailable: {tailEx.Message})");
        }

        return LogPrivacy.Clean(sb.ToString());
    }

    public static void ShowFriendlyCrashDialog(string source, Exception exception, string? crashFilePath)
    {
        if (Interlocked.CompareExchange(ref _dialogOpen, 1, 0) != 0)
            return;

        try
        {
            var intercept = DialogInterceptForTest;
            if (intercept is not null)
            {
                intercept(source, exception, crashFilePath);
                return;
            }

            string details = BuildCopyableDetails(source, exception, crashFilePath);
            var dialog = new CrashReportDialog(source, exception.Message, crashFilePath, details);

            Window? owner = null;
            try
            {
                if (Application.Current is not null)
                {
                    foreach (Window w in Application.Current.Windows)
                    {
                        if (w.IsVisible && w.IsLoaded)
                        {
                            owner = w;
                            break;
                        }
                    }
                }
            }
            catch (Exception ownerEx)
            {
                Debug.WriteLine($"[CrashReporter] Owner window lookup skipped: {ownerEx.Message}");
            }

            if (owner is not null && !ReferenceEquals(owner, dialog))
                dialog.Owner = owner;

            dialog.ShowDialog();
        }
        catch (Exception dlgEx)
        {
            AppLogger.Error("CrashReporter", "Friendly crash dialog failed; falling back to MessageBox", dlgEx);
            try
            {
                string logHint = string.IsNullOrWhiteSpace(crashFilePath) ? string.Empty : $"\n\nCrash log: {crashFilePath}";
                MessageBox.Show(
                    $"An unexpected error occurred in KoraKagaz:\n\n{exception.Message}{logHint}",
                    "KoraKagaz Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch (Exception mbEx)
            {
                Debug.WriteLine($"[CrashReporter] Fallback MessageBox failed: {mbEx.Message}");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _dialogOpen, 0);
        }
    }

    public static string BuildCopyableDetails(string source, Exception exception, string? crashFilePath)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine($"KoraKagaz v{AppUpdaterService.CurrentVersion} | .NET {Environment.Version} | {RuntimeInformation.OSDescription}");
        sb.AppendLine($"Source: {source}");
        if (!string.IsNullOrWhiteSpace(crashFilePath))
            sb.AppendLine($"Crash Log: {crashFilePath}");
        sb.AppendLine();
        sb.AppendLine(exception.ToString());
        return LogPrivacy.Clean(sb.ToString());
    }

    public static void OpenCrashFolder()
    {
        try
        {
            Directory.CreateDirectory(CrashDirectory);
            Outside.Start(new ProcessStartInfo
            {
                FileName = CrashDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error("CrashReporter", "Failed to open crash directory", ex);
        }
    }

    private static string? TryWriteCrashFile(string directory, string fileName, string content)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string fullPath = Path.Combine(directory, fileName);
            using (var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                sw.Write(content);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }
            return fullPath;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CrashReporter] Failed writing crash file in '{directory}': {ex.Message}");
            return null;
        }
    }

    private static void PruneOldCrashReports()
    {
        try
        {
            if (!Directory.Exists(CrashDirectory)) return;
            DateTime cutoff = DateTime.Now.AddDays(-30);
            foreach (string file in Directory.GetFiles(CrashDirectory, "crash_*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                        SafeFile.TryDelete(file, "CrashReporter");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CrashReporter] Skipped pruning '{file}': {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CrashReporter] PruneOldCrashReports skipped: {ex.Message}");
        }
    }

    private static string SanitizeFileToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
                sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "Crash";
    }
}

/// <summary>
/// Self-contained, theme-independent crash recovery dialog with one-click Copy Details and Open Crash Folder.
/// Deliberately avoids dynamic resource lookups that could fail if the crash occurred in XAML/theming.
/// </summary>
internal sealed class CrashReportDialog : Window
{
    private readonly string _copyableDetails;
    private readonly Button _copyButton;

    public string CopyableDetails => _copyableDetails;
    public Button CopyDetailsButton => _copyButton;

    public CrashReportDialog(string source, string summaryMessage, string? crashFilePath, string copyableDetails)
    {
        _copyableDetails = copyableDetails;

        Title = "KoraKagaz — Unexpected Error";
        Width = 620;
        Height = 430;
        MinWidth = 480;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.CanResize;
        Background = new SolidColorBrush(Color.FromRgb(250, 249, 246));
        Foreground = new SolidColorBrush(Color.FromRgb(28, 25, 23));
        FontFamily = new FontFamily("Segoe UI");

        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new TextBlock
        {
            Text = "Something went wrong, but KoraKagaz stayed open.",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(153, 27, 27)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        string subtitleText = string.IsNullOrWhiteSpace(crashFilePath)
            ? $"The last action encountered an error ({source}): {summaryMessage}\nYour saved PDFs on disk were not modified. You can copy the technical details below and continue working."
            : $"The last action encountered an error ({source}): {summaryMessage}\nYour saved PDFs on disk were not modified. A crash log was saved to:\n{crashFilePath}";

        var subtitle = new TextBlock
        {
            Text = subtitleText,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(68, 64, 60)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(subtitle, 1);
        root.Children.Add(subtitle);

        var detailsBox = new TextBox
        {
            Text = _copyableDetails,
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Color.FromRgb(245, 244, 240)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(214, 211, 209)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 14)
        };
        Grid.SetRow(detailsBox, 2);
        root.Children.Add(detailsBox);

        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _copyButton = new Button
        {
            Content = "Copy Details",
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 8, 0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        _copyButton.Click += (_, _) => CopyDetailsToClipboard();
        Grid.SetColumn(_copyButton, 0);
        footer.Children.Add(_copyButton);

        var openFolderBtn = new Button
        {
            Content = "Open Crash Folder",
            Padding = new Thickness(14, 7, 14, 7),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        openFolderBtn.Click += (_, _) => CrashReporter.OpenCrashFolder();
        Grid.SetColumn(openFolderBtn, 1);
        footer.Children.Add(openFolderBtn);

        var continueBtn = new Button
        {
            Content = "Continue",
            IsDefault = true,
            IsCancel = true,
            Padding = new Thickness(20, 7, 20, 7),
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(Color.FromRgb(185, 28, 28)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        continueBtn.Click += (_, _) => Close();
        Grid.SetColumn(continueBtn, 3);
        footer.Children.Add(continueBtn);

        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;
    }

    public bool CopyDetailsToClipboard()
    {
        try
        {
            Outside.Copy(_copyableDetails);
            _copyButton.Content = "Copied!";
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("CrashReporter", $"Clipboard copy failed: {ex.Message}");
            return false;
        }
    }
}
