using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

public enum BatchOperationKind
{
    CompressLossless,
    CompressBalanced150,
    AddWatermark,
    AddBatesFooter,
    DeskewNormalizeA4,
    OfflineOcr,
    AutoRedactPii,
    SanitizeMetadata,
    ConvertToPdfA2b
}

public sealed record BatchRunOptions(
    BatchOperationKind Operation,
    string WatermarkText = "CONFIDENTIAL",
    string BatesPrefix = "ANNEX-",
    RedactionProfile? RedactProfile = null);

public sealed record BatchItemResult(string InputPath, string? OutputPath, bool Succeeded, string Note);

public sealed record BatchRunSummary(int SucceededCount, int FailedCount, List<BatchItemResult> Items);

/// <summary>Headless multi-file PDF batch processor with per-file error isolation and cancellation.</summary>
public static class BatchProcessorService
{
    public static async Task<BatchRunSummary> RunBatchAsync(
        IReadOnlyList<string> inputPdfPaths,
        string outputFolder,
        BatchRunOptions options,
        IProgress<(int Done, int Total, string CurrentFile)>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputFolder);
        int total = inputPdfPaths.Count;
        var resultSlots = new BatchItemResult[total];
        var usedOutPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int ok = 0, fail = 0, done = 0;
        int batesCursor = 1;

        string AllocateUniqueOutPath(string srcPath, string fileSuffix)
        {
            string stem = Path.GetFileNameWithoutExtension(srcPath);
            lock (usedOutPaths)
            {
                string cand = Path.Combine(outputFolder, stem + fileSuffix + ".pdf");
                int n = 2;
                while (!usedOutPaths.Add(cand))
                    cand = Path.Combine(outputFolder, $"{stem}{fileSuffix}_{n++}.pdf");
                return cand;
            }
        }

        // Continuous Bates numbering must run strictly sequentially to preserve cross-file page numbering;
        // all other batch operations run with bounded parallelism while preserving exact output ordering.
        int maxWorkers = options.Operation == BatchOperationKind.AddBatesFooter || total <= 1
            ? 1
            : Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

        string suffix = options.Operation switch
        {
            BatchOperationKind.CompressLossless => "_compressed",
            BatchOperationKind.CompressBalanced150 => "_compressed150",
            BatchOperationKind.AddWatermark => "_watermarked",
            BatchOperationKind.AddBatesFooter => "_bates",
            BatchOperationKind.DeskewNormalizeA4 => "_a4clean",
            BatchOperationKind.OfflineOcr => "_ocr",
            BatchOperationKind.AutoRedactPii => "_redacted",
            BatchOperationKind.SanitizeMetadata => "_sanitized",
            BatchOperationKind.ConvertToPdfA2b => "_PDFA2b",
            _ => "_processed"
        };

