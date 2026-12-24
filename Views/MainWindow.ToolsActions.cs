using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

public partial class MainWindow
{
    // -----------------------------------------------------------------------
    // Document Tools Workflows
    // -----------------------------------------------------------------------

    private async void InsertPagesIntoView(PdfViewControl view, int insertAtZeroBasedIndex)
    {
        PdfEngine? targetEng = view.Engine;
        if (targetEng is null) return;
        string? file = PickPdfFile("Select PDF to Insert");
        if (file is null) return;

        PdfEngine? addEng = TryOpenWithPasswordPrompt(file);
        if (addEng is null) return;
        using (addEng)
        {
            try
            {
                string? targetPwd = targetEng.OpenedPassword;
                string? addPwd = addEng.OpenedPassword;
                byte[] updated = await RunBusyTaskAsync("Inserting pages...", () =>
                    PdfOperations.InsertPages(targetEng.RawBytes, targetPwd, addEng.RawBytes, addPwd, insertAtZeroBasedIndex));
                ApplyEditToView(view, updated, expectedEngine: targetEng, actionLabel: "Insert Pages");
            }
            catch (Exception ex)
            {
                AppLogger.Error("InsertPages", "InsertPages failed", ex);
                MessageBox.Show(this, $"Could not insert pages: {ex.Message}", "Insert Pages", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private async void ExtractSpecificPagesFromView(PdfViewControl view, List<int> zeroBasedPages)
    {
        PdfEngine? eng = view.Engine;
        if (eng is null || zeroBasedPages.Count == 0) return;
        var saveDlg = new SaveFileDialog
        {
            Filter = "PDF Documents (*.pdf)|*.pdf",
            FileName = Path.GetFileNameWithoutExtension(eng.FileName) + "_extracted.pdf",
            DefaultExt = ".pdf"
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
        if (saveDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);
        string outPath = saveDlg.FileName;
        bool conflictOpen = _tabs.Any(t => string.Equals(t.Engine.FilePath, outPath, StringComparison.OrdinalIgnoreCase))
            || IsFileOpenInOtherWindow(outPath, diskHash: null, out _, out _);
        if (conflictOpen)
        {
            MessageBox.Show(this, $"\"{Path.GetFileName(outPath)}\" is currently open in a tab or window.\n\nClose that tab first or choose a different filename.", "File Open Elsewhere", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string? pwd = eng.OpenedPassword;
        List<int> pages = [.. zeroBasedPages];
        try
        {
            await RunBusyTaskAsync($"Extracting {pages.Count} page(s)...", () =>
            {
                byte[] extracted = PdfOperations.ExtractPages(eng.RawBytes, pwd, pages);
                PdfOperations.SaveAtomic(outPath, extracted);
                return true;
            });
            OpenPdfFile(outPath);
        }
        catch (Exception ex)
        {
            AppLogger.Error("OrganizeGrid", "Extract failed", ex);
            MessageBox.Show(this, $"Extraction failed: {ex.Message}", "Extract Pages", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ExtractPagesFromView(PdfViewControl view, int defaultOneBasedPage)
    {
        PdfEngine? eng = view.Engine;
        if (eng is null) return;
        var dlg = new ExtractPagesDialog(eng.PageCount, defaultOneBasedPage) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var saveDlg = new SaveFileDialog
        {
            Filter = "PDF Documents (*.pdf)|*.pdf",
            FileName = Path.GetFileNameWithoutExtension(eng.FileName) + "_extracted.pdf",
            DefaultExt = ".pdf"
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
        if (saveDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        string outPath = saveDlg.FileName;
        string? pwd = eng.OpenedPassword;
        List<int> selected = [.. dlg.SelectedPageIndices];
        try
        {
            await RunBusyTaskAsync($"Extracting {selected.Count} page(s)...", () =>
            {
                byte[] extracted = PdfOperations.ExtractPages(eng.RawBytes, pwd, selected);
                PdfOperations.SaveAtomic(outPath, extracted);
                return true;
            });
            OpenPdfFile(outPath);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Extract", "Extract failed", ex);
            MessageBox.Show(this, $"Extraction failed: {ex.Message}", "Extract Pages", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void MergePdfs_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("merge");
        var tabEngines = _tabs.Select(t => t.Engine).ToList();
        var openList = await RunBusyTaskAsync("Preparing open tabs for merge...", () =>
            tabEngines.Select(eng => (eng.FileName, eng.FilePath, eng.RawBytes, eng.OpenedPassword, eng.PageCount)).ToList());

        var dlg = new MergeDialog(openList) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.ResultSources.Count == 0) return;

        var saveDlg = new SaveFileDialog
        {
            Filter = "PDF Documents (*.pdf)|*.pdf",
            FileName = "Merged.pdf",
            DefaultExt = ".pdf"
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg);
        if (saveDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        var sources = dlg.ResultSources;
        var pagePlan = dlg.ResultPagePlan;
        string outPath = saveDlg.FileName;
        var mergeProg = new Progress<(int Done, int Total, string Label)>(p => UpdateTaskProgress(p.Label, p.Done * 100.0 / Math.Max(1, p.Total)));
        try
        {
            await RunBusyTaskAsync("Merging PDFs...", ct =>
            {
                byte[] merged = pagePlan is { Count: > 0 }
                    ? PdfOperations.MergePages(sources, pagePlan, mergeProg, ct)
                    : PdfOperations.Merge(sources, ct);
                ct.ThrowIfCancellationRequested();
                PdfOperations.SaveAtomic(outPath, merged);
                return true;
            });
            OpenPdfFile(outPath);
        }
        catch (OperationCanceledException)
        {
            _activeView.ShowToast("Merge cancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Merge", "Merge operation failed", ex);
            MessageBox.Show(this, $"Merge failed: {ex.Message}", "Merge PDFs", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void SplitPdf_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("split");
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;

        var dlg = new SplitDialog(eng.FileName, eng.PageCount, eng.FileLength, eng) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        string? candidateDir = Path.GetDirectoryName(eng.FilePath);
        string initDir = (!string.IsNullOrEmpty(candidateDir) && Directory.Exists(candidateDir))
            ? candidateDir
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        var folderDlg = new OpenFolderDialog
        {
            Title = "Choose Output Folder for Split PDFs"
        };
        DialogPathMemory.ApplyOutputFolder(folderDlg, initDir);
        if (folderDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberOutputFolder(folderDlg.FolderName);

        string outDir = folderDlg.FolderName;
        string baseName = Path.GetFileNameWithoutExtension(eng.FileName);
        string? pwd = eng.OpenedPassword;
        SplitMode mode = dlg.SelectedMode;
        string rangeExpr = dlg.RangeExpression;
        int pagesPerChunk = dlg.PagesPerChunk;
        double maxMb = dlg.MaxSizeMb;

        try
        {
            (int count, string? firstFile) = await RunBusyTaskAsync("Splitting PDF...", ct =>
            {
                byte[] srcBytes = eng.RawBytes;
                List<SplitPart> parts = mode switch
                {
                    SplitMode.ByRanges => PdfOperations.SplitByRanges(srcBytes, pwd, rangeExpr),
                    SplitMode.EveryNPages => PdfOperations.SplitEveryNPages(srcBytes, pwd, pagesPerChunk),
                    SplitMode.ByMaxSizeMb => PdfOperations.SplitByMaxSize(srcBytes, pwd, (long)(maxMb * 1024 * 1024), ct),
                    _ => []
                };
                string? first = null;
                for (int i = 0; i < parts.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string outPath = Path.Combine(outDir, $"{baseName}_part{i + 1}_{parts[i].Label}.pdf");
                    PdfOperations.SaveAtomic(outPath, parts[i].Bytes);
                    first ??= outPath;
                }
                return (parts.Count, first);
            });

            MessageBox.Show(this, $"Created {count} split PDF file(s) in:\n{outDir}", "Split Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            if (firstFile is not null) OpenPdfFile(firstFile);
        }
        catch (OperationCanceledException)
        {
            _activeView.ShowToast("Split cancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Split", "Split operation failed", ex);
            MessageBox.Show(this, $"Split failed: {ex.Message}", "Split PDF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void CompressPdf_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("compress");
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;

        bool wasSigned = eng.SignatureCount > 0;
        if (wasSigned)
        {
            MessageBoxResult sigWarn = MessageBox.Show(
                this,
                $"Warning: \"{eng.FileName}\" contains {eng.SignatureCount} digital signature(s).\n\nCompressing a digitally signed PDF rewrites its internal structure and cryptographically invalidates all existing digital signatures.\n\nDo you want to continue and save a separate compressed copy?",
                "Compressing Digitally Signed PDF",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (sigWarn != MessageBoxResult.Yes) return;
        }

        var dlg = new CompressDialog(eng.FileName, eng.FileLength, eng, _activeView.CurrentPage - 1) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var saveDlg = new SaveFileDialog
        {
            Filter = "PDF Documents (*.pdf)|*.pdf",
            FileName = Path.GetFileNameWithoutExtension(eng.FileName) + "_compressed.pdf",
            DefaultExt = ".pdf"
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
        if (saveDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        string outPath = saveDlg.FileName;
        if (wasSigned && string.Equals(outPath, eng.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            MessageBoxResult owSigned = MessageBox.Show(
                this,
                $"You selected the original signed file \"{eng.FileName}\".\n\nOverwriting it will permanently destroy the valid digital signature(s) on the original file.\n\nOverwrite the signed original anyway?",
                "Overwrite Signed Original?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (owSigned != MessageBoxResult.Yes) return;
        }

        TabDoc? activeTab = FindTabForEngine(eng);
        bool conflictOther = _tabs.Any(t => !ReferenceEquals(t, activeTab) && string.Equals(t.Engine.FilePath, outPath, StringComparison.OrdinalIgnoreCase))
            || IsFileOpenInOtherWindow(outPath, diskHash: null, out _, out _);
        if (conflictOther)
        {
            MessageBox.Show(this, $"\"{Path.GetFileName(outPath)}\" is currently open in another tab or window.\n\nClose that tab first or choose a different filename.", "File Open Elsewhere", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string? pwd = eng.OpenedPassword;
        bool wasEncrypted = eng.IsEncrypted;
        uint origPerms = eng.DocumentPermissions;
        CompressPreset preset = dlg.SelectedPreset;
        double targetMb = dlg.TargetSizeMb;

        try
        {
            byte[] srcBytes = (eng.IsFileBackedStreaming && string.Equals(outPath, eng.FilePath, StringComparison.OrdinalIgnoreCase))
                ? eng.DetachFileStreamForOverwrite()
                : eng.RawBytes;

            var prog = new Progress<string>(msg => { if (!_isClosed) UpdateTaskProgress(msg); });
            string extraNote = string.Empty;
            CompressResult res = await RunBusyTaskAsync("Compressing PDF...", ct =>
            {
                CompressResult r;
                if (preset == CompressPreset.TargetSizeMb)
                {
                    long capBytes = (long)Math.Round(targetMb * 1024.0 * 1024.0);
                    TargetCompressResult tr = PdfOperations.CompressToTargetSize(srcBytes, pwd, capBytes, minReadableDpi: 96, allowRasterFallback: true, progress: prog, ct: ct);
                    extraNote = tr.MetTarget
                        ? $"\nTarget met (<= {targetMb:0.##} MB) via {tr.Strategy}"
                        : $"\nClosest readable single-PDF fit ({tr.Strategy}) — reached legibility floor before {targetMb:0.##} MB.";
                    r = new CompressResult(tr.Bytes, tr.OriginalBytes, tr.CompressedBytes);
                }
                else
                {
                    r = preset switch
                    {
                        CompressPreset.Lossless => PdfOperations.CompressLossless(srcBytes, pwd),
                        CompressPreset.Balanced150Dpi => PdfOperations.CompressSmart(srcBytes, pwd, targetDpi: 150, jpegQuality: 72, ct),
                        CompressPreset.Smallest110Dpi => PdfOperations.CompressSmart(srcBytes, pwd, targetDpi: 110, jpegQuality: 60, ct),
                        _ => PdfOperations.CompressLossless(srcBytes, pwd)
                    };
                }
                ct.ThrowIfCancellationRequested();

                // Belt-and-suspenders encryption guard: never silently write an unencrypted copy of a password-protected PDF
                byte[] finalOut = r.Bytes;
                if (wasEncrypted)
                {
                    var (outStillEnc, _) = PdfOperations.InspectPdfSecurity(finalOut, pwd);
                    if (!outStillEnc && !string.IsNullOrEmpty(pwd))
                    {
                        bool allowPrint = (origPerms & 0x0004u) != 0;
                        bool allowCopy = (origPerms & 0x0010u) != 0;
                        bool allowModify = (origPerms & 0x0008u) != 0;
                        finalOut = PdfOperations.Protect(finalOut, null, pwd, pwd, allowPrint, allowCopy, allowModify);
                        r = new CompressResult(finalOut, r.OriginalBytes, finalOut.LongLength);
                    }
                }

                PdfOperations.SaveAtomic(outPath, finalOut);
                return r;
            });

            double origKb = res.OriginalBytes / 1024.0;
            double compKb = res.CompressedBytes / 1024.0;
            double pct = res.OriginalBytes > 0 ? Math.Max(0.0, (1.0 - (double)res.CompressedBytes / res.OriginalBytes) * 100.0) : 0.0;
            string changeNote = res.CompressedBytes >= res.OriginalBytes
                ? "Already well-optimized — kept original file to prevent size inflation."
                : $"Saved: {pct:0.0}% ({(res.OriginalBytes - res.CompressedBytes) / 1024.0:0.0} KB smaller)";
            MessageBox.Show(
                this,
                $"Original: {PdfOperations.FormatSizeShort(res.OriginalBytes)} ({origKb:0.0} KB)\nOutput: {PdfOperations.FormatSizeShort(res.CompressedBytes)} ({compKb:0.0} KB)\n{changeNote}{extraNote}",
                "Compression Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            OpenPdfFile(outPath);
        }
        catch (OperationCanceledException)
        {
            _activeView.ShowToast("Compression cancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Compress", "Compression operation failed", ex);
            MessageBox.Show(this, $"Compression failed: {ex.Message}", "Compress PDF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void SecurityPdf_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("security");
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;

        var dlg = new SecurityDialog(eng.FileName, eng.IsEncrypted) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        bool unlock = dlg.UnlockRequested;
        string suffix = unlock ? "_unlocked.pdf" : "_protected.pdf";
        var saveDlg = new SaveFileDialog
        {
            Filter = "PDF Documents (*.pdf)|*.pdf",
            FileName = Path.GetFileNameWithoutExtension(eng.FileName) + suffix,
            DefaultExt = ".pdf"
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
        if (saveDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        string outPath = saveDlg.FileName;
        TabDoc? activeTab = FindTabForEngine(eng);
        bool conflictOther = _tabs.Any(t => !ReferenceEquals(t, activeTab) && string.Equals(t.Engine.FilePath, outPath, StringComparison.OrdinalIgnoreCase))
            || IsFileOpenInOtherWindow(outPath, diskHash: null, out _, out _);
        if (conflictOther)
        {
            MessageBox.Show(this, $"\"{Path.GetFileName(outPath)}\" is currently open in another tab or window.\n\nClose that tab first or choose a different filename.", "File Open Elsewhere", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string? pwd = eng.OpenedPassword;
        string userPwd = dlg.UserPassword, ownerPwd = dlg.OwnerPassword;
        bool allowPrint = dlg.AllowPrint, allowCopy = dlg.AllowCopy, allowModify = dlg.AllowModify;
        try
        {
            byte[] srcBytes = (eng.IsFileBackedStreaming && string.Equals(outPath, eng.FilePath, StringComparison.OrdinalIgnoreCase))
                ? eng.DetachFileStreamForOverwrite()
                : eng.RawBytes;
            await RunBusyTaskAsync(unlock ? "Unlocking PDF..." : "Encrypting PDF (AES-256)...", () =>
            {
                byte[] outBytes = unlock
                    ? PdfOperations.Unlock(srcBytes, pwd)
                    : PdfOperations.Protect(srcBytes, pwd, userPwd, ownerPwd, allowPrint, allowCopy, allowModify);
                PdfOperations.SaveAtomic(outPath, outBytes);
                return true;
            });

            MessageBox.Show(
                this,
                unlock ? "Saved unlocked PDF copy." : "Saved AES-256 encrypted PDF.",
                "PDF Security",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            if (unlock)
                OpenPdfFile(outPath);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Security", "Security operation failed", ex);
            MessageBox.Show(this, $"Security operation failed: {ex.Message}", "PDF Security", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }


    // -----------------------------------------------------------------------
    // Page Prep Workflows
    // -----------------------------------------------------------------------

    private async void HeaderFooter_Click(object sender, RoutedEventArgs e)
    {
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;
        var dlg = new HeaderFooterDialog(eng.FileName, eng.PageCount, eng, _activeView.CurrentPage - 1) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.ResultOptions is null) return;

        string? pwd = eng.OpenedPassword;
        HeaderFooterOptions opts = dlg.ResultOptions;
        try
        {
            byte[] updated = await RunBusyTaskAsync("Applying headers / footers...", () => PdfOperations.AddHeadersFootersOrBates(eng.RawBytes, pwd, opts));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: "Headers & Footers"))
                _activeView.ShowToast($"Applied headers/footers to {opts.PageIndices.Count} page(s) — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("PagePrep", "Header/Footer failed", ex);
            MessageBox.Show(this, $"Could not apply headers/footers: {ex.Message}", "Headers & Footers", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void Watermark_Click(object sender, RoutedEventArgs e)
    {
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;
        var dlg = new WatermarkDialog(eng, _activeView.CurrentPage - 1) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.ResultOptions is null) return;

        string? pwd = eng.OpenedPassword;
        WatermarkOptions opts = dlg.ResultOptions;
        try
        {
            byte[] updated = await RunBusyTaskAsync("Applying watermark...", () => PdfOperations.AddWatermark(eng.RawBytes, pwd, opts));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: "Add Watermark"))
                _activeView.ShowToast($"Applied \"{opts.Text}\" watermark to {opts.PageIndices.Count} page(s) — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("PagePrep", "Watermark failed", ex);
            MessageBox.Show(this, $"Could not apply watermark: {ex.Message}", "Add Watermark", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void CropPages_Click(object sender, RoutedEventArgs e)
    {
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;
        var dlg = new CropPagesDialog(eng, _activeView.CurrentPage - 1) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.TargetPages.Count == 0) return;

        string? pwd = eng.OpenedPassword;
        var targets = dlg.TargetPages;
        bool reset = dlg.ResetCropRequested;
        double tl = dlg.TrimLeftPt, tt = dlg.TrimTopPt, tr = dlg.TrimRightPt, tb = dlg.TrimBottomPt;
        try
        {
            byte[] updated = await RunBusyTaskAsync(reset ? "Resetting crop..." : "Cropping pages...", () => PdfOperations.CropPages(eng.RawBytes, pwd, targets, tl, tt, tr, tb, reset));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: reset ? "Reset Crop" : "Crop Pages"))
                _activeView.ShowToast($"{(reset ? "Reset crop on" : "Cropped")} {targets.Count} page(s) — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("PagePrep", "CropPages failed", ex);
            MessageBox.Show(this, $"Could not crop pages: {ex.Message}", "Crop Pages", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void FlattenAnnotations_Click(object sender, RoutedEventArgs e)
    {
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;
        int annotCount = _activeView.AnnotationCount;
        if (annotCount == 0)
        {
            MessageBox.Show(this, "This document has no interactive annotations to flatten.", "Flatten Annotations", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(
                this,
                $"Flatten {annotCount} interactive annotation(s) permanently into the page content?\n\nHighlights, notes, stamps, drawings, and images will remain visible but can no longer be moved or deleted (Ctrl+Z can undo before saving).",
                "Flatten Annotations",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        string? pwd = eng.OpenedPassword;
        try
        {
            byte[] flattened = await RunBusyTaskAsync("Flattening annotations...", () => PdfOperations.FlattenAnnotations(eng.RawBytes, pwd));
            if (ApplyEditToView(_activeView, flattened, expectedEngine: eng, actionLabel: "Flatten Annotations"))
                _activeView.ShowToast($"Flattened {annotCount} annotation(s) — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("PagePrep", "FlattenAnnotations failed", ex);
            MessageBox.Show(this, $"Could not flatten annotations: {ex.Message}", "Flatten Annotations", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void EditTextMode_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        ToolUsageStore.Record("edit_text");
        SetToolsSidebarVisible(false);
        _activeView.SetToolMode(_activeView.ToolMode == PdfToolMode.EditText ? PdfToolMode.Select : PdfToolMode.EditText);
    }

    private async void ManageBookmarks_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        PdfEngine eng = _activeView.Engine;
        var dlg = new ManageBookmarksDialog(eng.FileName, eng.PageCount, Math.Max(1, _activeView.CurrentPage), eng.GetBookmarks()) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        string? pwd = eng.OpenedPassword;
        var bms = dlg.ResultBookmarks;
        try
        {
            byte[] updated = await RunBusyTaskAsync("Saving bookmarks...", () => PdfOperations.SaveBookmarks(eng.RawBytes, pwd, bms));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: "Edit Bookmarks"))
                _activeView.ShowToast($"Saved {bms.Count} bookmark(s) — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Bookmarks", "SaveBookmarks failed", ex);
            MessageBox.Show(this, $"Could not save bookmarks: {ex.Message}", "Manage Bookmarks", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void NormalizeDeskew_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        PdfEngine eng = _activeView.Engine;
        var dlg = new NormalizeDeskewDialog(eng.FileName, eng.PageCount, eng, _activeView.CurrentPage - 1) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        bool doA4 = dlg.NormalizeToA4;
        bool doDeskew = dlg.AutoDeskewScans;
        bool doContrast = dlg.EnhanceScanContrast;
        List<int> pages = dlg.TargetPageIndices;
        string? pwd = eng.OpenedPassword;

        try
        {
            byte[] updated = await RunBusyTaskAsync("Cleaning & normalizing pages...", ct => PdfOperations.NormalizeAndDeskewPdf(eng.RawBytes, pwd, doA4, doDeskew, pages, doContrast, ct));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: "Normalize & Deskew"))
                _activeView.ShowToast("Pages cleaned & normalized — Ctrl+S to save");
        }
        catch (OperationCanceledException)
        {
            _activeView.ShowToast("Page cleaning cancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Error("PagePrep", "NormalizeAndDeskewPdf failed", ex);
            MessageBox.Show(this, $"Could not normalize/deskew PDF: {ex.Message}", "Deskew & Normalize A4", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ManageLinks_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        PdfEngine eng = _activeView.Engine;
        var selBox = _activeView.GetPrimarySelectionBox();
        int curPgIdx = selBox is { } sb
            ? Math.Clamp(sb.PageIndex, 0, Math.Max(0, eng.PageCount - 1))
            : Math.Clamp(_activeView.CurrentPage - 1, 0, Math.Max(0, eng.PageCount - 1));
        var dlg = new ManageLinksDialog(eng, curPgIdx, selBox?.Rect, selBox?.SelectedText) { Owner = this };
        dlg.ShowDialog();
        if (dlg.UpdatedPdfBytes is not null && ApplyEditToView(_activeView, dlg.UpdatedPdfBytes, curPgIdx, expectedEngine: eng, actionLabel: "Edit Hyperlinks"))
        {
            _activeView.ShowToast("Hyperlinks updated — hold Ctrl+Hover/Click on links to follow, Ctrl+S to save");
        }
        if (dlg.JumpToPageRequested is int jumpPage)
            _activeView.ScrollToPage(jumpPage);
    }

    private async void FormDesigner_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        PdfEngine eng = _activeView.Engine;
        var dlg = new FormDesignerDialog(eng, Math.Max(1, _activeView.CurrentPage)) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.DesignedFields.Count == 0) return;
        string? pwd = eng.OpenedPassword;
        var fields = dlg.DesignedFields;
        try
        {
            byte[] updated = await RunBusyTaskAsync("Embedding form fields...", () => PdfFormService.AddFormFieldsToPdf(eng.RawBytes, pwd, fields));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: "Add Form Fields"))
                _activeView.ShowToast($"Embedded {fields.Count} interactive form / DSC field(s) — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Forms", "AddFormFieldsToPdf failed", ex);
            MessageBox.Show(this, $"Could not add form fields: {ex.Message}", "Form Designer", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OfficeToPdf_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("office_to_pdf");
        var dlg = new OfficeToPdfDialog { Owner = this };
        if (dlg.ShowDialog() == true && dlg.OpenAfterConvert)
        {
            foreach (string pdfPath in dlg.GeneratedPdfPaths.Take(5))
                if (File.Exists(pdfPath)) OpenPdfFile(pdfPath);
        }
    }

    private void BatchStudio_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("batch_studio");
        var dlg = new BatchStudioDialog { Owner = this };
        dlg.ShowDialog();
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog(_defaultSaveAsCopy, OpenEachPdfInNewWindow, ConfirmSafeShutdownForUpdate, _backupBeforeOverwrite) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        PdfOcrService.DefaultLanguageTag = dlg.SelectedOcrLanguageTag;
        PdfViewControl.PageCacheBudget = dlg.SelectedPageCacheBudget;
        SessionRecoveryStore.Enabled = dlg.SelectedCrashRecovery;
        _defaultSaveAsCopy = dlg.SelectedDefaultSaveAsCopy;
        _backupBeforeOverwrite = dlg.SelectedBackupBeforeOverwrite;
        OpenEachPdfInNewWindow = dlg.SelectedOpenEachPdfInNewWindow;
        PdfViewControl.ShowSidebarByDefault = dlg.SelectedShowSidebarByDefault;
        MotionEffects.ReducedMotion = dlg.SelectedReducedMotion;
        PdfSignatureService.StrictOfflineRevocation = dlg.SelectedStrictOfflineMode;
        DependencyUpdaterService.AutoCheckEnabled = dlg.SelectedAutoCheckDeps;
        AppUpdaterService.AutoCheckEnabled = dlg.SelectedAutoCheckAppUpdates;
        AppUpdaterService.IncludePreReleases = dlg.SelectedIncludePreReleases;

        if (!SessionRecoveryStore.Enabled) SessionRecoveryStore.PurgeAll();
        PrimaryView.TrimMemoryCaches();
        if (_splitEnabled) SplitView.TrimMemoryCaches();
        SyncToolbar();
        _activeView.ShowToast("Settings saved — 100% local & offline");
    }

    private void EnginesAndDependencies_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new EnginesAndDependenciesDialog(DependencyUpdaterService.LastReport) { Owner = this };
        dlg.ShowDialog();
        SyncToolbar();
    }

    private static bool s_confirmedUpdateShutdown;

    private bool ConfirmSafeShutdownForUpdate()
    {
        foreach (MainWindow win in Application.Current.Windows.OfType<MainWindow>().ToList())
        {
            foreach (TabDoc tab in win._tabs.ToList())
            {
                if (!win.ConfirmCloseDirtyTab(tab))
                    return false;
            }
        }
        s_confirmedUpdateShutdown = true;
        return true;
    }

    private void PersistAppPreferencesNow()
    {
        if (!_persistWindowState || _isClosed) return;
        bool isMax = WindowState == WindowState.Maximized;
        Rect b = (WindowState != WindowState.Normal && !RestoreBounds.IsEmpty)
            ? RestoreBounds
            : new Rect(Left, Top, ActualWidth, ActualHeight);
        WindowStateStore.Save(new PersistedWindowState(
            IsMaximized: isMax,
            Left: b.Left,
            Top: b.Top,
            Width: b.Width,
            Height: b.Height,
            IsDarkTheme: _isDark,
            OcrLanguage: PdfOcrService.DefaultLanguageTag,
            PageCacheBudget: PdfViewControl.PageCacheBudget,
            EnableCrashRecovery: SessionRecoveryStore.Enabled,
            DefaultSaveAsCopy: _defaultSaveAsCopy,
            StrictOfflineMode: PdfSignatureService.StrictOfflineRevocation,
            AutoCheckDependencies: DependencyUpdaterService.AutoCheckEnabled,
            LastDependencyCheckUtc: DependencyUpdaterService.LastCheckedUtc,
            OpenEachPdfInNewWindow: OpenEachPdfInNewWindow,
            ShowSidebarByDefault: PdfViewControl.ShowSidebarByDefault,
            ReducedMotion: MotionEffects.ReducedMotion,
            AutoCheckAppUpdates: AppUpdaterService.AutoCheckEnabled,
            IncludePreReleaseUpdates: AppUpdaterService.IncludePreReleases,
            SkippedAppVersion: AppUpdaterService.SkippedVersion,
            LastAppUpdateCheckUtc: AppUpdaterService.LastCheckedUtc,
            CachedUpdateFeedUrl: AppUpdaterService.GetPersistedFeedCacheState().Url,
            CachedUpdateFeedETag: AppUpdaterService.GetPersistedFeedCacheState().ETag,
            LastOpenDirectory: DialogPathMemory.LastOpenDirectory,
            LastSaveDirectory: DialogPathMemory.LastSaveDirectory,
            LastOutputDirectory: DialogPathMemory.LastOutputDirectory));
    }

    private void UpdateStatusUpdateBadge(AppUpdateCheckResult? res)
    {
        if (StatusUpdateBadgeBtn is null || StatusUpdateBadgeText is null) return;
        if (res is { IsUpdateAvailable: true, LatestRelease: AppReleaseInfo rel } && !AppUpdaterService.IsVersionSkipped(rel.Version))
        {
            StatusUpdateBadgeText.Text = $"Update v{rel.Version}";
            StatusUpdateBadgeBtn.Visibility = Visibility.Visible;
        }
        else
        {
            StatusUpdateBadgeBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void CheckForAppUpdates_Click(object sender, RoutedEventArgs e)
    {
        bool autoCheck = _cachedAppUpdateResult is not { IsUpdateAvailable: true };
        var dlg = new AppUpdateDialog(
            _cachedAppUpdateResult is { IsUpdateAvailable: true } ? _cachedAppUpdateResult : null,
            autoCheckOnOpen: autoCheck,
            confirmBeforeInstall: ConfirmSafeShutdownForUpdate,
            onPreferencesChanged: PersistAppPreferencesNow)
        {
            Owner = this
        };
        dlg.ShowDialog();
        if (dlg.LatestCheckResult is not null)
            _cachedAppUpdateResult = dlg.LatestCheckResult;
        PersistAppPreferencesNow();
        UpdateStatusUpdateBadge(_cachedAppUpdateResult);
        SyncToolbar();
    }

    private void StartPeriodicAppUpdateCheck()
    {
        if (s_appUpdateCheckStarted) return;
        s_appUpdateCheckStarted = true;
        if (_appUpdateTimer is null)
        {
            _appUpdateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(12) };
            _appUpdateTimer.Tick += (_, _) => _ = RunBackgroundAppUpdateCheckAsync(isInitialStartup: false);
            _appUpdateTimer.Start();
        }
        _ = RunBackgroundAppUpdateCheckAsync(isInitialStartup: true);
    }

    private bool IsWindowActivelyFocusedForModalPrompt()
        => !_isClosed && IsLoaded && IsVisible && IsActive && WindowState != WindowState.Minimized;

    private async Task RunBackgroundAppUpdateCheckAsync(bool isInitialStartup)
    {
        try
        {
            if (isInitialStartup)
                await Task.Delay(2600);

            if (!AppUpdaterService.ShouldRunAutoCheck(
                AppUpdaterService.AutoCheckEnabled,
                PdfSignatureService.StrictOfflineRevocation,
                AppUpdaterService.LastCheckedUtc,
                DateTime.UtcNow))
            {
                return;
            }

            AppUpdateCheckResult res = await AppUpdaterService.CheckForUpdatesAsync();
            PersistAppPreferencesNow();
            if (!res.IsUpdateAvailable || res.LatestRelease is null)
                return;

            _cachedAppUpdateResult = res;
            if (_isClosed || !IsLoaded) return;

            UpdateStatusUpdateBadge(res);
            // Zero-blink hygiene: never open a modal dialog when KoraKagaz is inactive/minimized in the background
            // (Windows flashes the taskbar button whenever an inactive window spawns a modal dialog).
            if (!_appUpdatePromptShown && !AppUpdaterService.IsVersionSkipped(res.LatestRelease.Version) && IsWindowActivelyFocusedForModalPrompt())
            {
                _appUpdatePromptShown = true;
                var dlg = new AppUpdateDialog(
                    res,
                    autoCheckOnOpen: false,
                    confirmBeforeInstall: ConfirmSafeShutdownForUpdate,
                    onPreferencesChanged: PersistAppPreferencesNow)
                {
                    Owner = this
                };
                dlg.ShowDialog();
                if (dlg.LatestCheckResult is not null)
                    _cachedAppUpdateResult = dlg.LatestCheckResult;
                PersistAppPreferencesNow();
                UpdateStatusUpdateBadge(_cachedAppUpdateResult);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Updater", "Background app update check skipped", ex.Message);
        }
    }

    private void StartPeriodicDependencyChecks()
    {
        if (s_periodicDepCheckStarted) return;
        s_periodicDepCheckStarted = true;
        if (_depAutoCheckTimer is null)
        {
            _depAutoCheckTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(24) };
            _depAutoCheckTimer.Tick += (_, _) => _ = RunBackgroundDependencyCheckAsync(isInitialStartup: false);
            _depAutoCheckTimer.Start();
        }
        _ = RunBackgroundDependencyCheckAsync(isInitialStartup: true);
    }

    private async Task RunBackgroundDependencyCheckAsync(bool isInitialStartup)
    {
        try
        {
            if (isInitialStartup)
                await Task.Delay(1800);

            // 1. Instant local check on every startup (always offline)
            DependencyCheckReport local = await Task.Run(() => DependencyUpdaterService.InspectLocal());
            if (local.HasRequiredIssue && !_depCheckPromptShown && IsWindowActivelyFocusedForModalPrompt())
            {
                _depCheckPromptShown = true;
                MessageBoxResult res = MessageBox.Show(
                    this,
                    $"KoraKagaz detected a missing or outdated required dependency:\n\n{local.Summary}\n\nOpen Engines & Dependency Updater now to install or update it?",
                    "Dependency Update Required",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (res == MessageBoxResult.Yes)
                {
                    var dlg = new EnginesAndDependenciesDialog(local) { Owner = this };
                    dlg.ShowDialog();
                    SyncToolbar();
                }
                return;
            }

            // 2. Scheduled periodic check (default every 7 days, respects AutoCheckEnabled & Strict Offline mode)
            if (!DependencyUpdaterService.ShouldRunPeriodicCheck(
                DependencyUpdaterService.AutoCheckEnabled,
                PdfSignatureService.StrictOfflineRevocation,
                DependencyUpdaterService.LastCheckedUtc,
                DateTime.UtcNow))
            {
                return;
            }

            DependencyCheckReport online = await DependencyUpdaterService.CheckForUpdatesAsync(allowOnlineCatalog: true);
            if (online.HasAnyUpdate && !_depCheckPromptShown && IsWindowActivelyFocusedForModalPrompt())
            {
                _depCheckPromptShown = true;
                MessageBoxResult res = MessageBox.Show(
                    this,
                    $"{online.Summary}\n\nWould you like to open Engines & Dependency Updater to review versions and install updates?",
                    "Dependency Updates Available",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);
                if (res == MessageBoxResult.Yes)
                {
                    var dlg = new EnginesAndDependenciesDialog(online) { Owner = this };
                    dlg.ShowDialog();
                    SyncToolbar();
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Updater", "Background dependency auto-check skipped", ex.Message);
        }
    }

    private void OfferCrashRecoveryIfPresent()
    {
        if (s_crashRecoveryOffered) return;
        s_crashRecoveryOffered = true;

        List<RecoveryEntry> entries = SessionRecoveryStore.LoadEntries();
        if (entries.Count == 0) return;

        string names = string.Join("\n", entries.Take(5).Select(e => $"• {e.FileName} (saved {WindowsDateTime.FormatDateTime(e.SavedUtc.ToLocalTime())})"));
        MessageBoxResult res = MessageBox.Show(
            this,
            $"KoraKagaz found {entries.Count} unsaved document(s) from a previous unexpected shutdown:\n\n{names}\n\nRecover them now?",
            "Recover Unsaved Work",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (res == MessageBoxResult.Yes)
        {
            var failedNames = new List<string>();
            foreach (RecoveryEntry ent in entries)
            {
                try
                {
                    byte[] raw = SessionRecoveryStore.ReadSnapshotBytes(ent.SnapshotPath);
                    string targetPath = !string.IsNullOrWhiteSpace(ent.OriginalFilePath) ? ent.OriginalFilePath : ent.SnapshotPath;
                    PdfEngine? eng = null;
                    string? pwd = null;
                    while (true)
                    {
                        try
                        {
                            eng = PdfEngine.OpenBytes(raw, targetPath, ent.FileName, pwd);
                            break;
                        }
                        catch (PdfPasswordRequiredException)
                        {
                            var pd = new PasswordDialog(ent.FileName) { Owner = this };
                            if (pd.ShowDialog() != true) break;
                            pwd = pd.EnteredPassword;
                        }
                    }
                    if (eng is null) { failedNames.Add(ent.FileName); continue; }
                    OpenEngine(eng, intoSplit: false, existingRecoveryId: ent.Id);
                    TabDoc? tab = FindTabForEngine(eng);
                    if (tab is not null)
                    {
                        tab.CurrentRevision = 1;
                        tab.SavedRevision = 0;
                        tab.NextRevision = 1;
                        tab.IsModified = true;
                    }
                }
                catch (Exception ex)
                {
                    failedNames.Add(ent.FileName);
                    AppLogger.Warn("Recovery", $"Could not recover '{ent.FileName}'", ex.Message);
                }
            }
            RebuildTabStrip();
            if (failedNames.Count > 0)
            {
                MessageBox.Show(
                    this,
                    $"Could not open {failedNames.Count} recovery snapshot(s):\n• {string.Join("\n• ", failedNames)}\n\nTheir encrypted snapshots have been kept on disk until you retry or purge recovery data in Settings.",
                    "Partial Crash Recovery",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        else
        {
            // Unsaved work is irreplaceable: one mis-click on a Yes/No box must not destroy it.
            MessageBoxResult discard = MessageBox.Show(
                this,
                $"Permanently delete the {entries.Count} unsaved recovery snapshot(s)? This cannot be undone.\n\nChoose 'No' to keep them; you will be offered recovery again next time.",
                "Discard Unsaved Work?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (discard == MessageBoxResult.Yes)
                SessionRecoveryStore.RemoveSnapshots(entries.Select(e => e.Id));
        }
    }

    private async void SanitizePdf_Click(object sender, RoutedEventArgs e)
    {
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;
        PdfMetadataInfo meta = eng.ReadMetadata();
        int bookmarkCount = eng.GetBookmarks().Count;
        var dlg = new SanitizeDialog(eng.FileName, meta, _activeView.AnnotationCount, bookmarkCount) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        string? pwd = eng.OpenedPassword;
        bool stripMeta = dlg.StripMetadata;
        bool remBm = dlg.RemoveBookmarks;
        bool flat = dlg.FlattenAnnotations;
        try
        {
            byte[] cleaned = await RunBusyTaskAsync("Sanitizing PDF metadata...", () => PdfOperations.SanitizeDocument(eng.RawBytes, pwd, stripMeta, remBm, flat));
            if (ApplyEditToView(_activeView, cleaned, expectedEngine: eng, actionLabel: "Sanitize Metadata"))
                _activeView.ShowToast("Sanitized PDF metadata — Ctrl+S to save");
        }
        catch (Exception ex)
        {
            AppLogger.Error("PagePrep", "SanitizeDocument failed", ex);
            MessageBox.Show(this, $"Could not sanitize PDF: {ex.Message}", "Sanitize PDF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void KeyboardShortcuts_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new KeyboardShortcutsDialog { Owner = this };
        dlg.ShowDialog();
    }


    // -----------------------------------------------------------------------
    // Redaction, Digital Signature, OCR & Office Export Workflows
    // -----------------------------------------------------------------------

    private void RedactMode_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        _activeView.SetToolMode(_activeView.ToolMode == PdfToolMode.Redact ? PdfToolMode.Select : PdfToolMode.Redact);
    }

    private void RedactPii_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("redact");
        OpenRedactPiiDialog(_activeView, reopenFromStage: _activeView.GetPendingRedactionsSnapshot().Count > 0);
    }

    private async void OpenRedactPiiDialog(PdfViewControl targetView, bool reopenFromStage)
    {
        PdfEngine? eng = targetView.Engine;
        if (eng is null) return;

        TabDoc? tab = FindTabForEngine(eng);
        RedactPiiSessionState? session = (tab?.RedactSession is { } rs && string.Equals(rs.DocumentHash, eng.ContentHash, StringComparison.Ordinal))
            ? rs
            : null;

        // If user removed staged boxes directly on the canvas before returning, sync those removals back to unchecked checkboxes
        if (reopenFromStage && session is not null)
        {
            List<RedactionRegion> liveBoxes = targetView.GetPendingRedactionsSnapshot();
            foreach (PiiCandidate cand in session.Candidates)
            {
                if (!cand.Selected || cand.Rects.Count == 0) continue;
                bool anyStillStaged = cand.Rects.Any(cr => liveBoxes.Any(lb =>
                    lb.PageIndex == cand.PageIndex &&
                    Math.Abs(lb.Rect.Left - cr.Left) <= 2.5 &&
                    Math.Abs(lb.Rect.Right - cr.Right) <= 2.5 &&
                    Math.Abs(lb.Rect.Bottom - cr.Bottom) <= 2.5 &&
                    Math.Abs(lb.Rect.Top - cr.Top) <= 2.5));
                if (!anyStillStaged)
                    cand.Selected = false;
            }
        }

        var dlg = new RedactPiiDialog(eng, session) { Owner = this };
        bool? accepted = dlg.ShowDialog();
        if (tab is not null)
            tab.RedactSession = dlg.CaptureSessionState();

        if (accepted != true || dlg.SelectedRedactions.Count == 0) return;

        if (dlg.StageOnPageRequested)
        {
            if (_showingHome || _showingOrganizeGrid) SetHomeVisible(false);
            if (reopenFromStage)
                targetView.ReplaceStagedRedactions(dlg.SelectedRedactions);
            else
                targetView.StagePendingRedactions(dlg.SelectedRedactions);
            return;
        }

        string? pwd = eng.OpenedPassword;
        var regions = dlg.SelectedRedactions;
        var burnedTerms = dlg.SelectedTerms.ToList();

        try
        {
            (byte[] scrubbed, List<string> remainingLeaks, List<string> leakLocations) = await RunBusyTaskAsync($"Burning {regions.Count} permanent redaction(s)...", ct =>
            {
                byte[] s = PdfRedaction.ApplyPermanentRedactions(eng.RawBytes, pwd, regions, ct: ct);
                ct.ThrowIfCancellationRequested();
                List<string> leaks = PdfRedaction.VerifyRedactedPdfLeaksDetailed(s, null, burnedTerms, out List<string> locs);
                return (s, leaks, locs);
            });

            if (!ApplyEditToView(_activeView, scrubbed, expectedEngine: eng, actionLabel: "Permanent Redaction")) return;
            if (remainingLeaks.Count > 0)
            {
                string whereText = leakLocations.Count > 0
                    ? $"\n\nDetected in: {string.Join(", ", leakLocations.Take(8))}{(leakLocations.Count > 8 ? $" (+{leakLocations.Count - 8} more)" : "")}"
                    : "";
                MessageBox.Show(
                    this,
                    $"WARNING: Burned {regions.Count} redaction(s), but post-redaction leak verification found {remainingLeaks.Count} redacted term(s) still extractable elsewhere in the document.{whereText}\n\nReview and sanitize those locations before sharing this document.",
                    "Redaction Leak Warning",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else
            {
                MessageBox.Show(
                    this,
                    $"Permanently burned {regions.Count} redaction(s). No remaining extractable copies of the redacted terms were found in page text, comments, form fields, bookmarks, or metadata (terms shorter than 4 characters are not checked).\n\nPress Ctrl+S (or Save As) to save.",
                    "Permanent Redaction Verified",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (OperationCanceledException)
        {
            _activeView.ShowToast("Redaction cancelled — document unchanged");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Redact", "Auto PII redaction failed", ex);
            MessageBox.Show(this, $"Redaction failed: {ex.Message}", "Permanent Redaction", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SignPdf_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("sign");
        OpenSignPdfDialog(_activeView, initialOptions: null);
    }

    private void OpenSignPdfDialog(PdfViewControl targetView, SignatureOptions? initialOptions, UnsignedSigFieldInfo? preselectedUnsignedField = null)
    {
        PdfEngine? eng = targetView.Engine;
        if (eng is null) return;

        int startPage = preselectedUnsignedField is not null
            ? preselectedUnsignedField.PageIndex + 1
            : (initialOptions is not null ? initialOptions.PageIndex + 1 : targetView.CurrentPage);
        var dlg = new SignPdfDialog(eng, startPage, initialOptions, preselectedUnsignedField) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.ResultOptions is null) return;

        if (dlg.PlaceOnPageRequested)
        {
            if (_showingHome || _showingOrganizeGrid) SetHomeVisible(false);
            targetView.StartInteractiveSignaturePlacement(dlg.ResultOptions);
            return;
        }

        bool ownsReturnedCert = initialOptions is null || !ReferenceEquals(dlg.ResultOptions.Certificate, initialOptions.Certificate);
        ExecuteSignPdf(targetView, dlg.ResultOptions, disposeCertOnFinish: ownsReturnedCert);
    }

    private void ExecuteSignPdf(PdfViewControl view, SignatureOptions opts, bool disposeCertOnFinish = false)
    {
        PdfEngine? eng = view.Engine;
        if (eng is null)
        {
            if (disposeCertOnFinish) { try { opts.Certificate.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ } }
            return;
        }

        var saveDlg = new SaveFileDialog
        {
            Filter = "PDF Documents (*.pdf)|*.pdf",
            FileName = Path.GetFileNameWithoutExtension(eng.FileName) + "_signed.pdf",
            DefaultExt = ".pdf"
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
        if (saveDlg.ShowDialog(this) != true)
        {
            if (disposeCertOnFinish) { try { opts.Certificate.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ } }
            return;
        }
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        string outPath = saveDlg.FileName;
        TabDoc? activeTab = FindTabForEngine(eng);
        bool conflictOther = _tabs.Any(t => !ReferenceEquals(t, activeTab) && string.Equals(t.Engine.FilePath, outPath, StringComparison.OrdinalIgnoreCase))
            || IsFileOpenInOtherWindow(outPath, diskHash: null, out _, out _);
        if (conflictOther)
        {
            if (disposeCertOnFinish) { try { opts.Certificate.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ } }
            MessageBox.Show(this, $"\"{Path.GetFileName(outPath)}\" is currently open in another tab or window.\n\nClose that tab first or choose a different filename.", "File Open Elsewhere", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool succeeded = false;
        BeginTaskProgress((opts.IncludeTimestamp || opts.EmbedLtvDss) ? "Applying digital signature (RFC 3161 TSA & LTV)..." : "Applying digital signature...");
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            byte[] srcBytes = (eng.IsFileBackedStreaming && string.Equals(outPath, eng.FilePath, StringComparison.OrdinalIgnoreCase))
                ? eng.DetachFileStreamForOverwrite()
                : eng.RawBytes;
            // Keep on UI thread so Windows USB DSC token PIN dialog attaches cleanly to the main window.
            byte[] signedBytes = PdfSignatureService.SignPdf(srcBytes, eng.OpenedPassword, opts);
            PdfOperations.SaveAtomic(outPath, signedBytes);
            succeeded = true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("DSC", "Signing failed", ex);
            MessageBox.Show(this, $"Signing failed: {ex.Message}", "Digital Signature Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndTaskProgress();
            if (disposeCertOnFinish) { try { opts.Certificate.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ } }
        }

        if (succeeded)
        {
            view.CancelSignaturePlacement();
            MessageBox.Show(this, $"Digitally signed PDF saved to:\n{outPath}", "Digital Signature Applied", MessageBoxButton.OK, MessageBoxImage.Information);
            OpenPdfFile(outPath);
        }
    }

    private void VerifySignatures_Click(object sender, RoutedEventArgs e)
        => OpenVerifySignaturesDialog(_activeView.Engine, highlightSignatureIndex: -1);

    private async void OpenVerifySignaturesDialog(PdfEngine? eng, int highlightSignatureIndex = -1)
    {
        if (eng is null) return;
        try
        {
            string? pwd = eng.OpenedPassword;
            (byte[] raw, List<SignatureVerificationResult> results) = await RunBusyTaskAsync("Verifying digital signatures...", () =>
            {
                byte[] b = eng.RawBytes;
                return (b, PdfSignatureService.VerifySignatures(b, pwd, allowOnlineRevocation: !PdfSignatureService.StrictOfflineRevocation));
            });
            PrimaryView.ApplyVerifiedSignatures(eng, results);
            if (_splitEnabled) SplitView.ApplyVerifiedSignatures(eng, results);

            var dlg = new VerifySignaturesDialog(eng.FileName, results, highlightSignatureIndex, allowViewRevision: true, sourcePdfBytes: raw, sourcePassword: pwd) { Owner = this };
            dlg.ShowDialog();
            if (dlg.TrustStoreUpdated)
            {
                PdfSignatureService.InvalidateVerificationCache();
                PrimaryView.RefreshSignatureOverlaysAsync();
                if (_splitEnabled) SplitView.RefreshSignatureOverlaysAsync();
                SyncToolbar();
            }
            if (dlg.RequestedRevisionView is SignatureVerificationResult revSig &&
                revSig.SignedRevisionEndOffset > 32 &&
                revSig.SignedRevisionEndOffset <= raw.LongLength)
            {
                byte[] revBytes = raw[..(int)revSig.SignedRevisionEndOffset];
                string safeSigner = string.Concat(revSig.SignerName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                string revDir = Path.Combine(Path.GetTempPath(), "KoraKagaz_Revisions");
                Directory.CreateDirectory(revDir);
                string revPath = Path.Combine(revDir, $"Rev{revSig.Index}_{safeSigner}_{Path.GetFileNameWithoutExtension(eng.FileName)}.pdf");
                File.WriteAllBytes(revPath, revBytes);
                OpenPdfFile(revPath);
                _activeView.ShowToast($"Viewing exact Revision #{revSig.Index} signed by {revSig.SignerName}");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("DSC", "Signature verification failed", ex);
            MessageBox.Show(this, $"Verification failed: {ex.Message}", "Verify Signatures", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OcrPdf_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("ocr");
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;

        var dlg = new OcrDialog(eng.FileName, eng.PageCount, _activeView.CurrentPage, eng) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.SelectedPages.Count == 0) return;

        if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(this, dlg.SelectedLanguageTag, out string effectiveLang))
            return;

        string? pwd = eng.OpenedPassword;
        var progress = new Progress<string>(msg => { if (!_isClosed) { Title = $"{msg} — KoraKagaz"; UpdateTaskProgress(msg); } });
        bool searchable = dlg.MakeSearchablePdf;
        var pages = dlg.SelectedPages;
        bool skipText = dlg.SkipPagesWithText;

        try
        {
            if (searchable)
            {
                (byte[] updated, int count) = await RunBusyAsync("Running offline OCR...", async ct =>
                {
                    byte[] srcBytes = await Task.Run(() => eng.RawBytes, ct);
                    return await PdfOcrService.MakeSearchablePdfAsync(srcBytes, pwd, pages, skipText, effectiveLang, progress, ct);
                });
                SyncWindowTitle();

                if (count == 0)
                {
                    MessageBox.Show(this, "No pages required OCR (selected pages already contain selectable text or had no recognizable text).", "OCR", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: "Offline OCR"))
                    MessageBox.Show(this, $"Embedded invisible searchable OCR text on {count} page(s) (including embedded scanned images on hybrid pages). You can now select, copy, and Ctrl+F search.\n\nPress Ctrl+S to save.", "OCR Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                string text = await RunBusyAsync("Extracting OCR text...", async ct =>
                {
                    byte[] srcBytes = await Task.Run(() => eng.RawBytes, ct);
                    return await PdfOcrService.ExtractOcrTextAsync(srcBytes, pwd, pages, effectiveLang, progress, ct);
                });
                SyncWindowTitle();

                var saveDlg = new SaveFileDialog
                {
                    Filter = "Text File (*.txt)|*.txt",
                    FileName = Path.GetFileNameWithoutExtension(eng.FileName) + "_ocr.txt",
                    DefaultExt = ".txt"
                };
                DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
                if (saveDlg.ShowDialog(this) == true)
                {
                    DialogPathMemory.RememberSavePath(saveDlg.FileName);
                    if (text.Length > 0)
                        PdfOperations.SaveAtomic(saveDlg.FileName, System.Text.Encoding.UTF8.GetBytes(text));
                    else
                        File.WriteAllText(saveDlg.FileName, string.Empty, System.Text.Encoding.UTF8);
                }
                else if (!string.IsNullOrWhiteSpace(text))
                {
                    if (PdfViewControl.TrySetClipboardText(text))
                        MessageBox.Show(this, $"Copied {text.Length} recognized characters to clipboard.", "OCR Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                    else
                        _activeView.ShowToast("Clipboard is busy — please try copying again");
                }
            }
        }
        catch (OperationCanceledException)
        {
            SyncWindowTitle();
            _activeView.ShowToast("OCR cancelled");
        }
        catch (Exception ex)
        {
            SyncWindowTitle();
            AppLogger.Error("OCR", "OCR operation failed", ex);
            MessageBox.Show(this, $"OCR failed: {ex.Message}", "OCR Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ExportWord_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("word");
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;

        var dlg = new ExportOfficeDialog(eng.FileName, eng.PageCount, isExcel: false, eng) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var saveDlg = new SaveFileDialog
        {
            Filter = "Word Document (*.docx)|*.docx",
            FileName = Path.GetFileNameWithoutExtension(eng.FileName) + ".docx",
            DefaultExt = ".docx"
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
        if (saveDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        string outPath = saveDlg.FileName;
        string? pwd = eng.OpenedPassword;
        var progress = new Progress<string>(msg => { if (!_isClosed) { Title = $"{msg} — KoraKagaz"; UpdateTaskProgress(msg); } });

        string prevLangW = PdfOcrService.DefaultLanguageTag;
        if (dlg.UseOcrForScanned)
        {
            if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(this, prevLangW, out string effW)) return;
            PdfOcrService.DefaultLanguageTag = effW;
        }
        try
        {
            await RunBusyAsync("Exporting to Word...", async ct =>
            {
                byte[] srcBytes = await Task.Run(() => eng.RawBytes, ct);
                await PdfConverterService.ExportToWordAsync(srcBytes, pwd, outPath, dlg.SelectedPages, dlg.UseOcrForScanned, dlg.TableStyle, progress, ct);
            });
            SyncWindowTitle();
            PromptOpenExportedFile(outPath, "Export to Word Complete", $"Exported Word document:\n{outPath}");
        }
        catch (OperationCanceledException)
        {
            SyncWindowTitle();
            _activeView.ShowToast("Word export cancelled");
        }
        catch (Exception ex)
        {
            SyncWindowTitle();
            AppLogger.Error("Convert", "Export to Word failed", ex);
            MessageBox.Show(this, $"Word export failed: {ex.Message}", "Export to Word Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            PdfOcrService.DefaultLanguageTag = prevLangW;
        }
    }

    private async void ExportExcel_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("excel");
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;

        var dlg = new ExportOfficeDialog(eng.FileName, eng.PageCount, isExcel: true, eng) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var saveDlg = new SaveFileDialog
        {
            Filter = "Excel Workbook (*.xlsx)|*.xlsx",
            FileName = Path.GetFileNameWithoutExtension(eng.FileName) + ".xlsx",
            DefaultExt = ".xlsx"
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
        if (saveDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        string outPath = saveDlg.FileName;
        string? pwd = eng.OpenedPassword;
        var progress = new Progress<string>(msg => { if (!_isClosed) { Title = $"{msg} — KoraKagaz"; UpdateTaskProgress(msg); } });

        string prevLangX = PdfOcrService.DefaultLanguageTag;
        if (dlg.UseOcrForScanned)
        {
            if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(this, prevLangX, out string effX)) return;
            PdfOcrService.DefaultLanguageTag = effX;
        }
        try
        {
            await RunBusyAsync("Exporting to Excel...", async ct =>
            {
                byte[] srcBytes = await Task.Run(() => eng.RawBytes, ct);
                await PdfConverterService.ExportToExcelAsync(srcBytes, pwd, outPath, dlg.SelectedPages, dlg.SingleCombinedSheet, dlg.UseOcrForScanned, progress, ct);
            });
            SyncWindowTitle();
            PromptOpenExportedFile(outPath, "Export to Excel Complete", $"Exported Excel workbook:\n{outPath}");
        }
        catch (OperationCanceledException)
        {
            SyncWindowTitle();
            _activeView.ShowToast("Excel export cancelled");
        }
        catch (Exception ex)
        {
            SyncWindowTitle();
            AppLogger.Error("Convert", "Export to Excel failed", ex);
            MessageBox.Show(this, $"Excel export failed: {ex.Message}", "Export to Excel Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            PdfOcrService.DefaultLanguageTag = prevLangX;
        }
    }

    private async void ExportPowerPoint_Click(object sender, RoutedEventArgs e)
        => await RunExtendedExportAsync(ExtendedExportKind.PowerPoint, "pptx", "PowerPoint Presentation (*.pptx)|*.pptx", ".pptx");

    private async void ExportHtml_Click(object sender, RoutedEventArgs e)
        => await RunExtendedExportAsync(ExtendedExportKind.Html, "html", "HTML Web Page (*.html)|*.html", ".html");

    private async void ExportMarkdown_Click(object sender, RoutedEventArgs e)
        => await RunExtendedExportAsync(ExtendedExportKind.Markdown, "markdown", "Markdown Document (*.md)|*.md", ".md");

    private async Task RunExtendedExportAsync(ExtendedExportKind kind, string usageKey, string filter, string ext)
    {
        ToolUsageStore.Record(usageKey);
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;

        var dlg = new ExportExtendedDialog(eng.FileName, eng.PageCount, kind) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var saveDlg = new SaveFileDialog
        {
            Filter = filter,
            FileName = Path.GetFileNameWithoutExtension(eng.FileName) + ext,
            DefaultExt = ext
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
        if (saveDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        string outPath = saveDlg.FileName;
        string? pwd = eng.OpenedPassword;
        string label = kind switch { ExtendedExportKind.PowerPoint => "PowerPoint", ExtendedExportKind.Html => "HTML", _ => "Markdown" };
        var progress = new Progress<string>(msg => { if (!_isClosed) { Title = $"{msg} — KoraKagaz"; UpdateTaskProgress(msg); } });

        string prevLang = PdfOcrService.DefaultLanguageTag;
        if (dlg.UseOcrForScanned)
        {
            if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(this, prevLang, out string eff)) return;
            PdfOcrService.DefaultLanguageTag = eff;
        }
        try
        {
            await RunBusyAsync($"Exporting to {label}...", async ct =>
            {
                byte[] srcBytes = await Task.Run(() => eng.RawBytes, ct);
                if (kind == ExtendedExportKind.PowerPoint)
                    await PdfConverterService.ExportToPowerPointAsync(srcBytes, pwd, outPath, dlg.SelectedPages, dlg.UseOcrForScanned, progress, ct);
                else if (kind == ExtendedExportKind.Html)
                    await PdfConverterService.ExportToHtmlAsync(srcBytes, pwd, outPath, dlg.SelectedPages, dlg.UseOcrForScanned, dlg.SecondaryOptionChecked, progress, ct);
                else
                    await PdfConverterService.ExportToMarkdownAsync(srcBytes, pwd, outPath, dlg.SelectedPages, dlg.UseOcrForScanned, dlg.SecondaryOptionChecked, progress, ct);
            });
            SyncWindowTitle();
            PromptOpenExportedFile(outPath, $"Export to {label} Complete", $"Exported {label} file:\n{outPath}");
        }
        catch (OperationCanceledException)
        {
            SyncWindowTitle();
            _activeView.ShowToast($"{label} export cancelled");
        }
        catch (Exception ex)
        {
            SyncWindowTitle();
            AppLogger.Error("Convert", $"Export to {label} failed", ex);
            MessageBox.Show(this, $"{label} export failed: {ex.Message}", $"Export to {label} Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            PdfOcrService.DefaultLanguageTag = prevLang;
        }
    }

    private async void ConvertToPdfA_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("pdfa");
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;

        string? pwd = eng.OpenedPassword;
        PdfAValidationReport current = await Task.Run(() => PdfArchivalService.ValidatePdfA(eng.RawBytes, pwd));
        var dlg = new ConvertToPdfADialog(eng.FileName, current) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        string suffix = dlg.SelectedConformance == PdfAConformance.PdfA1b ? "_PDFA1b.pdf" : "_PDFA2b.pdf";
        var saveDlg = new SaveFileDialog
        {
            Filter = "PDF/A Archival Document (*.pdf)|*.pdf",
            FileName = Path.GetFileNameWithoutExtension(eng.FileName) + suffix,
            DefaultExt = ".pdf"
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
        if (saveDlg.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        string outPath = saveDlg.FileName;
        TabDoc? activeTab = FindTabForEngine(eng);
        bool conflictOther = _tabs.Any(t => !ReferenceEquals(t, activeTab) && string.Equals(t.Engine.FilePath, outPath, StringComparison.OrdinalIgnoreCase))
            || IsFileOpenInOtherWindow(outPath, diskHash: null, out _, out _);
        if (conflictOther)
        {
            MessageBox.Show(this, $"\"{Path.GetFileName(outPath)}\" is currently open in another tab or window.\n\nClose that tab first or choose a different filename.", "File Open Elsewhere", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            byte[] srcBytes = (eng.IsFileBackedStreaming && string.Equals(outPath, eng.FilePath, StringComparison.OrdinalIgnoreCase))
                ? eng.DetachFileStreamForOverwrite()
                : eng.RawBytes;
            PdfAValidationReport verified = await RunBusyTaskAsync("Converting to PDF/A...", ct =>
            {
                byte[] pdfaBytes = PdfArchivalService.ConvertToPdfA(srcBytes, pwd, dlg.SelectedConformance, dlg.FlattenAnnotations, Path.GetFileNameWithoutExtension(eng.FileName));
                ct.ThrowIfCancellationRequested();
                PdfOperations.SaveAtomic(outPath, pdfaBytes);
                return PdfArchivalService.ValidatePdfA(pdfaBytes);
            });
            PromptOpenExportedFile(
                outPath,
                "PDF/A Archival Conversion Complete",
                $"Saved PDF/A archival copy:\n{outPath}\n\nVerification: {verified.Summary}",
                openInKoraKagaz: true,
                icon: verified.IsCompliant ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
            _activeView.ShowToast("PDF/A conversion cancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Archive", "Convert to PDF/A failed", ex);
            MessageBox.Show(this, $"PDF/A conversion failed: {ex.Message}", "PDF/A Conversion Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PromptOpenExportedFile(
        string outPath,
        string title,
        string summaryMessage,
        bool openInKoraKagaz = false,
        MessageBoxImage icon = MessageBoxImage.Information)
    {
        string question = openInKoraKagaz
            ? $"{summaryMessage}\n\nOpen the saved PDF in KoraKagaz now?"
            : $"{summaryMessage}\n\nOpen the exported file now?";
        if (MessageBox.Show(this, question, title, MessageBoxButton.YesNo, icon) == MessageBoxResult.Yes && File.Exists(outPath))
        {
            if (openInKoraKagaz)
            {
                OpenPdfFile(outPath);
            }
            else
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(outPath) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("Convert", "Could not launch exported file", ex.Message);
                }
            }
        }
    }
}
