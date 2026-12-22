using System.IO;
using System.Windows;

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

    private void OnStartup(object sender, StartupEventArgs e)
    {
        RegisterCrimsonSelectionHandlers();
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
                if (target.WindowState == WindowState.Minimized) target.WindowState = WindowState.Normal;
                target.Activate();
                return;
            }

            if (openInNewWindow)
            {
                foreach (string p in pdfs)
                {
                    MainWindow? emptyWin = Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsVisible && w.ActiveTabIndex < 0);
                    MainWindow win = emptyWin ?? new MainWindow(restoreWindowState: false);
                    if (!win.IsVisible) win.Show();
                    if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
                    win.Activate();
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
            if (singleTarget.WindowState == WindowState.Minimized)
                singleTarget.WindowState = WindowState.Normal;
            singleTarget.Activate();
            if (!singleTarget.Topmost)
            {
                singleTarget.Topmost = true;
                singleTarget.Topmost = false;
            }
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
                bool ok = depRep.Items.Any(i => i.Id == "pdfium" && i.Status == DependencyStatusKind.Ready)
                       && depRep.Items.Any(i => i.Id == "tesseract_ocr" && i.Status == DependencyStatusKind.Ready);
                Console.WriteLine(ok ? "PASS: KoraKagaz v2.1.0 smoke-test OK." : $"FAIL: {depRep.Summary}");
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