        async Task ProcessIndexAsync(int idx)
        {
            ct.ThrowIfCancellationRequested();
            string src = inputPdfPaths[idx];
            string fileName = Path.GetFileName(src);
            progress?.Report((Volatile.Read(ref done), total, fileName));

            try
            {
                byte[] raw = await File.ReadAllBytesAsync(src, ct).ConfigureAwait(false);
                byte[] updated = options.Operation switch
                {
                    BatchOperationKind.CompressLossless => await Task.Run(() => PdfOperations.CompressLossless(raw, null).Bytes, ct).ConfigureAwait(false),
                    BatchOperationKind.CompressBalanced150 => await Task.Run(() => PdfOperations.CompressSmart(raw, null, 150, 72, ct).Bytes, ct).ConfigureAwait(false),
                    BatchOperationKind.AddWatermark => await Task.Run(() => PdfOperations.AddWatermark(raw, null, new WatermarkOptions(string.IsNullOrWhiteSpace(options.WatermarkText) ? "CONFIDENTIAL" : options.WatermarkText, [])), ct).ConfigureAwait(false),
                    BatchOperationKind.AddBatesFooter => await Task.Run(() =>
                    {
                        using var eng = PdfEngine.OpenBytes(raw, fileName, fileName);
                        int pgCount = eng.PageCount;
                        var hf = new HeaderFooterOptions("", "", "", "", "", "{bates}", [], BatesPrefix: string.IsNullOrWhiteSpace(options.BatesPrefix) ? "ANNEX-" : options.BatesPrefix, BatesStart: batesCursor, BatesDigits: 4);
                        byte[] stamped = PdfOperations.AddHeadersFootersOrBates(raw, null, hf);
                        batesCursor += pgCount;
                        return stamped;
                    }, ct).ConfigureAwait(false),
                    BatchOperationKind.DeskewNormalizeA4 => await Task.Run(() => PdfOperations.NormalizeAndDeskewPdf(raw, null, normalizeToA4: true, autoDeskewScans: true, enhanceScanContrast: false, ct: ct), ct).ConfigureAwait(false),
                    BatchOperationKind.OfflineOcr => await RunBatchOcrAsync(raw, fileName, ct).ConfigureAwait(false),
                    BatchOperationKind.AutoRedactPii => await RunBatchRedactAsync(raw, fileName, options.RedactProfile ?? RedactionProfileStore.BuiltInPresets[0], ct).ConfigureAwait(false) ?? [],
                    BatchOperationKind.SanitizeMetadata => await Task.Run(() => PdfOperations.SanitizeDocument(raw, null, stripMetadata: true, removeBookmarks: false, flattenAnnotations: false), ct).ConfigureAwait(false),
                    BatchOperationKind.ConvertToPdfA2b => await Task.Run(() => PdfArchivalService.ConvertToPdfA(raw, null, PdfAConformance.PdfA2b, flattenAnnotations: true, titleOverride: Path.GetFileNameWithoutExtension(src)), ct).ConfigureAwait(false),
                    _ => raw
                };

                if (options.Operation == BatchOperationKind.AutoRedactPii && updated.Length == 0)
                {
                    resultSlots[idx] = new BatchItemResult(src, null, false, "0 PII matches found — skipped (unchanged, not saved as _redacted)");
                    Interlocked.Increment(ref fail);
                    return;
                }

                string outPath = AllocateUniqueOutPath(src, suffix);
                PdfOperations.SaveAtomic(outPath, updated);
                Interlocked.Increment(ref ok);
                resultSlots[idx] = new BatchItemResult(src, outPath, true, $"{raw.Length / 1024} KB -> {updated.Length / 1024} KB");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Interlocked.Increment(ref fail);
                AppLogger.Error("Batch", $"Batch {options.Operation} failed on {fileName}", ex);
                resultSlots[idx] = new BatchItemResult(src, null, false, ex.Message);
            }
            finally
            {
                int completed = Interlocked.Increment(ref done);
                progress?.Report((completed, total, fileName));
            }
        }

        if (maxWorkers == 1)
        {
            for (int i = 0; i < total; i++)
                await ProcessIndexAsync(i).ConfigureAwait(false);
        }
        else
        {
            using var gate = new SemaphoreSlim(maxWorkers, maxWorkers);
            var tasks = new List<Task>(total);
            try
            {
                for (int i = 0; i < total; i++)
                {
                    int captured = i;
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    tasks.Add(Task.Run(async () =>
                    {
                        try { await ProcessIndexAsync(captured).ConfigureAwait(false); }
                        finally
                        {
                            try { gate.Release(); }
                            catch (ObjectDisposedException) { }
                        }
                    }, CancellationToken.None));
                }
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (tasks.Count > 0)
                {
                    try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { AppLogger.Warn("Batch", "Draining cancelled batch workers", ex.Message); }
                }
                throw;
            }
        }

