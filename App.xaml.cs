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
    internal static volatile bool SimulateNonTestDispatcherModeForTest = false;

    private static void RegisterCrimsonSelectionHandlers()
    {
        // Letting go of the mouse counts only where it was pressed. A double-click in a file dialog closes it at the second press, and
        // the release then falls on whatever lies behind: the drop area opened the next dialog, a recent file was opened unasked.
        Window? pressedIn = null;
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler((s, e) =>
        {
            if (e.ChangedButton == MouseButton.Left) pressedIn = s as Window;
        }), handledEventsToo: true);
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseUpEvent, new MouseButtonEventHandler((s, e) =>
        {
            if (e.ChangedButton != MouseButton.Left) return;
            if (!ReferenceEquals(pressedIn, s)) e.Handled = true;
            pressedIn = null;
        }), handledEventsToo: true);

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
        // Rows that a smaller window pushed out of sight keep their old width, and a list is as wide as its widest row:
        // the right end of the visible rows would be cut off
        EventManager.RegisterClassHandler(typeof(System.Windows.Controls.ListBox), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((s, e) =>
        {
            if (e.NewSize.Width >= e.PreviousSize.Width || !ReferenceEquals(s, e.OriginalSource)) return;
            if (RowsOf((DependencyObject)s) is not { Orientation: Orientation.Vertical } rows || VirtualizingPanel.GetScrollUnit((DependencyObject)s) != ScrollUnit.Pixel) return;
            if (ScrollViewer.GetHorizontalScrollBarVisibility((DependencyObject)s) != ScrollBarVisibility.Disabled) return;
            foreach (UIElement row in rows.Children)
                if (row.DesiredSize.Width > rows.ActualWidth) row.Measure(new Size(rows.ActualWidth, double.PositiveInfinity));
            rows.InvalidateArrange();
        }));

        static VirtualizingStackPanel? RowsOf(DependencyObject x)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(x); i++)
            {
                DependencyObject part = VisualTreeHelper.GetChild(x, i);
                if ((part as VirtualizingStackPanel ?? RowsOf(part)) is { } rows) return rows;
            }
            return null;
        }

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
#if INCLUDE_QA_TOOLS
        MethodTrace.StartIfWanted();
