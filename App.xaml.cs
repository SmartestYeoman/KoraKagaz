using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace KoraKagaz;

public partial class App : Application
{
    private SingleInstanceBus? _singleInstance;
    private int _errorDialogOpen;

    private static void RegisterCrimsonSelectionHandlers()
    {
        EventManager.RegisterClassHandler(
            typeof(System.Windows.Controls.Primitives.TextBoxBase),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((s, _) =>
            {
                if (s is System.Windows.Controls.Primitives.TextBoxBase tb)
                {
                    tb.SetResourceReference(System.Windows.Controls.Primitives.TextBoxBase.SelectionBrushProperty, "KoraKagazAccentBrush");
                    tb.SelectionOpacity = 0.42;
                }
            }));
        EventManager.RegisterClassHandler(
            typeof(System.Windows.Controls.PasswordBox),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((s, _) =>
            {
                if (s is System.Windows.Controls.PasswordBox pb)
                {
                    pb.SetResourceReference(System.Windows.Controls.PasswordBox.SelectionBrushProperty, "KoraKagazAccentBrush");
                    pb.SelectionOpacity = 0.42;
                }
            }));
    }

    private static DependencyObject? GetParentObject(DependencyObject child)
        => child is Visual or Visual3D ? VisualTreeHelper.GetParent(child) : LogicalTreeHelper.GetParent(child);

    private static bool IsCustomWheelScroller(ScrollViewer sv)
        => sv.Name is "PageScroller" or "TabsScroller" or "HomePanel" or "ToolsSidebarScroll";

    private static bool IsPixelScrollable(ScrollViewer sv)
    {
        if (!sv.CanContentScroll) return true;
        if (sv.TemplatedParent is DependencyObject tp)
            return VirtualizingPanel.GetScrollUnit(tp) == ScrollUnit.Pixel;
        return false;
    }

    private static bool CanScrollInDirection(ScrollViewer sv, int delta, bool horizontal)
    {
        if (horizontal)
        {
            if (sv.ScrollableWidth <= 0.5) return false;
            return delta > 0 ? sv.HorizontalOffset > 0.5 : sv.HorizontalOffset < sv.ScrollableWidth - 0.5;
        }
        if (sv.ScrollableHeight <= 0.5) return false;
        return delta > 0 ? sv.VerticalOffset > 0.5 : sv.VerticalOffset < sv.ScrollableHeight - 0.5;
    }