        progress?.Report((total, total, "Completed"));
        AppLogger.Action("Batch", $"Completed {options.Operation}: {ok} succeeded, {fail} failed (workers={maxWorkers})");
        return new BatchRunSummary(ok, fail, resultSlots.ToList());
    }

    private static async Task<byte[]> RunBatchOcrAsync(byte[] raw, string fileName, CancellationToken ct)
    {
        int pgCount;
        using (var eng = PdfEngine.OpenBytes(raw, fileName, fileName))
            pgCount = eng.PageCount;
        List<int> all = Enumerable.Range(0, pgCount).ToList();
        var (pdfOut, _) = await PdfOcrService.MakeSearchablePdfAsync(raw, null, all, skipPagesWithExistingText: true, languageTag: PdfOcrService.DefaultLanguageTag, ct: ct).ConfigureAwait(false);
        return pdfOut;
    }

    private static async Task<byte[]?> RunBatchRedactAsync(byte[] raw, string fileName, RedactionProfile profile, CancellationToken ct)
    {
        using var eng = PdfEngine.OpenBytes(raw, fileName, fileName);
        var failedOcrPages = new List<int>();
        var (candidates, _) = await PdfRedaction.ScanForPiiAsync(eng, profile.ToPiiScanOptions(), ct: ct, failedOcrPages: failedOcrPages).ConfigureAwait(false);
        if (failedOcrPages.Count > 0)
            throw new InvalidOperationException($"OCR failed on page(s) {string.Join(", ", failedOcrPages)} — redaction aborted to prevent PII leak.");
        var selected = candidates.Where(c => c.Selected).ToList();
        var regions = selected.SelectMany(c => c.Rects.Select(r => new RedactionRegion(c.PageIndex, r, c.Category))).ToList();
        if (regions.Count == 0) return null;
        byte[] burned = await Task.Run(() =>
        {
            byte[] b = PdfRedaction.ApplyPermanentRedactions(raw, null, regions, ct: ct);
            try { return PdfOperations.SanitizeDocument(b, null, stripMetadata: true, removeBookmarks: true, flattenAnnotations: false); }
            catch (Exception ex) { AppLogger.Warn("Batch", "Post-redaction metadata sanitize fallback", ex.Message); return b; }
        }, ct).ConfigureAwait(false);
        var burnedTerms = selected.Where(c => c.Category != "QR Code").Select(c => c.MatchedText).ToList();
        List<string> leaks = await Task.Run(() => PdfRedaction.VerifyRedactedPdfLeaks(burned, null, burnedTerms), ct).ConfigureAwait(false);
        if (leaks.Count > 0)
            throw new InvalidOperationException($"Post-redaction leak check failed: {leaks.Count} term(s) still extractable.");
        return burned;
    }
}

/// <summary>Multi-file Batch Queue Processing Studio Dialog.</summary>
public sealed class BatchStudioDialog : FluentWindow
{
    private readonly List<string> _files = [];
    private readonly ListBox _fileList;
    private readonly ComboBox _opCombo;
    private readonly TextBox _paramBox;
    private readonly TextBlock _paramLbl;
    private readonly ComboBox _profileCombo;
    private readonly StackPanel _profileWrap;
    private readonly StackPanel _paramWrap;
    private readonly ProgressBar _progressBar;
    private readonly TextBlock _statusText;
    private readonly Button _runBtn;
    private readonly Button _cancelRunBtn;
    private readonly Button _addFilesBtn;
    private readonly Button _addFolderBtn;
    private readonly Button _removeBtn;
    private readonly Button _clearBtn;
    private CancellationTokenSource? _cts;
    private bool _isClosed;
    private bool _isRunning;

    public BatchStudioDialog()
    {
        Grid body = DialogChrome.CreateShell(this, "Batch Processing Studio — Multi-File PDF Queue", 740, 580, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Card 1: Queued PDF Files
        var queueGrid = new Grid();
        queueGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        queueGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _fileList = new ListBox
        {
            MinHeight = 120,
            Tag = "Add PDF files or a folder above to queue them for batch processing",
            ItemTemplate = BuildBatchFileTemplate()
        };
        _fileList.KeyDown += (_, e) => { if (!_isRunning && e.Key == System.Windows.Input.Key.Delete && _fileList.SelectedIndex >= 0 && _fileList.SelectedIndex < _files.Count) { e.Handled = true; _files.RemoveAt(_fileList.SelectedIndex); RefreshList(); } };

        var topBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _addFilesBtn = new Button { Content = "+ Add PDFs...", Padding = new Thickness(12, 5, 12, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 4) };
        _addFilesBtn.Click += (_, _) => AddFiles();
        _addFolderBtn = new Button { Content = "+ Add Folder...", Padding = new Thickness(11, 5, 11, 5), Margin = new Thickness(0, 0, 6, 4) };
        _addFolderBtn.Click += (_, _) => AddFolder();
        _removeBtn = new Button { Content = "Remove", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 4) };
        _removeBtn.Click += (_, _) =>
        {
            if (_isRunning) return;
            int idx = _fileList.SelectedIndex;
            if (idx >= 0 && idx < _files.Count) { _files.RemoveAt(idx); RefreshList(); }
        };
        _clearBtn = new Button { Content = "Clear", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 4) };
        _clearBtn.Click += (_, _) => { if (_isRunning) return; _files.Clear(); RefreshList(); };
        topBar.Children.Add(_addFilesBtn);
        topBar.Children.Add(_addFolderBtn);
        topBar.Children.Add(_removeBtn);
        topBar.Children.Add(_clearBtn);
        Grid.SetRow(topBar, 0);
        queueGrid.Children.Add(topBar);
        Grid.SetRow(_fileList, 1);
        queueGrid.Children.Add(_fileList);