#endif
        WindowsDateTime.Initialize();
        AppLogger.Initialize();
        _ = Task.Run(() => { UndoSpillStore.PurgeStaleSessions(); TempCopies.DeleteLeftovers(); });
        bool isSelfTest = e.Args.Contains("--self-test", StringComparer.OrdinalIgnoreCase);
        bool isTortureTest = e.Args.Contains("--torture-test", StringComparer.OrdinalIgnoreCase);
        bool isSmokeTest = e.Args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase);
        bool isMcpServer = e.Args.Contains("--mcp-server", StringComparer.OrdinalIgnoreCase)
            || e.Args.Contains("--mcp-stdio", StringComparer.OrdinalIgnoreCase); // written into settings files by versions up to 2.3.0
        bool isCaptureUi = e.Args.Contains("--capture-ui", StringComparer.OrdinalIgnoreCase);
        bool isUxSpeed = e.Args.Contains("--ux-speed", StringComparer.OrdinalIgnoreCase);
        bool isBenchCompress = e.Args.Contains("--bench-compress", StringComparer.OrdinalIgnoreCase);
        bool isQaKillSaveWorker = e.Args.Contains("--qa-kill-save-worker", StringComparer.OrdinalIgnoreCase);
        bool isQaEditWorker = e.Args.Contains("--qa-edit-worker", StringComparer.OrdinalIgnoreCase);
        bool isSoakTest = e.Args.Contains("--soak-test", StringComparer.OrdinalIgnoreCase);
        bool isBenchOcr = e.Args.Contains("--bench-ocr", StringComparer.OrdinalIgnoreCase);
        bool isRunOps = e.Args.Contains("--run-ops", StringComparer.OrdinalIgnoreCase);
        bool forceNewWindow = e.Args.Contains("--new-window", StringComparer.OrdinalIgnoreCase);

        DispatcherUnhandledException += (_, exArgs) =>
        {
            bool failFastForTest = (isSelfTest || isTortureTest || isQaKillSaveWorker || isQaEditWorker || isSoakTest || isRunOps) && !SimulateNonTestDispatcherModeForTest;
            string? crashLogPath = CrashReporter.WriteCrashReport("Dispatcher", exArgs.Exception, isTerminating: failFastForTest);
            if (failFastForTest)
            {
                Console.Error.WriteLine("UNHANDLED UI ERROR: " + exArgs.Exception);
                Shutdown(1);
            }
            else
            {
                CrashReporter.ShowFriendlyCrashDialog("Dispatcher", exArgs.Exception, crashLogPath);
            }
            exArgs.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, domArgs) =>
        {
            Exception? ex = domArgs.ExceptionObject as Exception;
            string? extra = ex is null ? $"Non-CLS exception object: {domArgs.ExceptionObject}" : null;
            CrashReporter.WriteCrashReport("AppDomain", ex, isTerminating: domArgs.IsTerminating, extraContext: extra);
            AppLogger.Flush();
        };

        TaskScheduler.UnobservedTaskException += (_, taskArgs) =>
        {
            CrashReporter.WriteCrashReport("TaskScheduler", taskArgs.Exception, isTerminating: false);
            taskArgs.SetObserved();
        };

        var pipeQueue = new System.Collections.Concurrent.ConcurrentQueue<List<string>>();
        int uiReadyForPipe = 0;

        void HandleIncomingPaths(List<string> paths)
        {
            var pdfs = paths.Where(p => File.Exists(p) && p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).ToList();
            List<string> others = [.. paths.Where(p => !pdfs.Contains(p))];
            bool openInNewWindow = KoraKagaz.MainWindow.OpenEachPdfInNewWindow;

            if (pdfs.Count == 0)
            {
                MainWindow? target = Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsActive)
                                     ?? Windows.OfType<MainWindow>().FirstOrDefault();
                if (target is null) { target = new MainWindow(); target.Show(); }
                SingleInstanceBus.BringWindowToForeground(target);
                target.SayNotOpened(others);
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
                Windows.OfType<MainWindow>().LastOrDefault()?.SayNotOpened(others);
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
            if (pdfs.Count == 1)
            {
                try { singleTarget.OpenPdfFile(pdfs[0]); }
                catch (Exception openEx) { AppLogger.Error("Open", $"Failed to open incoming PDF '{Path.GetFileName(pdfs[0])}'", openEx); }
            }
            else
            {
                _ = singleTarget.OpenPdfFilesAsync(pdfs);
            }
            singleTarget.SayNotOpened(others);
        }

        var pendingBatchPaths = new List<string>();
        var ipcBatchTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(95) };
        ipcBatchTimer.Tick += (_, _) =>
        {
            ipcBatchTimer.Stop();
            if (pendingBatchPaths.Count == 0) return;
            var batch = new List<string>(pendingBatchPaths);
            pendingBatchPaths.Clear();
            HandleIncomingPaths(batch);
        };

        try
        {
            if (!isSelfTest && !isTortureTest && !isQaKillSaveWorker && !isQaEditWorker && !isSmokeTest && !isCaptureUi && !isUxSpeed && !isBenchCompress && !isBenchOcr && !isRunOps && !isMcpServer && !forceNewWindow)
            {
                _singleInstance = new SingleInstanceBus();
                if (_singleInstance.CanForwardToPrimary && SingleInstanceBus.TryForwardArgsToRunningInstance(e.Args))
                {
                    Shutdown(0);
                    return;
                }
                // Coalesce multi-file Explorer bursts (10+ PDFs launched at once) into a single batched OpenPdfFilesAsync pass
                void DrainPipeQueueOnUi()
                {
                    bool added = false;
                    while (pipeQueue.TryDequeue(out var batch))
                    {
                        if (batch.Count == 0)
                        {
                            HandleIncomingPaths(batch);
                            continue;
                        }
                        pendingBatchPaths.AddRange(batch);
                        added = true;
                    }
                    if (added)
                    {
                        ipcBatchTimer.Stop();
                        ipcBatchTimer.Start();
                    }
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
                Shutdown(ok ? 0 : 1);
                return;
            }

#if INCLUDE_QA_TOOLS
            if (isSelfTest)
            {
                int code = SelfTest.Run(e.Args);
                Shutdown(code);
                return;
            }

            if (isTortureTest)
            {
                int code = TortureSuite.RunCli();
                Shutdown(code);
                return;
            }

            if (isSoakTest)
            {
                int iters = 500;
                int sIdx = Array.FindIndex(e.Args, a => a.Equals("--soak-test", StringComparison.OrdinalIgnoreCase));
                if (sIdx >= 0 && sIdx + 1 < e.Args.Length && int.TryParse(e.Args[sIdx + 1], out int parsed) && parsed > 0) iters = parsed;
                int code = SelfTest.RunNativeSoakTest(iters);
                Shutdown(code);
                return;
            }

            if (isQaKillSaveWorker)
            {
                int idx = Array.FindIndex(e.Args, a => a.Equals("--qa-kill-save-worker", StringComparison.OrdinalIgnoreCase));
                string targetPath = idx >= 0 && idx + 1 < e.Args.Length ? e.Args[idx + 1] : string.Empty;
                string readySignalPath = idx >= 0 && idx + 2 < e.Args.Length ? e.Args[idx + 2] : string.Empty;
                int code = SelfTest.RunKillSaveWorker(targetPath, readySignalPath);
                Shutdown(code);
                return;
            }

            if (isQaEditWorker)
            {
                int idx = Array.FindIndex(e.Args, a => a.Equals("--qa-edit-worker", StringComparison.OrdinalIgnoreCase));
                int code = idx + 2 < e.Args.Length ? SelfTest.RunEditWorker(e.Args[idx + 1], e.Args[idx + 2]) : 2;
                Shutdown(code);
                return;
            }

            if (isBenchCompress)
            {
                string outDir = Path.Combine(Path.GetTempPath(), "kk_bench");
                Directory.CreateDirectory(outDir);
                foreach (string file in e.Args.Where(a => !a.StartsWith("--") && File.Exists(a)))
                {
                    byte[] raw = File.ReadAllBytes(file);
                    string name = Path.GetFileNameWithoutExtension(file);
                    var prof = PdfStreamDeduplicator.AnalyzeProfileFromBytes(raw, null);
                    var swL = System.Diagnostics.Stopwatch.StartNew();
                    var resL = PdfOperations.CompressLossless(raw, null);
                    swL.Stop();
                    var swB = System.Diagnostics.Stopwatch.StartNew();
                    var resB = PdfOperations.CompressSmart(raw, null, 150, 72);
                    swB.Stop();
                    var swS = System.Diagnostics.Stopwatch.StartNew();
                    var resS = PdfOperations.CompressSmart(raw, null, 110, 60);
                    swS.Stop();
                    SafeFile.WritePdfBytes(Path.Combine(outDir, name + "_lossless.pdf"), resL.Bytes);
                    SafeFile.WritePdfBytes(Path.Combine(outDir, name + "_balanced.pdf"), resB.Bytes);
                    SafeFile.WritePdfBytes(Path.Combine(outDir, name + "_smallest.pdf"), resS.Bytes);
                    Console.WriteLine(
                        $"{Path.GetFileName(file)} | {raw.LongLength / 1024.0:F1} KB | Profile={prof.Kind} ({prof.Label}) | " +
                        $"Lossless={resL.CompressedBytes / 1024.0:F1} KB ({swL.ElapsedMilliseconds}ms) | " +
                        $"Balanced={resB.CompressedBytes / 1024.0:F1} KB ({swB.ElapsedMilliseconds}ms) | " +
                        $"Smallest={resS.CompressedBytes / 1024.0:F1} KB ({swS.ElapsedMilliseconds}ms)");
                }
                Shutdown(0);
                return;
            }

            if (isBenchOcr)
            {
                _ = RunBenchOcrAndExitAsync(e.Args);
                return;
            }

            if (isRunOps)
            {
                _ = RunOpsAndExitAsync(e.Args);
                return;
            }

            if (isUxSpeed)
            {
                _ = RunUxSpeedAndExitAsync(e.Args);
                return;
            }

            if (isCaptureUi)
            {
                string? targetPdf = e.Args.FirstOrDefault(a => !a.StartsWith("--") && File.Exists(a));
                _ = RunCaptureAndExitAsync(targetPdf);
                return;
            }
#else
            if (isSelfTest || isTortureTest || isCaptureUi || isUxSpeed || isBenchCompress || isBenchOcr || isQaKillSaveWorker || isQaEditWorker || isSoakTest || isRunOps)
            {
                Console.Error.WriteLine("QA tools are stripped from production binaries. Use --smoke-test or build with -p:IncludeQaTools=true.");
                Shutdown(2);
                return;
            }
#endif

            List<string> startupPaths = SingleInstanceBus.PathsIn(e.Args);
            var main = new MainWindow { StartsWithFiles = startupPaths.Count > 0 };
            MainWindow = main;
            main.Show();

            if (startupPaths.Count > 0)
                HandleIncomingPaths(startupPaths);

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
                MessageBox.Show($"KoraKagaz could not start. {ex.Plain()}\n\nRestart the computer and try again. If that does not help, install KoraKagaz again: your settings stay.\n\nDetails: {AppLogger.CurrentLogFile}", "KoraKagaz", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

#if INCLUDE_QA_TOOLS
    /// <summary>--bench-ocr --out DIR [--lang TAG] [--pages N] file.pdf... : runs the real OCR pipeline on up to N evenly spaced pages per file; writes DIR/&lt;file&gt;__p&lt;page&gt;.txt for external scoring.</summary>
    private async Task RunUxSpeedAndExitAsync(string[] args)
    {
        int code = 1;
        try { code = await UxSpeed.RunAsync(args); }
        catch (Exception ex) { Console.Error.WriteLine("UX SPEED FAIL: " + ex); }
        finally { Shutdown(code); }
    }

    private async Task RunBenchOcrAndExitAsync(string[] args)
    {
        int code = 0;
        try
        {
            string Opt(string k, string d) { int i = Array.FindIndex(args, a => a.Equals(k, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : d; }
            string outDir = Opt("--out", Path.Combine(Path.GetTempPath(), "kk_ocr"));
            string? lang = Opt("--lang", ""); if (lang.Length == 0) lang = null;
            if (lang?.StartsWith("ppocr:", StringComparison.OrdinalIgnoreCase) == false || Environment.GetEnvironmentVariable("KK_OLD_OCR") == "1") PdfOcrService.UsePpOcr = false;
            if (int.TryParse(Environment.GetEnvironmentVariable("KK_FIND_SIDE"), out int findSide)) PpOcrEngine.FindSide = findSide;
            if (int.TryParse(Environment.GetEnvironmentVariable("KK_SHORTEST_STRIP"), out int strip)) PpOcrEngine.ShortestStrip = strip;
            if (int.TryParse(Environment.GetEnvironmentVariable("KK_SMALL_LINE"), out int small)) PpOcrEngine.SmallLine = small;
            if (int.TryParse(Environment.GetEnvironmentVariable("KK_MARGIN"), out int margin)) PpOcrEngine.Margin = margin;
            if (int.TryParse(Environment.GetEnvironmentVariable("KK_RENDER"), out int side)) PpOcrEngine.RenderSide = side;
            if (float.TryParse(Environment.GetEnvironmentVariable("KK_MIN_SCORE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float least)) PpOcrEngine.MinLineScore = least;
            int cap = int.TryParse(Opt("--pages", "3"), out int c) ? c : 3;
            Directory.CreateDirectory(outDir);
            var files = args.Where(a => !a.StartsWith("--") && File.Exists(a) && a.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (string file in files)
            {
                try
                {
                    byte[] bytes = File.ReadAllBytes(file);
                    int n;
                    using (var eng = PdfEngine.OpenBytes(bytes, "b.pdf", "b.pdf", null)) n = eng.PageCount;
                    var pages = new List<int>();
                    if (n <= cap) pages.AddRange(Enumerable.Range(0, n));
                    else for (int k = 0; k < cap; k++) pages.Add((int)((long)k * (n - 1) / Math.Max(1, cap - 1)));
                    foreach (int p in pages.Distinct())
                    {
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        if (Environment.GetEnvironmentVariable("KK_WORDS") == "1")
                        {
                            using var eng = PdfEngine.OpenBytes(bytes, "b.pdf", "b.pdf", null);
                            OcrPageResult page = await Task.Run(() => PdfOcrService.RecognizePageAsync(eng, p, lang));
                            OcrNumberCheck.UnsureBelow = 0;
                            var reasons = OcrNumberCheck.Check(page).ToDictionary(d => (object)d.Word, d => d.Reason, ReferenceEqualityComparer.Instance);
                            SafeFile.WriteText(Path.Combine(outDir, $"{Path.GetFileNameWithoutExtension(file)}__p{p + 1}.tsv"), string.Join("\n", page.Words.Select(w =>
                                $"{w.Text}\t{w.Confidence.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)}\t{reasons.GetValueOrDefault(w)}")), new System.Text.UTF8Encoding(false));
                            Console.WriteLine($"OK {Path.GetFileNameWithoutExtension(file)} p{p + 1} {page.Words.Count} chars {sw.ElapsedMilliseconds}ms");
                            continue;
                        }
                        string text = await Task.Run(() => PdfOcrService.ExtractOcrTextAsync(bytes, null, new[] { p }, lang));
                        int nl = text.IndexOf('\n');
                        if (text.StartsWith("--- Page") && nl >= 0) text = text[(nl + 1)..];
                        string stem = Path.GetFileNameWithoutExtension(file);
                        SafeFile.WriteText(Path.Combine(outDir, $"{stem}__p{p + 1}.txt"), text, new System.Text.UTF8Encoding(false));
                        Console.WriteLine($"OK {stem} p{p + 1} {text.Length} chars {sw.ElapsedMilliseconds}ms h={PpOcrEngine.LastLineHeight:F1}");
                    }
                }
                catch (Exception ex)
                {
                    code = 1;
                    AppLogger.Error("BenchOcr", file, ex);
                    Console.WriteLine($"FAIL {Path.GetFileName(file)}: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) { code = 1; Console.WriteLine("BENCH FAIL: " + ex); }
        finally { Shutdown(code); }
    }

    private async Task RunOpsAndExitAsync(string[] args)
    {
        int code = 3;
        try { code = await OpRunner.RunCliAsync(args); }
        catch (Exception ex) { Console.Error.WriteLine("RUN-OPS FAIL: " + ex); }
        finally { Shutdown(code); }
    }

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
            Shutdown(code);
        }
    }
#endif

    private void OnExit(object sender, ExitEventArgs e)
    {
        AppLogger.Info("App", $"KoraKagaz exiting (ExitCode={e.ApplicationExitCode})");
        WindowsDateTime.Shutdown();
        UndoSpillStore.Shutdown();
        TempCopies.DeleteOwn();
        _singleInstance?.Dispose();
        _singleInstance = null;
        // PDFium stays loaded. OCR, compression or the AI connector may still be reading a page on another thread, and
        // unloading it under them ends the app with a crash. Windows frees the memory when the process ends.
        AppLogger.Flush();
    }
}