    /// <summary>
    /// Ensures every dialog, sidebar, list, and grid ScrollViewer uses smooth proportional pixel scrolling
    /// instead of WPF's default unscaled wheel jumps (which cause precision touchpads to fly top-to-bottom)
    /// or StackPanel card-at-a-time logical jumps.
    /// </summary>
    private static void RegisterSmoothScrollHandlers()
    {
        EventManager.RegisterClassHandler(
            typeof(ScrollViewer),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((s, _) =>
            {
                if (s is ScrollViewer sv &&
                    sv.TemplatedParent is null &&
                    sv.CanContentScroll &&
                    !IsCustomWheelScroller(sv))
                {
                    sv.CanContentScroll = false;
                }
            }));

        EventManager.RegisterClassHandler(
            typeof(ScrollViewer),
            UIElement.PreviewMouseWheelEvent,
            new MouseWheelEventHandler((s, e) =>
            {
                if (e.Handled || e.Delta == 0) return;
                if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control) return;
                if (s is not ScrollViewer sv || IsCustomWheelScroller(sv)) return;
                if (!IsPixelScrollable(sv)) return;

                bool shiftHeld = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

                // Tunneling priority: yield if a closer nested ScrollViewer can handle this wheel tick
                DependencyObject? cursor = e.OriginalSource as DependencyObject;
                while (cursor is not null && !ReferenceEquals(cursor, sv))
                {
                    if (cursor is ScrollViewer inner)
                    {
                        if (IsCustomWheelScroller(inner) || !IsPixelScrollable(inner))
                            return;
                        bool innerHoriz = shiftHeld || (inner.ScrollableHeight <= 0.5 && inner.ScrollableWidth > 0.5);
                        if (CanScrollInDirection(inner, e.Delta, innerHoriz))
                            return;
                    }
                    cursor = GetParentObject(cursor);
                }

                bool scrollHoriz = shiftHeld || (sv.ScrollableHeight <= 0.5 && sv.ScrollableWidth > 0.5);
                if (!CanScrollInDirection(sv, e.Delta, scrollHoriz)) return;

                e.Handled = true;
                double step = -e.Delta * 0.35; // ~42 DIP per discrete notch; silky 1:1 on Precision Touchpads
                if (scrollHoriz)
                {
                    double nextX = Math.Clamp(sv.HorizontalOffset + step, 0.0, sv.ScrollableWidth);
                    sv.ScrollToHorizontalOffset(nextX);
                }
                else
                {
                    double nextY = Math.Clamp(sv.VerticalOffset + step, 0.0, sv.ScrollableHeight);
                    sv.ScrollToVerticalOffset(nextY);
                }
            }));
    }

    private void OnStartup(object sender, StartupEventArgs e)
    {
        RegisterCrimsonSelectionHandlers();
        RegisterSmoothScrollHandlers();
        WindowsDateTime.Initialize();
        AppLogger.Initialize();
        bool isSelfTest = e.Args.Contains("--self-test", StringComparer.OrdinalIgnoreCase);
        bool isTortureTest = e.Args.Contains("--torture-test", StringComparer.OrdinalIgnoreCase);
        bool isSmokeTest = e.Args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase);
        bool isMcpServer = e.Args.Contains("--mcp-server", StringComparer.OrdinalIgnoreCase);
        bool isCaptureUi = e.Args.Contains("--capture-ui", StringComparer.OrdinalIgnoreCase);
        bool forceNewWindow = e.Args.Contains("--new-window", StringComparer.OrdinalIgnoreCase);

        DispatcherUnhandledException += (_, exArgs) =>
        {
            AppLogger.Error("Dispatcher", "Unhandled UI exception", exArgs.Exception);
            if (isSelfTest || isTortureTest)
            {
                Console.Error.WriteLine("UNHANDLED UI ERROR: " + exArgs.Exception);
                Shutdown(1);
            }
            else if (Interlocked.CompareExchange(ref _errorDialogOpen, 1, 0) == 0)
            {
                // Re-entrancy guard: a modal box pumps the dispatcher, so a repeating failure (e.g. a timer tick)
                // would otherwise stack dialogs endlessly. Repeats while one is open are logged only.
                try
                {
                    MessageBox.Show(
                        $"An unexpected error occurred (logged to Audit Log):\n\n{exArgs.Exception.Message}",
                        "KoraKagaz Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
                finally
                {
                    Interlocked.Exchange(ref _errorDialogOpen, 0);
                }
            }
            exArgs.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, domArgs) =>
        {
            if (domArgs.ExceptionObject is Exception ex)
                AppLogger.Error("AppDomain", "Fatal unhandled exception", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, taskArgs) =>
        {
            AppLogger.Error("TaskScheduler", "Unobserved background task exception", taskArgs.Exception);
            taskArgs.SetObserved();
        };

        var pipeQueue = new System.Collections.Concurrent.ConcurrentQueue<List<string>>();
        int uiReadyForPipe = 0;

        void HandleIncomingPaths(List<string> paths)
        {
            var pdfs = paths.Where(p => File.Exists(p) && p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).ToList();
            bool openInNewWindow = KoraKagaz.MainWindow.OpenEachPdfInNewWindow;

            if (pdfs.Count == 0)
            {
                MainWindow? target = Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsActive)
                                     ?? Windows.OfType<MainWindow>().FirstOrDefault();
                if (target is null) { target = new MainWindow(); target.Show(); }
                SingleInstanceBus.BringWindowToForeground(target);
                return;
            }

            if (openInNewWindow)
            {
                foreach (string p in pdfs)
                {
                    MainWindow? emptyWin = Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsVisible && w.ActiveTabIndex < 0);
                    MainWindow win = emptyWin ?? new MainWindow(restoreWindowState: false);
                    if (!win.IsVisible) win.Show();
                    SingleInstanceBus.BringWindowToForeground(win);
                    try { win.OpenPdfFile(p); }
                    catch (Exception openEx) { AppLogger.Error("Open", $"Failed to open incoming PDF '{Path.GetFileName(p)}'", openEx); }
                }
                return;
            }

            MainWindow? singleTarget = Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsActive)
                                       ?? Windows.OfType<MainWindow>().FirstOrDefault();
            if (singleTarget is null)
            {
                singleTarget = new MainWindow();
                singleTarget.Show();
            }
            SingleInstanceBus.BringWindowToForeground(singleTarget);
            foreach (string p in pdfs)
            {
                try { singleTarget.OpenPdfFile(p); }
                catch (Exception openEx) { AppLogger.Error("Open", $"Failed to open incoming PDF '{Path.GetFileName(p)}'", openEx); }
            }
        }

        try
        {
            if (!isSelfTest && !isTortureTest && !isSmokeTest && !isCaptureUi && !forceNewWindow)
            {
                _singleInstance = new SingleInstanceBus();
                if (_singleInstance.CanForwardToPrimary && SingleInstanceBus.TryForwardArgsToRunningInstance(e.Args))
                {
                    Shutdown(0);
                    return;
                }
                // Enqueue first, then schedule UI drain once ready -> guarantees strict FIFO order with zero race or shutdown deadlock
                void DrainPipeQueueOnUi()
                {
                    while (pipeQueue.TryDequeue(out var batch))
                        HandleIncomingPaths(batch);
                }

                _singleInstance.StartListening(paths =>
                {
                    pipeQueue.Enqueue(paths);
                    if (Volatile.Read(ref uiReadyForPipe) == 1 && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                        _ = Dispatcher.BeginInvoke(DrainPipeQueueOnUi);
                });
            }

            PdfiumLifetime.Initialize();
            AppLogger.Info("PDFium", "PDFium native library initialized");

            if (isMcpServer)
            {
                int mcpCode = KoraKagazMcpServer.RunStdioCli(e.Args);
                PdfiumLifetime.Shutdown();
                Shutdown(mcpCode);
                return;
            }

            if (isSmokeTest)
            {
                var depRep = DependencyUpdaterService.InspectLocal();
                bool qpdfSelfOk = QpdfNativeOptimizer.VerifyNativeSelfTest(out string qpdfDetail);
                bool ok = depRep.Items.Any(i => i.Id == "pdfium" && i.Status == DependencyStatusKind.Ready)
                       && depRep.Items.Any(i => i.Id == "qpdf" && i.Status == DependencyStatusKind.Ready)
                       && depRep.Items.Any(i => i.Id == "tesseract_ocr" && i.Status == DependencyStatusKind.Ready)
                       && qpdfSelfOk;
                Console.WriteLine(ok
                    ? $"PASS: KoraKagaz v{AppUpdaterService.CurrentVersion} smoke-test OK ({qpdfDetail})."
                    : $"FAIL: {depRep.Summary} | QPDF: {qpdfDetail}");
                PdfiumLifetime.Shutdown();
                Shutdown(ok ? 0 : 1);
                return;
            }

#if INCLUDE_QA_TOOLS
            if (isSelfTest)
            {
                int code = SelfTest.Run();
                PdfiumLifetime.Shutdown();
                Shutdown(code);
                return;
            }

            if (isTortureTest)
            {
                int code = TortureSuite.RunCli();
                PdfiumLifetime.Shutdown();
                Shutdown(code);
                return;
            }

            if (isCaptureUi)
            {
                string? targetPdf = e.Args.FirstOrDefault(a => !a.StartsWith("--") && File.Exists(a));
                _ = RunCaptureAndExitAsync(targetPdf);
                return;
            }
#else
            if (isSelfTest || isTortureTest || isCaptureUi)
            {
                Console.Error.WriteLine("QA tools are stripped from production binaries. Use --smoke-test or build with -p:IncludeQaTools=true.");
                PdfiumLifetime.Shutdown();
                Shutdown(2);
                return;
            }
#endif

            var main = new MainWindow();
            MainWindow = main;
            main.Show();

            var startupPdfs = e.Args.Where(a => File.Exists(a) && a.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).ToList();
            if (startupPdfs.Count > 0)
                HandleIncomingPaths(startupPdfs);

            Interlocked.Exchange(ref uiReadyForPipe, 1);
            while (pipeQueue.TryDequeue(out var queued))
                HandleIncomingPaths(queued);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Startup", "Application startup failed", ex);
            if (isSelfTest || isTortureTest)
                Console.Error.WriteLine("STARTUP FAIL: " + ex);
            else
                MessageBox.Show(ex.ToString(), "KoraKagaz Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

#if INCLUDE_QA_TOOLS
    private async Task RunCaptureAndExitAsync(string? targetPdf)
    {
        int code = 1;
        try
        {
            code = await UiAuditCapture.RunCliCaptureAsync(targetPdf);
        }
        catch (Exception ex)
        {
            AppLogger.Error("AuditCapture", "CLI UI capture threw unhandled exception", ex);
            Console.Error.WriteLine("CAPTURE FAIL: " + ex);
            code = 1;
        }
        finally
        {
            PdfiumLifetime.Shutdown();
            Shutdown(code);
        }
    }
#endif

    private void OnExit(object sender, ExitEventArgs e)
    {
        AppLogger.Info("App", "KoraKagaz exiting");
        _singleInstance?.Dispose();
        _singleInstance = null;
        PdfiumLifetime.Shutdown();
    }
}