        Border queueCard = DialogChrome.SectionCard(
            "1. PDF File Queue",
            "Add multiple PDFs or a folder to run one operation across all files",
            queueGrid);
        Grid.SetRow(queueCard, 0);
        body.Children.Add(queueCard);

        // Card 2: Operation & Progress
        var cfgStack = new StackPanel();
        _opCombo = new ComboBox { FontSize = 12.2, Margin = new Thickness(0, 0, 0, 8) };
        _opCombo.Items.Add("Compress PDFs (Lossless 100% Vector)");
        _opCombo.Items.Add("Compress PDFs (Balanced 150 DPI Portal-Ready)");
        _opCombo.Items.Add("Add Diagonal Text Watermark");
        _opCombo.Items.Add("Add Continuous Bates Footer Numbering");
        _opCombo.Items.Add("Deskew Scans & Normalize to Uniform A4");
        _opCombo.Items.Add("Offline Multilingual OCR (Make Searchable)");
        _opCombo.Items.Add("Auto-Redact PII (Saved Redaction Profile)");
        _opCombo.Items.Add("Sanitize Metadata & Hidden Properties");
        _opCombo.Items.Add("Convert to PDF/A-2b (ISO 19005-2 Archival)");
        _opCombo.SelectedIndex = 0;
        cfgStack.Children.Add(_opCombo);

        _paramWrap = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        _paramLbl = new TextBlock { Text = "Watermark Text:", FontSize = 11.5, Opacity = 0.80, Margin = new Thickness(0, 0, 0, 3) };
        _paramBox = new TextBox { Text = "CONFIDENTIAL", FontSize = 12 };
        _paramWrap.Children.Add(_paramLbl);
        _paramWrap.Children.Add(_paramBox);
        cfgStack.Children.Add(_paramWrap);

        _profileWrap = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        _profileWrap.Children.Add(new TextBlock { Text = "Redaction Profile:", FontSize = 11.5, Opacity = 0.80, Margin = new Thickness(0, 0, 0, 3) });
        _profileCombo = new ComboBox { FontSize = 12, ItemsSource = RedactionProfileStore.LoadAll() };
        if (_profileCombo.Items.Count > 0) _profileCombo.SelectedIndex = 0;
        _profileWrap.Children.Add(_profileCombo);
        cfgStack.Children.Add(_profileWrap);

        _opCombo.SelectionChanged += (_, _) => SyncOpFields();

        _progressBar = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100, Value = 0, Margin = new Thickness(0, 2, 0, 5) };
        _statusText = new TextBlock { Text = "Queue PDF files or a folder, choose an operation, then click 'Choose Output Folder & Run...'", FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        cfgStack.Children.Add(_progressBar);
        cfgStack.Children.Add(_statusText);

        Border cfgCard = DialogChrome.SectionCard("2. Batch Operation & Progress", null, cfgStack, margin: new Thickness(0, 0, 0, 2));
        Grid.SetRow(cfgCard, 1);
        body.Children.Add(cfgCard);

        // Sticky Action Bar
        _cancelRunBtn = new Button { Content = "Stop Batch", Padding = new Thickness(12, 6, 12, 6), IsEnabled = false };
        _cancelRunBtn.Click += (_, _) => _cts?.Cancel();
        var closeBtn = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        _runBtn = new Button { Content = "Choose Output Folder & Run...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold, IsEnabled = false };
        _runBtn.Click += async (_, _) => await RunBatchUiAsync();

        Border actionBar = DialogChrome.CreateActionBar([_cancelRunBtn], [closeBtn, _runBtn]);
        Grid.SetRow(actionBar, 2);
        body.Children.Add(actionBar);
        Closed += (_, _) => { _isClosed = true; try { _cts?.Cancel(); } catch (ObjectDisposedException) { } };
    }

    private void SyncOpFields()
    {
        int idx = _opCombo.SelectedIndex;
        _paramWrap.Visibility = idx is 2 or 3 ? Visibility.Visible : Visibility.Collapsed;
        _profileWrap.Visibility = idx == 6 ? Visibility.Visible : Visibility.Collapsed;
        if (idx == 2) { _paramLbl.Text = "Watermark Text:"; if (string.IsNullOrWhiteSpace(_paramBox.Text) || _paramBox.Text == "ANNEX-") _paramBox.Text = "CONFIDENTIAL"; }
        else if (idx == 3) { _paramLbl.Text = "Bates Prefix (continuous across all files):"; if (string.IsNullOrWhiteSpace(_paramBox.Text) || _paramBox.Text == "CONFIDENTIAL") _paramBox.Text = "ANNEX-"; }
    }

    private void AddFiles()
    {
        var ofd = new OpenFileDialog { Multiselect = true, Filter = "PDF Documents (*.pdf)|*.pdf" };
        DialogPathMemory.ApplyOpenDirectory(ofd);
        if (ofd.ShowDialog(this) != true) return;
        if (ofd.FileNames.Length > 0) DialogPathMemory.RememberOpenPath(ofd.FileNames[0]);
        foreach (string f in ofd.FileNames)
            if (!_files.Contains(f, StringComparer.OrdinalIgnoreCase)) _files.Add(f);
        RefreshList();
    }

    private void AddFolder()
    {
        var fbd = new OpenFolderDialog { Title = "Select Folder Containing PDFs" };
        DialogPathMemory.ApplyOutputFolder(fbd);
        if (fbd.ShowDialog(this) != true) return;
        DialogPathMemory.RememberOpenPath(fbd.FolderName);
        var enumOpts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (string f in Directory.EnumerateFiles(fbd.FolderName, "*.pdf", enumOpts))
            if (!_files.Contains(f, StringComparer.OrdinalIgnoreCase)) _files.Add(f);
        RefreshList();
    }

    private sealed record BatchFileRow(string FileName, string FolderPath, string SizeBadge);

    private static DataTemplate BuildBatchFileTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        var c0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c0.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        var c1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        grid.AppendChild(c0);
        grid.AppendChild(c1);

        var st = new FrameworkElementFactory(typeof(StackPanel));
        st.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        st.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 10, 0));
        st.SetValue(Grid.ColumnProperty, 0);

        var fn = new FrameworkElementFactory(typeof(TextBlock));
        fn.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BatchFileRow.FileName)));
        fn.SetValue(TextBlock.FontSizeProperty, 12.1);
        fn.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        fn.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        st.AppendChild(fn);

        var fp = new FrameworkElementFactory(typeof(TextBlock));
        fp.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BatchFileRow.FolderPath)));
        fp.SetValue(TextBlock.FontSizeProperty, 10.6);
        fp.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        fp.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        st.AppendChild(fp);
        grid.AppendChild(st);

        var pill = new FrameworkElementFactory(typeof(Border));
        pill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        pill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        pill.SetValue(Border.PaddingProperty, new Thickness(6, 2, 6, 2));
        pill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        pill.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        pill.SetValue(Grid.ColumnProperty, 1);

        var sz = new FrameworkElementFactory(typeof(TextBlock));
        sz.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BatchFileRow.SizeBadge)));
        sz.SetValue(TextBlock.FontSizeProperty, 10.5);
        sz.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        pill.AppendChild(sz);
        grid.AppendChild(pill);

        return new DataTemplate { VisualTree = grid };
    }

    private void RefreshList()
    {
        _fileList.Items.Clear();
        foreach (string f in _files)
        {
            string sz = "PDF";
            try
            {
                long len = new FileInfo(f).Length;
                sz = len >= 1024 * 1024 ? $"{len / (1024.0 * 1024.0):0.0} MB" : $"{Math.Max(1, len / 1024)} KB";
            }
            catch { }
            _fileList.Items.Add(new BatchFileRow(Path.GetFileName(f), Path.GetDirectoryName(f) ?? "", sz));
        }
        _runBtn.IsEnabled = _files.Count > 0;
        _statusText.Text = _files.Count == 0 ? "Queue PDFs or a folder to begin." : $"{_files.Count} PDF(s) queued.";
    }

    private async Task RunBatchUiAsync()
    {
        if (_isRunning || _files.Count == 0) return;
        var fbd = new OpenFolderDialog { Title = "Choose Output Folder for Processed PDFs" };
        DialogPathMemory.ApplyOutputFolder(fbd);
        if (fbd.ShowDialog(this) != true) return;
        DialogPathMemory.RememberOutputFolder(fbd.FolderName);

        var op = (BatchOperationKind)Math.Clamp(_opCombo.SelectedIndex, 0, 8);
        string prevBatchLang = PdfOcrService.DefaultLanguageTag;
        if (op is BatchOperationKind.OfflineOcr or BatchOperationKind.AutoRedactPii)
        {
            if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(this, prevBatchLang, out string effBatchLang))
                return;
            PdfOcrService.DefaultLanguageTag = effBatchLang;
        }
        var opts = new BatchRunOptions(
            Operation: op,
            WatermarkText: _paramBox.Text.Trim(),
            BatesPrefix: _paramBox.Text.Trim(),
            RedactProfile: _profileCombo.SelectedItem as RedactionProfile);

        List<string> snapshotFiles = [.. _files];
        _isRunning = true;
        _cts = new CancellationTokenSource();
        _runBtn.IsEnabled = false;
        _addFilesBtn.IsEnabled = false;
        _addFolderBtn.IsEnabled = false;
        _removeBtn.IsEnabled = false;
        _clearBtn.IsEnabled = false;
        _cancelRunBtn.IsEnabled = true;
        _progressBar.Value = 0;

        var prog = new Progress<(int Done, int Total, string File)>(p =>
        {
            if (_isClosed) return;
            _progressBar.Value = p.Total > 0 ? (p.Done * 100.0 / p.Total) : 100.0;
            _statusText.Text = p.Done < p.Total ? $"Processing {p.Done + 1}/{p.Total}: {p.File}" : $"Finished {p.Total} file(s).";
        });

        try
        {
            BatchRunSummary sum = await BatchProcessorService.RunBatchAsync(snapshotFiles, fbd.FolderName, opts, prog, _cts.Token);
            if (_isClosed) return;
            string failDetails = sum.FailedCount > 0
                ? "\n\nFailures:\n• " + string.Join("\n• ", sum.Items.Where(x => !x.Succeeded).Take(5).Select(x => $"{Path.GetFileName(x.InputPath)}: {x.Note}"))
                : string.Empty;
            string msg = $"Batch complete!\n\nSucceeded: {sum.SucceededCount}\nFailed: {sum.FailedCount}\nOutput folder: {fbd.FolderName}{failDetails}";
            MessageBox.Show(this, msg, "Batch Processing Studio", MessageBoxButton.OK, sum.FailedCount == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
            if (sum.SucceededCount > 0)
            {
                try { var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false }; psi.ArgumentList.Add(fbd.FolderName); Process.Start(psi); } catch (Exception ex) { AppLogger.Warn("Batch", "Open output folder failed", ex.Message); }
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed) _statusText.Text = "Batch cancelled by user.";
        }
        catch (Exception ex)
        {
            AppLogger.Error("Batch", "Batch processing failed", ex);
            if (!_isClosed)
            {
                _statusText.Text = $"Batch failed: {ex.Message}";
                MessageBox.Show(this, $"Batch processing failed: {ex.Message}", "Batch Processing Studio", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            _isRunning = false;
            PdfOcrService.DefaultLanguageTag = prevBatchLang;
            _cts?.Dispose();
            _cts = null;
            if (!_isClosed)
            {
                _cancelRunBtn.IsEnabled = false;
                _addFilesBtn.IsEnabled = true;
                _addFolderBtn.IsEnabled = true;
                _removeBtn.IsEnabled = true;
                _clearBtn.IsEnabled = true;
                _runBtn.IsEnabled = _files.Count > 0;
            }
        }
    }
}
