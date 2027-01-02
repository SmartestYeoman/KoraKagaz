using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace KoraKagaz;

public partial class MainWindow
{
    // -----------------------------------------------------------------------
    // Async Event Safety Helpers
    // -----------------------------------------------------------------------

    private void RunUiAction(string category, string operation, Func<Task> action)
        => AsyncSafe.FireAndForget(action, category, operation, ex =>
        {
            if (!_isClosed)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_isClosed)
                        SayFailed($"{operation} did not work", ex.Plain());
                });
            }
        });

    private void ReportAsyncEventFailure(string category, string operation, Exception ex)
    {
        AppLogger.Error(category, $"{operation} failed", ex);
        if (!_isClosed)
            SayFailed($"{operation} did not work", ex.Plain());
    }

    // -----------------------------------------------------------------------
    // Document Tools Workflows
    // -----------------------------------------------------------------------

    private async Task InsertPagesIntoViewAsync(PdfViewControl view, int insertAtZeroBasedIndex)
    {
        PdfEngine? targetEng = Settled(view);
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
                MessageBox.Show(this, $"Could not insert pages: {ex.Plain()}", "Insert Pages", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private async Task ExtractSpecificPagesFromViewAsync(PdfViewControl view, List<int> zeroBasedPages)
    {
        PdfEngine? eng = Settled(view);
        if (eng is null || zeroBasedPages.Count == 0) return;
        var saveDlg = new SaveFileDialog
        {
            Filter = "PDF Documents (*.pdf)|*.pdf",
            FileName = Path.GetFileNameWithoutExtension(eng.FileName) + "_extracted.pdf",
            DefaultExt = ".pdf"
        };
        DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
        if (Outside.Choose(saveDlg, this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);
        string outPath = saveDlg.FileName;
        string? pwd = eng.OpenedPassword;
        List<int> pages = [.. zeroBasedPages];
        Func<byte[], byte[]> likeSource = ProtectedLike(eng);
        try
        {
            await RunBusyTaskAsync($"Extracting {Words.N(pages.Count, "page")}...", () =>
            {
                byte[] extracted = PdfOperations.ExtractPages(eng.RawBytes, pwd, pages);
                PdfOperations.SaveAtomic(outPath, likeSource(extracted));
                return true;
            });
            OpenPdfFile(outPath);
        }
        catch (Exception ex)
        {
            AppLogger.Error("OrganizeGrid", "Extract failed", ex);
            MessageBox.Show(this, $"Extraction failed: {ex.Plain()}", "Extract Pages", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ExtractPagesFromViewAsync(PdfViewControl view, int defaultOneBasedPage)
    {
        PdfEngine? eng = Settled(view);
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
        if (Outside.Choose(saveDlg, this) != true) return;
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        string outPath = saveDlg.FileName;
        string? pwd = eng.OpenedPassword;
        List<int> selected = [.. dlg.SelectedPageIndices];
        Func<byte[], byte[]> likeSource = ProtectedLike(eng);
        try
        {
            await RunBusyTaskAsync($"Extracting {Words.N(selected.Count, "page")}...", () =>
            {
                byte[] extracted = PdfOperations.ExtractPages(eng.RawBytes, pwd, selected);
                PdfOperations.SaveAtomic(outPath, likeSource(extracted));
                return true;
            });
            OpenPdfFile(outPath);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Extract", "Extract failed", ex);
            MessageBox.Show(this, $"Extraction failed: {ex.Plain()}", "Extract Pages", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void MergePdfs_Click(object sender, RoutedEventArgs e) => ShowMergeDialog(null);

    private async void ShowMergeDialog(string[]? files)
    {
        try
        {
            ToolUsageStore.Record("merge");
            var tabEngines = _tabs.Select(t => t.Engine).ToList();
            var openList = await RunBusyTaskAsync("Preparing open tabs for merge...", () =>
                tabEngines.Select(eng => (eng.FileName, eng.FilePath, eng.RawBytes, eng.OpenedPassword, eng.PageCount)).ToList());

            string? mergedOutPath = null;
            bool wasProtected = false;
            var dlg = new MergeDialog(openList) { Owner = this };
            if (files is not null) dlg.Loaded += (_, _) => dlg.AddPaths(files);
            dlg.ExecuteInDialogAsync = async (d, ctx) =>
            {
                if (d.ResultSources.Count == 0) return false;
                var saveDlg = new SaveFileDialog
                {
                    Filter = "PDF Documents (*.pdf)|*.pdf",
                    FileName = "Merged.pdf",
                    DefaultExt = ".pdf"
                };
                DialogPathMemory.ApplySaveDirectory(saveDlg);
                if (Outside.Choose(saveDlg, ctx.Dialog) != true) return false;
                DialogPathMemory.RememberSavePath(saveDlg.FileName);

                var sources = d.ResultSources.ToList();
                var pagePlan = d.ResultPagePlan?.ToList();
                string outPath = saveDlg.FileName;
                try
                {
                    await ctx.Shell.RunInDialogAsync("Merging PDFs...", async (report, ct) =>
                    {
                        var mergeProg = new Progress<(int Done, int Total, string Label)>(p =>
                            report(p.Label, p.Done * 100.0 / Math.Max(1, p.Total)));
                        await Task.Run(() =>
                        {
                            byte[] merged = pagePlan is { Count: > 0 }
                                ? PdfOperations.MergePages(sources, pagePlan, mergeProg, ct)
                                : PdfOperations.Merge(sources, ct);
                            ct.ThrowIfCancellationRequested();
                            report("Saving merged PDF...", 98);
                            PdfOperations.SaveAtomic(outPath, merged);
                        }, ct);
                        return true;
                    }, $"Combining {Words.N(sources.Count, "PDF file")}...");
                    mergedOutPath = outPath;
                    wasProtected = sources.Any(f => !string.IsNullOrEmpty(f.Password));
                    return true;
                }
                catch (OperationCanceledException)
                {
                    _activeView.ShowToast("Merge cancelled");
                    return false;
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Merge", "Merge operation failed", ex);
                    MessageBox.Show(ctx.Dialog, $"Merge failed: {ex.Plain()}", "Merge PDFs", MessageBoxButton.OK, MessageBoxImage.Error);
                    return false;
                }
            };
            if (!await ShowToolAsync(dlg, null) || string.IsNullOrEmpty(mergedOutPath)) return;
            OpenPdfFile(mergedOutPath);
            if (wasProtected) SayUnprotected(mergedOutPath);
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("Merge", "Merge PDFs", ex);
        }
    }

    private PdfEngine? AcquireEngineForTool(string pickTitle, out bool isStandalone)
    {
        if (!_showingHome && Settled(_activeView) is PdfEngine active)
        {
            isStandalone = false;
            return active;
        }

        string? picked = PickPdfFile(pickTitle);
        if (picked is null)
        {
            isStandalone = false;
            return null;
        }

        PdfEngine? standalone = TryOpenWithPasswordPrompt(picked);
        isStandalone = standalone is not null;
        return standalone;
    }

    private void SplitPdf_Click(object sender, RoutedEventArgs e)
        => RunUiAction("Tools", "Split PDF", () => SplitPdfAsync(sender, e));

    private async Task SplitPdfAsync(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("split");
        PdfEngine? eng = AcquireEngineForTool("Select PDF to Split", out bool isStandalone);
        if (eng is null) return;
        try
        {
            int splitCount = 0;
            string? splitFirstFile = null;
            string splitOutDir = string.Empty;
            var dlg = new SplitDialog(eng.FileName, eng.PageCount, eng.FileLength, eng) { Owner = this };
            dlg.ExecuteInDialogAsync = async (d, ctx) =>
            {
                string? candidateDir = Path.GetDirectoryName(eng.FilePath);
                string initDir = (!string.IsNullOrEmpty(candidateDir) && Directory.Exists(candidateDir))
                    ? candidateDir
                    : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

                var folderDlg = new OpenFolderDialog { Title = "Choose Output Folder for Split PDFs" };
                DialogPathMemory.ApplyOutputFolder(folderDlg, initDir);
                if (Outside.Choose(folderDlg, ctx.Dialog) != true) return false;
                DialogPathMemory.RememberOutputFolder(folderDlg.FolderName);

                string outDir = folderDlg.FolderName;
                string baseName = Path.GetFileNameWithoutExtension(eng.FileName);
                string? pwd = eng.OpenedPassword;
                SplitMode mode = d.SelectedMode;
                string rangeExpr = d.RangeExpression;
                int pagesPerChunk = d.PagesPerChunk;
                double maxMb = d.MaxSizeMb;
                Func<byte[], byte[]> likeSource = ProtectedLike(eng);
                if (IsProtected(eng)) maxMb *= 0.98; // the protection takes some room of its own

                try
                {
                    (int count, string? firstFile) = await ctx.Shell.RunInDialogAsync("Splitting PDF...", async (report, ct) =>
                    {
                        return await Task.Run(() =>
                        {
                            report("Reading source PDF...", 10);
                            byte[] srcBytes = eng.RawBytes;
                            report("Building split parts...", 35);
                            List<SplitPart> parts = mode switch
                            {
                                SplitMode.ByRanges => PdfOperations.SplitByRanges(srcBytes, pwd, rangeExpr, ct),
                                SplitMode.EveryNPages => PdfOperations.SplitEveryNPages(srcBytes, pwd, pagesPerChunk, ct),
                                SplitMode.ByMaxSizeMb => PdfOperations.SplitByMaxSize(srcBytes, pwd, (long)(maxMb * 1024 * 1024), ct),
                                _ => []
                            };
                            string? first = null;
                            string[] paths = SafeFile.FreePaths(outDir, [.. parts.Select((p, i) => $"{baseName}_part{i + 1}_{p.Label}.pdf")]);
                            for (int i = 0; i < parts.Count; i++)
                            {
                                ct.ThrowIfCancellationRequested();
                                report($"Writing part {i + 1} of {parts.Count}...", 50 + (i * 50.0 / Math.Max(1, parts.Count)));
                                string outPath = paths[i];
                                PdfOperations.SaveAtomic(outPath, likeSource(parts[i].Bytes));
                                first ??= outPath;
                            }
                            return (parts.Count, first);
                        }, ct);
                    }, $"Splitting {eng.FileName}...");
                    splitCount = count;
                    splitFirstFile = firstFile;
                    splitOutDir = outDir;
                    return true;
                }
                catch (OperationCanceledException)
                {
                    _activeView.ShowToast("Split cancelled");
                    return false;
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Split", "Split operation failed", ex);
                    MessageBox.Show(ctx.Dialog, $"Split failed: {ex.Plain()}", "Split PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                    return false;
                }
            };
            TabDoc? tab = FindTabForEngine(eng);
            if (!await ShowToolAsync(dlg, eng, saysItself: true)) return;
            if (splitFirstFile is not null) NoteSaved(splitCount == 1 ? splitFirstFile : splitOutDir, "Split into " + Words.N(splitCount, "file"), "Saved in " + splitOutDir, tab, dlg, SplitPdf_Click, folderOnly: splitCount > 1);
            else MessageBox.Show(this, "No file was made: these pages are not in the document.", "Split PDF", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (isStandalone) eng.Dispose();
        }
    }

    private void CompressPdf_Click(object sender, RoutedEventArgs e)
        => RunUiAction("Tools", "Compress PDF", () => CompressPdfAsync(sender, e));

    private async Task CompressPdfAsync(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("compress");
        PdfEngine? eng = AcquireEngineForTool("Select PDF to Compress", out bool isStandalone);
        if (eng is null) return;
        try
        {
            bool wasSigned = eng.SignatureCount > 0;
            if (wasSigned)
            {
                MessageBoxResult sigWarn = MessageBox.Show(
                    this,
                    $"Warning: \"{eng.FileName}\" contains {Words.N(eng.SignatureCount, "digital signature")}.\n\nCompressing a digitally signed PDF rewrites its internal structure and cryptographically invalidates all existing digital signatures.\n\nDo you want to continue and save a separate compressed copy?",
                    "Compressing Digitally Signed PDF",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (sigWarn != MessageBoxResult.Yes) return;
            }

            int previewPageIdx = isStandalone ? 0 : Math.Max(0, _activeView.CurrentPage - 1);
            CompressResult? compressResult = null;
            string compressOutPath = string.Empty;
            string compressExtraNote = string.Empty;
            bool compressMissed = false;
            var dlg = new CompressDialog(eng.FileName, eng.FileLength, eng, previewPageIdx) { Owner = this };
            dlg.ExecuteInDialogAsync = async (d, ctx) =>
            {
                var saveDlg = new SaveFileDialog
                {
                    Filter = "PDF Documents (*.pdf)|*.pdf",
                    FileName = Path.GetFileNameWithoutExtension(eng.FileName) + "_compressed.pdf",
                    DefaultExt = ".pdf"
                };
                DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
                if (Outside.Choose(saveDlg, ctx.Dialog, eng) != true) return false;
                DialogPathMemory.RememberSavePath(saveDlg.FileName);

                string outPath = saveDlg.FileName;
                if (wasSigned && string.Equals(outPath, eng.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    MessageBoxResult owSigned = MessageBox.Show(
                        ctx.Dialog,
                        $"You selected the original signed file \"{eng.FileName}\".\n\nOverwriting it will permanently destroy the digital signatures of the original file.\n\nOverwrite the signed original anyway?",
                        "Overwrite Signed Original?",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning,
                        MessageBoxResult.No);
                    if (owSigned != MessageBoxResult.Yes) return false;
                }


                string? pwd = eng.OpenedPassword;
                Func<byte[], byte[]> likeSource = ProtectedLike(eng);
                bool closed = IsProtected(eng);
                CompressPreset preset = d.SelectedPreset;
                double targetMb = d.TargetSizeMb;

                try
                {
                    byte[] srcBytes = (eng.HasOpenFileLock && string.Equals(outPath, eng.FilePath, StringComparison.OrdinalIgnoreCase))
                        ? eng.DetachFileStreamForOverwrite()
                        : eng.RawBytes;

                    string extraNote = string.Empty;
                    CompressResult res = await ctx.Shell.RunInDialogAsync("Compressing PDF...", async (report, ct) =>
                    {
                        var prog = new Progress<string>(msg => report(msg, null));
                        return await Task.Run(() =>
                        {
                            CompressResult r;
                            if (preset == CompressPreset.TargetSizeMb)
                            {
                                long capBytes = (long)Math.Round(targetMb * 1024.0 * 1024.0 * (closed ? 0.98 : 1)); // the protection takes some room of its own
                                TargetCompressResult tr = PdfOperations.CompressToTargetSize(srcBytes, pwd, capBytes, minReadableDpi: 96, allowRasterFallback: true, progress: prog, ct: ct);
                                compressMissed = !tr.MetTarget;
                                extraNote = tr.MetTarget
                                    ? $"\nBelow {targetMb:0.##} MB, " + (tr.AppliedDpi == 0 ? "nothing in it looks different." : $"text stays text, pictures have {tr.AppliedDpi} DPI.")
                                    : $"\n{targetMb:0.##} MB cannot be reached without making the text unreadable. This is the smallest good version.";
                                r = new CompressResult(tr.Bytes, tr.OriginalBytes, tr.CompressedBytes);
                            }
                            else
                            {
                                report(preset == CompressPreset.Lossless ? "Deduplicating shared streams & running lossless compaction..." : "Deduplicating streams & optimizing embedded images...", null);
                                r = preset switch
                                {
                                    CompressPreset.Lossless => PdfOperations.CompressLossless(srcBytes, pwd, ct),
                                    CompressPreset.Balanced150Dpi => PdfOperations.CompressSmart(srcBytes, pwd, targetDpi: 150, jpegQuality: 72, ct, prog),
                                    CompressPreset.Smallest110Dpi => PdfOperations.CompressSmart(srcBytes, pwd, targetDpi: 110, jpegQuality: 60, ct, prog),
                                    _ => PdfOperations.CompressLossless(srcBytes, pwd, ct)
                                };
                            }
                            ct.ThrowIfCancellationRequested();

                            byte[] finalOut = likeSource(r.Bytes);
                            r = new CompressResult(finalOut, r.OriginalBytes, finalOut.LongLength);

                            report("Saving compressed PDF...", 98);
                            PdfOperations.SaveAtomic(outPath, finalOut);
                            return r;
                        }, ct);
                    }, $"Optimizing {eng.FileName}...");

                    compressResult = res;
                    compressOutPath = outPath;
                    compressExtraNote = extraNote;
                    return true;
                }
                catch (OperationCanceledException)
                {
                    _activeView.ShowToast("Compression cancelled");
                    return false;
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Compress", "Compression operation failed", ex);
                    MessageBox.Show(ctx.Dialog, $"Compression failed: {ex.Plain()}", "Compress PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                    return false;
                }
            };
            TabDoc? tab = FindTabForEngine(eng);
            if (!await ShowToolAsync(dlg, eng, saysItself: true) || compressResult is null) return;
            ShowNewContent(compressOutPath, eng.OpenedPassword);

            bool smaller = compressResult.CompressedBytes < compressResult.OriginalBytes;
            NoteSaved(compressOutPath, smaller ? $"Compressed, {(1.0 - (double)compressResult.CompressedBytes / compressResult.OriginalBytes) * 100:0}% smaller" : "Already as small as it gets",
                $"{PdfOperations.FormatSizeShort(compressResult.OriginalBytes)} → {PdfOperations.FormatSizeShort(compressResult.CompressedBytes)}{compressExtraNote.Replace("\n", " · ")}", tab, dlg, CompressPdf_Click, stays: compressMissed);
        }
        finally
        {
            if (isStandalone) eng.Dispose();
        }
    }

    private async void SecurityPdf_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ToolUsageStore.Record("security");
            PdfEngine? eng = Settled(_activeView);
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
            if (Outside.Choose(saveDlg, this, eng) != true) return;
            DialogPathMemory.RememberSavePath(saveDlg.FileName);

            string outPath = saveDlg.FileName;

            string? pwd = eng.OpenedPassword;
            string userPwd = dlg.UserPassword, ownerPwd = dlg.OwnerPassword;
            bool allowPrint = dlg.AllowPrint, allowCopy = dlg.AllowCopy, allowModify = dlg.AllowModify;
            byte[] srcBytes = (eng.HasOpenFileLock && string.Equals(outPath, eng.FilePath, StringComparison.OrdinalIgnoreCase))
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
            string signedNote = SignatureNote(eng);
            ShowNewContent(outPath, unlock ? null : string.IsNullOrEmpty(userPwd) ? ownerPwd : userPwd);

            ShowToolNote(unlock ? "Saved without a password" : "Saved with a password", Path.GetFileName(outPath) + "." + signedNote, stays: signedNote.Length > 0, null,
                ("Show in folder", () => ShowInFolder(outPath)), ("Open", () => OpenMade(outPath, true)));
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("Security", "PDF Security", ex);
        }
    }


    // -----------------------------------------------------------------------
    // Page Prep Workflows
    // -----------------------------------------------------------------------

    private async void HeaderFooter_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PdfEngine? eng = Settled(_activeView);
            if (eng is null) return;
            var dlg = new HeaderFooterDialog(eng.FileName, eng.PageCount, eng, _activeView.CurrentPage - 1) { Owner = this };
            if (dlg.ShowDialog() != true || dlg.ResultOptions is null) return;

            string? pwd = eng.OpenedPassword;
            HeaderFooterOptions opts = dlg.ResultOptions;
            byte[] updated = await RunBusyTaskAsync("Applying headers / footers...", ct => PdfOperations.AddHeadersFootersOrBates(eng.RawBytes, pwd, opts, ct));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: "Headers & Footers"))
                _activeView.ShowToast($"Applied headers/footers to {Words.N(opts.PageIndices.Count, "page")} — Ctrl+S to save");
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("PagePrep", "Headers & Footers", ex);
        }
    }

    private async void Watermark_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PdfEngine? eng = Settled(_activeView);
            if (eng is null) return;
            var dlg = new WatermarkDialog(eng, _activeView.CurrentPage - 1) { Owner = this };
            if (dlg.ShowDialog() != true || dlg.ResultOptions is null) return;

            string? pwd = eng.OpenedPassword;
            WatermarkOptions opts = dlg.ResultOptions;
            byte[] updated = await RunBusyTaskAsync("Applying watermark...", ct => PdfOperations.AddWatermark(eng.RawBytes, pwd, opts, ct));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: "Add Watermark"))
                _activeView.ShowToast($"Applied \"{opts.Text}\" watermark to {Words.N(opts.PageIndices.Count, "page")} — Ctrl+S to save");
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("PagePrep", "Add Watermark", ex);
        }
    }

    private async void CropPages_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PdfEngine? eng = Settled(_activeView);
            if (eng is null) return;
            var dlg = new CropPagesDialog(eng, _activeView.CurrentPage - 1) { Owner = this };
            if (dlg.ShowDialog() != true || dlg.TargetPages.Count == 0) return;

            string? pwd = eng.OpenedPassword;
            var targets = dlg.TargetPages;
            bool reset = dlg.ResetCropRequested;
            double tl = dlg.TrimLeftPt, tt = dlg.TrimTopPt, tr = dlg.TrimRightPt, tb = dlg.TrimBottomPt;
            byte[] updated = await RunBusyTaskAsync(reset ? "Resetting crop..." : "Cropping pages...", () => PdfOperations.CropPages(eng.RawBytes, pwd, targets, tl, tt, tr, tb, reset));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: reset ? "Reset Crop" : "Crop Pages"))
                _activeView.ShowToast($"{(reset ? "Reset crop on" : "Cropped")} {Words.N(targets.Count, "page")} — Ctrl+S to save");
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("PagePrep", "Crop Pages", ex);
        }
    }

    private async void FlattenAnnotations_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PdfEngine? eng = Settled(_activeView);
            if (eng is null) return;
            // Asked of the document itself: the page view reads them in the background and may not be ready yet
            var (annotCount, fieldCount) = await Task.Run(() => (eng.ReadAllAnnotations().Count, eng.ReadFormFields().Count));
            if (annotCount + fieldCount == 0)
            {
                MessageBox.Show(this, "This document has no notes, drawings or form fields.", "Make Notes and Forms Permanent", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string what = string.Join(" and ", new[] { annotCount > 0 ? Words.N(annotCount, "note") : "", fieldCount > 0 ? Words.N(fieldCount, "form field") : "" }.Where(s => s.Length > 0));

            if (MessageBox.Show(
                    this,
                    $"Make {what} a fixed part of the pages?\n\nEverything stays visible, but can no longer be moved, filled in or deleted. Ctrl+Z takes it back until you save.",
                    "Make Notes and Forms Permanent",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            string? pwd = eng.OpenedPassword;
            byte[] flattened = await RunBusyTaskAsync("Making notes and forms permanent...", ct => PdfOperations.FlattenAnnotations(eng.RawBytes, pwd, ct: ct));
            if (ApplyEditToView(_activeView, flattened, expectedEngine: eng, actionLabel: "Make Notes and Forms Permanent"))
                _activeView.ShowToast($"{what} {(annotCount + fieldCount == 1 ? "is" : "are")} now part of the page — Ctrl+S to save");
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("PagePrep", "Make Notes and Forms Permanent", ex);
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
        try
        {
            if (!EnsureViewerActive() || _activeView.Engine is null) return;
            PdfEngine eng = Settled(_activeView)!;
            var dlg = new ManageBookmarksDialog(eng.FileName, eng.PageCount, Math.Max(1, _activeView.CurrentPage), eng.GetBookmarks()) { Owner = this };
            if (dlg.ShowDialog() != true) return;
            string? pwd = eng.OpenedPassword;
            var bms = dlg.ResultBookmarks;
            byte[] updated = await RunBusyTaskAsync("Saving bookmarks...", () => PdfOperations.SaveBookmarks(eng.RawBytes, pwd, bms));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: "Edit Bookmarks"))
                _activeView.ShowToast($"Saved {Words.N(bms.Count, "bookmark")} — Ctrl+S to save");
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("Bookmarks", "Manage Bookmarks", ex);
        }
    }

    private void NormalizeDeskew_Click(object sender, RoutedEventArgs e)
        => RunUiAction("Tools", "Straighten Scans", () => NormalizeDeskewAsync(sender, e));

    private async Task NormalizeDeskewAsync(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        PdfEngine eng = Settled(_activeView)!;
        byte[]? normalizedBytes = null;
        string fileName = eng.FileName;
        var dlg = new NormalizeDeskewDialog(eng.FileName, eng.PageCount, eng, _activeView.CurrentPage - 1) { Owner = this };
        dlg.ExecuteInDialogAsync = async (d, ctx) =>
        {
            bool doA4 = d.NormalizeToA4;
            bool doDeskew = d.AutoDeskewScans;
            bool doContrast = d.EnhanceScanContrast;
            List<int> pages = d.TargetPageIndices;
            string? pwd = eng.OpenedPassword;
            try
            {
                normalizedBytes = await ctx.Shell.RunInDialogAsync("Cleaning up pages...", async (report, ct) =>
                    await Task.Run(() => PdfOperations.NormalizeAndDeskewPdf(eng.RawBytes, pwd, doA4, doDeskew, pages, doContrast, ct), ct),
                    $"Processing {Words.N(pages.Count, "page")}...");
                return true;
            }
            catch (OperationCanceledException)
            {
                _activeView.ShowToast("Page cleaning cancelled");
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Error("PagePrep", "NormalizeAndDeskewPdf failed", ex);
                MessageBox.Show(ctx.Dialog, $"The pages could not be cleaned up: {ex.Plain()}", "Straighten Scans", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        };
        TabDoc? tab = FindTabForEngine(eng);
        if (!await ShowToolAsync(dlg, eng, resultNotSaved: true) || normalizedBytes is null) return;
        if (tab is not null && ReferenceEquals(tab.Engine, eng) && normalizedBytes.AsSpan().SequenceEqual(eng.RawBytes))
        {
            NoteUnchanged("Nothing to straighten", $"The pages of {fileName} are in order already", tab, dlg, NormalizeDeskew_Click);
            return;
        }
        if (TakeResult(eng, fileName, normalizedBytes, "straightened") && tab is not null)
            NoteApplied(tab, "Pages straightened", $"In {fileName}, not saved yet", dlg, NormalizeDeskew_Click);
    }

    private void ManageLinks_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        PdfEngine eng = Settled(_activeView)!;
        var selBox = _activeView.GetPrimarySelectionBox();
        int curPgIdx = selBox is { } sb
            ? Math.Clamp(sb.PageIndex, 0, Math.Max(0, eng.PageCount - 1))
            : Math.Clamp(_activeView.CurrentPage - 1, 0, Math.Max(0, eng.PageCount - 1));
        var dlg = new ManageLinksDialog(eng, curPgIdx, selBox?.Rect, selBox?.SelectedText) { Owner = this };
        dlg.ShowDialog();
        if (dlg.UpdatedPdfBytes is not null && ApplyEditToView(_activeView, dlg.UpdatedPdfBytes, curPgIdx, expectedEngine: eng, actionLabel: "Edit Hyperlinks"))
        {
            _activeView.ShowToast("Hyperlinks updated — hover or click links to follow, Ctrl+S to save");
        }
        if (dlg.JumpToPageRequested is int jumpPage)
            _activeView.ScrollToPage(jumpPage);
    }

    private async void FormDesigner_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!EnsureViewerActive() || _activeView.Engine is null) return;
            PdfEngine eng = Settled(_activeView)!;
            var dlg = new FormDesignerDialog(eng, Math.Max(1, _activeView.CurrentPage)) { Owner = this };
            if (dlg.ShowDialog() != true || dlg.DesignedFields.Count == 0) return;
            string? pwd = eng.OpenedPassword;
            var fields = dlg.DesignedFields;
            byte[] updated = await RunBusyTaskAsync("Embedding form fields...", () => PdfFormService.AddFormFieldsToPdf(eng.RawBytes, pwd, fields));
            if (ApplyEditToView(_activeView, updated, expectedEngine: eng, actionLabel: "Add Form Fields"))
                _activeView.ShowToast($"{fields.Count} form fields added — Ctrl+S to save");
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("Forms", "Form Designer", ex);
        }
    }

    /// <summary>After work on several files: each one that was not done, or not as expected, with its reason.</summary>
    private void ShowProblems(string title, string outcome, List<string> problems)
    {
        if (problems.Count == 0) return;
        string more = problems.Count > 15 ? $"\n... and {problems.Count - 15} more" : "";
        MessageBox.Show(this, $"{outcome}.\n\n{string.Join("\n", problems.Take(15))}{more}", title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OfficeToPdf_Click(object sender, RoutedEventArgs e)
        => RunUiAction("Tools", "Office to PDF", () => OfficeToPdfAsync(sender, e));

    private async Task OfficeToPdfAsync(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("office_to_pdf");
        var dlg = new OfficeToPdfDialog { Owner = this };
        if (!await ShowToolAsync(dlg)) return;
        ShowProblems("Office to PDF", dlg.Outcome, dlg.Problems);
        if (dlg.OpenAfterConvert)
        {
            foreach (string pdfPath in dlg.GeneratedPdfPaths.Take(5))
                if (File.Exists(pdfPath)) OpenPdfFile(pdfPath);
            if (dlg.GeneratedPdfPaths.Count > 5)
                ShowToolNote($"{dlg.GeneratedPdfPaths.Count} PDFs made", $"The first 5 are open. All of them are in {Path.GetDirectoryName(dlg.GeneratedPdfPaths[0])}", stays: false, null, ("Open folder", () => Outside.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{Path.GetDirectoryName(dlg.GeneratedPdfPaths[0])}\"") { UseShellExecute = true })));
        }
    }

    private async void BatchStudio_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("batch_studio");
        var dlg = new BatchStudioDialog { Owner = this };
        try
        {
            if (!await ShowToolAsync(dlg)) return;
            ShowProblems("Many Files at Once", dlg.Outcome, dlg.Problems);
            if (dlg.OutputFolder is not { } folder) return;
            var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(folder);
            Outside.Start(psi);
            _activeView.ShowToast(dlg.Outcome);
        }
        catch (Exception ex) { AppLogger.Warn("Batch", "Could not open the output folder", ex.Message); }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        bool prevDark = _isDark;
        var dlg = new SettingsDialog(
            _defaultSaveAsCopy,
            OpenEachPdfInNewWindow,
            ConfirmSafeShutdownForUpdate,
            _backupBeforeOverwrite,
            PdfEngine.LockOpenFilesAgainstDelete,
            _uxState) { Owner = this };
        if (dlg.ShowDialog() != true)
        {
            if (KoraKagazTheme.IsDark != prevDark)
                KoraKagazTheme.Apply(prevDark);
            return;
        }

        _uxState = _uxState with
        {
            WorkspaceMode = dlg.SelectedWorkspaceMode,
            UserDisplayName = dlg.SelectedUserDisplayName,
            PromptOnCloseMultipleTabs = dlg.SelectedPromptOnCloseMultipleTabs,
            HighClaritySupersampling = dlg.SelectedHighClaritySupersampling
        };
        bool prevHighClarity = PdfViewControl.HighClaritySupersampling;
        PdfViewControl.HighClaritySupersampling = dlg.SelectedHighClaritySupersampling;
        if (prevHighClarity != dlg.SelectedHighClaritySupersampling)
        {
            PrimaryView.InvalidateRenderedPagesForClarityChange();
            if (_splitEnabled) SplitView.InvalidateRenderedPagesForClarityChange();
        }
        UpdateHomeGreeting();

        if (_isDark != dlg.SelectedDarkTheme)
        {
            _isDark = dlg.SelectedDarkTheme;
            ApplyStudioVisualTheme();
            RebuildTabStrip();
            UpdatePaneFocusIndicators();
            PrimaryView.RefreshThemeBrushes();
            SplitView.RefreshThemeBrushes();
            RebuildRecentList();
            RebuildToolsSidebar(ToolsSearchBox?.Text ?? string.Empty);
        }
        ApplyWorkspaceModeUi(animate: false);

        PdfOcrService.DefaultLanguageTag = dlg.SelectedOcrLanguageTag;
        PdfViewControl.PageCacheBudget = dlg.SelectedPageCacheBudget;
        SessionRecoveryStore.Enabled = dlg.SelectedCrashRecovery;
        _defaultSaveAsCopy = dlg.SelectedDefaultSaveAsCopy;
        _backupBeforeOverwrite = dlg.SelectedBackupBeforeOverwrite;
        bool prevLockOpen = PdfEngine.LockOpenFilesAgainstDelete;
        PdfEngine.LockOpenFilesAgainstDelete = dlg.SelectedLockOpenFilesAgainstDelete;
        if (prevLockOpen != PdfEngine.LockOpenFilesAgainstDelete)
        {
            foreach (TabDoc t in _tabs)
            {
                if (PdfEngine.LockOpenFilesAgainstDelete) t.Engine.ReacquireOpenFileLock();
                else t.Engine.ReleaseOpenFileLock();
            }
        }
        OpenEachPdfInNewWindow = dlg.SelectedOpenEachPdfInNewWindow;
        PdfViewControl.ShowSidebarByDefault = dlg.SelectedShowSidebarByDefault;
        MotionEffects.ReducedMotion = dlg.SelectedReducedMotion;
        PdfSignatureService.StrictOfflineRevocation = dlg.SelectedStrictOfflineMode;
        PdfSignatureService.AlwaysCheckOnline = dlg.SelectedAlwaysCheckSignatures;
        PrimaryView.UpdateSignedBar();
        SplitView.UpdateSignedBar();
        DependencyUpdaterService.AutoCheckEnabled = dlg.SelectedAutoCheckDeps;
        AppUpdaterService.AutoCheckEnabled = dlg.SelectedAutoCheckAppUpdates;
        AppUpdaterService.IncludePreReleases = dlg.SelectedIncludePreReleases;

        if (!SessionRecoveryStore.Enabled) SessionRecoveryStore.PurgeAll();
        PrimaryView.TrimMemoryCaches();
        if (_splitEnabled) SplitView.TrimMemoryCaches();
        bool kept = PersistAppPreferencesNow();
        SyncToolbar();

        if (dlg.ReplayFirstRunRequested)
        {
            var setup = new FirstRunSetupDialog(_isDark, _uxState.UserDisplayName) { Owner = this };
            if (setup.ShowDialog() == true)
            {
                _uxState = _uxState with
                {
                    UserDisplayName = setup.SelectedUserDisplayName,
                    OnboardingCompleted = true
                };
                AppUpdaterService.AutoCheckEnabled = DependencyUpdaterService.AutoCheckEnabled = setup.SelectedAutoUpdateChecks;
                if (_isDark != setup.SelectedDarkTheme)
                {
                    _isDark = setup.SelectedDarkTheme;
                    ApplyStudioVisualTheme();
                    RebuildTabStrip();
                    PrimaryView.RefreshThemeBrushes();
                    SplitView.RefreshThemeBrushes();
                    RebuildRecentList();
                    RebuildToolsSidebar(ToolsSearchBox?.Text ?? string.Empty);
                }
                UpdateHomeGreeting();
                ApplyWorkspaceModeUi(animate: false);
                PersistAppPreferencesNow();
            }
        }
        else if (dlg.ShowWhatsNewRequested)
        {
            HomeWhatsNew_Click(this, new RoutedEventArgs());
        }
        else
        {
            if (kept) _activeView.ShowToast("Settings saved");
            else SayFailed("Settings could not be stored", "They are used now, but will be gone after you close the app. The disk may be full.");
        }
    }

    private void EnginesAndDependencies_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new EnginesAndDependenciesDialog { Owner = this };
        dlg.ShowDialog();
        NoteParts(DependencyUpdaterService.InspectLocal());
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

    /// <summary>Everything that is kept until the next start. The only list, also for closing: a second one once forgot a setting.</summary>
    private PersistedWindowState StateToKeep()
    {
        bool isMax = WindowState == WindowState.Maximized;
        Rect b = (WindowState != WindowState.Normal && !RestoreBounds.IsEmpty)
            ? RestoreBounds
            : new Rect(Left, Top, ActualWidth, ActualHeight);
        return new PersistedWindowState(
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
            AlwaysCheckSignaturesOnline: PdfSignatureService.AlwaysCheckOnline,
            HomeRecentAsPages: !_homeRecentAsList,
            FirstPageAlone: PdfViewControl.FirstPageAlone,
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
            LastOutputDirectory: DialogPathMemory.LastOutputDirectory,
            BackupBeforeOverwrite: _backupBeforeOverwrite,
            LockOpenFilesAgainstDelete: PdfEngine.LockOpenFilesAgainstDelete,
            WorkspaceMode: _uxState.WorkspaceMode,
            OnboardingCompleted: _uxState.OnboardingCompleted,
            LastSeenWhatsNewVersion: _uxState.LastSeenWhatsNewVersion,
            UserDisplayName: _uxState.UserDisplayName,
            PromptOnCloseMultipleTabs: _uxState.PromptOnCloseMultipleTabs,
            HighClaritySupersampling: _uxState.HighClaritySupersampling);
    }

    /// <summary>False when the settings could not be written.</summary>
    private bool PersistAppPreferencesNow() => !_persistWindowState || _isClosed || IsFullScreen || WindowStateStore.Save(StateToKeep());

    /// <summary>
    /// Says that a new version waits or that a part needs attention: a button on the home screen and one in the bar below the pages.
    /// Never a window of its own, because at the start somebody wants to read a document.
    /// </summary>
    internal void UpdateStatusUpdateBadge(AppUpdateCheckResult? res)
    {
        string? note = res is { IsUpdateAvailable: true, LatestRelease: AppReleaseInfo rel } && !AppUpdaterService.IsVersionSkipped(rel.Version) ? $"Update to {rel.Version}" : null;
        _noteIsParts = note is null && _partsToLookAt is not null;
        if (_noteIsParts) note = _partsToLookAt!.HasRequiredIssue ? "A part is missing" : "Update for a part";
        string tip = _noteIsParts ? _partsToLookAt!.Summary : "A new version of KoraKagaz is there. See what changed and install it when it suits you.";
        StatusUpdateBadgeText.Text = note ?? "";
        HomeNoteBtn.Content = note;
        StatusUpdateBadgeBtn.ToolTip = HomeNoteBtn.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(StatusUpdateBadgeBtn, note ?? "");
        StatusUpdateBadgeBtn.Visibility = HomeNoteBtn.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private DependencyCheckReport? _partsToLookAt;
    private bool _noteIsParts;

    private void HomeNote_Click(object sender, RoutedEventArgs e)
    {
        if (!_noteIsParts) { CheckForAppUpdates_Click(sender, e); return; }
        new EnginesAndDependenciesDialog(_partsToLookAt) { Owner = this }.ShowDialog();
        NoteParts(DependencyUpdaterService.InspectLocal());
        SyncToolbar();
    }

    internal void NoteParts(DependencyCheckReport report)
    {
        _partsToLookAt = report.HasAnyUpdate ? report : null;
        UpdateStatusUpdateBadge(_cachedAppUpdateResult);
    }

    private void CheckForAppUpdates_Click(object sender, RoutedEventArgs e)
    {
        bool autoCheck = _cachedAppUpdateResult is not { IsUpdateAvailable: true };
        var dlg = new AppUpdateDialog(
            _cachedAppUpdateResult is { IsUpdateAvailable: true } ? _cachedAppUpdateResult : null,
            autoCheckOnOpen: autoCheck,
            confirmBeforeInstall: ConfirmSafeShutdownForUpdate,
            onPreferencesChanged: () => PersistAppPreferencesNow())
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
            if (_isClosed) return;
            if (local.HasRequiredIssue) { NoteParts(local); return; }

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
            if (!_isClosed) NoteParts(online);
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

        List<RecoveryEntry> entries = SessionRecoveryStore.LoadOrphanedEntries();
        if (entries.Count == 0) return;

        string names = string.Join("\n", entries.Take(5).Select(e => $"• {e.FileName} (saved {WindowsDateTime.FormatDateTime(e.SavedUtc.ToLocalTime())})")) + (entries.Count > 5 ? $"\nand {entries.Count - 5} more" : "");
        MessageBoxResult res = MessageBox.Show(
            this,
            $"KoraKagaz found {Words.N(entries.Count, "unsaved document")} from a previous unexpected shutdown:\n\n{names}\n\nRecover them now?",
            "Recover Unsaved Work",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (res == MessageBoxResult.Yes)
        {
            List<string> failedNames;
            try { failedNames = RecoverEntries(entries); }
            catch (Exception ex)
            {
                AppLogger.Error("Recovery", "Could not start crash recovery", ex);
                MessageBox.Show(this, $"Recovery could not start: {ex.Plain()}\n\nYour unsaved work is still on disk. Restart KoraKagaz to try again.", "Recover Unsaved Work", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (failedNames.Count > 0)
            {
                MessageBox.Show(
                    this,
                    $"Could not open {Words.N(failedNames.Count, "recovery snapshot")}:\n• {string.Join("\n• ", failedNames)}\n\nTheir encrypted snapshots have been kept on disk until you retry or purge recovery data in Settings.",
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
                $"Permanently delete the {Words.N(entries.Count, "unsaved recovery snapshot")}? This cannot be undone.\n\nChoose 'No' to keep them; you will be offered recovery again next time.",
                "Discard Unsaved Work?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (discard == MessageBoxResult.Yes)
            {
                // Claim first: another window may have recovered some of these while the question was open.
                try { SessionRecoveryStore.RemoveSnapshots(SessionRecoveryStore.ClaimOrphanedEntries(entries.Select(e => e.Id)).Select(e => e.Id)); }
                catch (Exception ex) { AppLogger.Warn("Recovery", "Could not discard recovery snapshots", ex.Message); }
            }
        }
    }

    /// <summary>Opens orphaned snapshots as modified tabs and returns the names that could not be opened (their snapshots stay on disk).</summary>
    internal List<string> RecoverEntries(IReadOnlyList<RecoveryEntry> entries, string? customDir = null)
    {
            var failedNames = new List<string>();
            foreach (RecoveryEntry ent in SessionRecoveryStore.ClaimOrphanedEntries(entries.Select(e => e.Id), customDir))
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
                    if (eng is null) { failedNames.Add(ent.FileName); SessionRecoveryStore.ReleaseClaim(ent.Id, customDir); continue; }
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
                    SessionRecoveryStore.ReleaseClaim(ent.Id, customDir);
                    AppLogger.Warn("Recovery", $"Could not recover '{ent.FileName}'", ex.Message);
                }
            }
            RebuildTabStrip();
            return failedNames;
    }

    private async void SanitizePdf_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PdfEngine? eng = Settled(_activeView);
            if (eng is null) return;
            PdfMetadataInfo meta = eng.ReadMetadata();
            int bookmarkCount = eng.GetBookmarks().Count;
            (int files, int scripts) = await RunBusyTaskAsync("Looking for hidden data...", () =>
            {
                try { return PdfComposer.CountHidden(PdfComposer.Prepare(eng.RawBytes, eng.OpenedPassword)); }
                catch (InvalidDataException) { return (-1, -1); }
            });
            if (!ReferenceEquals(_activeView.Engine, eng)) return;
            var dlg = new SanitizeDialog(eng.FileName, meta, _activeView.AnnotationCount, bookmarkCount, files, scripts) { Owner = this };
            if (dlg.ShowDialog() != true) return;

            string? pwd = eng.OpenedPassword;
            bool stripMeta = dlg.StripMetadata;
            bool remBm = dlg.RemoveBookmarks;
            bool flat = dlg.FlattenAnnotations, dropFiles = dlg.RemoveAttachments, dropScripts = dlg.RemoveScripts;
            byte[] cleaned = await RunBusyTaskAsync("Cleaning the PDF...", () => PdfOperations.SanitizeDocument(eng.RawBytes, pwd, stripMeta, remBm, flat, dropFiles, dropScripts));
            if (ApplyEditToView(_activeView, cleaned, expectedEngine: eng, actionLabel: "Sanitize Metadata"))
                _activeView.ShowToast("Hidden data removed — Ctrl+S to save");
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("PagePrep", "Sanitize PDF", ex);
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
        RunUiAction("Redact", "Open PII redaction", () => OpenRedactPiiDialogAsync(_activeView, reopenFromStage: _activeView.GetPendingRedactionsSnapshot().Count > 0));
    }

    private async Task OpenRedactPiiDialogAsync(PdfViewControl targetView, bool reopenFromStage)
    {
        PdfEngine? eng = Settled(targetView);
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
            ShowPages();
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
            (byte[] scrubbed, string pageNote, List<string> remainingLeaks, List<string> leakLocations, string notChecked) = await RunBusyTaskAsync($"Applying {Words.N(regions.Count, "permanent redaction")}...", ct =>
            {
                PdfRedaction.RedactionResult done = PdfRedaction.Redact(eng.RawBytes, pwd, regions, ct: ct, terms: burnedTerms);
                byte[] s = done.Pdf;
                ct.ThrowIfCancellationRequested();
                try
                {
                    List<string> leaks = PdfRedaction.VerifyRedactedPdfLeaksDetailed(s, null, burnedTerms, out List<string> locs);
                    return (s, done.Note, leaks, locs, "");
                }
                catch (PdfRedaction.NotCheckedException ex) { return (s, done.Note, new List<string>(), new List<string>(), ex.Message); }
            });

            if (!ApplyEditToView(_activeView, scrubbed, expectedEngine: eng, actionLabel: "Permanent Redaction")) return;
            if (notChecked.Length > 0)
                MessageBox.Show(this, $"{Words.N(regions.Count, "redaction")} applied for good. {pageNote}\n\n{notChecked}\n\nLook through those yourself before you share the file, or use Remove Hidden Data.", "Redaction Not Fully Checked", MessageBoxButton.OK, MessageBoxImage.Warning);
            else if (remainingLeaks.Count > 0)
            {
                string whereText = leakLocations.Count > 0
                    ? $"\n\nDetected in: {string.Join(", ", leakLocations.Take(8))}{(leakLocations.Count > 8 ? $" (+{leakLocations.Count - 8} more)" : "")}"
                    : "";
                MessageBox.Show(
                    this,
                    $"WARNING: Applied {Words.N(regions.Count, "redaction")}, but post-redaction leak verification found {Words.N(remainingLeaks.Count, "redacted term")} still extractable elsewhere in the document.{whereText}\n\nReview and sanitize those locations before sharing this document.",
                    "Redaction Leak Warning",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else
            {
                MessageBox.Show(
                    this,
                    $"{Words.N(regions.Count, "redaction")} applied for good. {pageNote}\n\nNo copies of the redacted terms were found in page text, comments, form fields, bookmarks, or metadata (terms shorter than 4 characters are not checked).\n\nPress Ctrl+S (or Save As) to save.",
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
            MessageBox.Show(this, $"Redaction failed: {ex.Plain()}", "Permanent Redaction", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SignPdf_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("sign");
        OpenSignPdfDialog(_activeView, initialOptions: null);
    }

    private void OpenSignPdfDialog(PdfViewControl targetView, SignatureOptions? initialOptions, UnsignedSigFieldInfo? preselectedUnsignedField = null)
    {
        PdfEngine? eng = Settled(targetView);
        if (eng is null) return;

        int startPage = preselectedUnsignedField is not null
            ? preselectedUnsignedField.PageIndex + 1
            : (initialOptions is not null ? initialOptions.PageIndex + 1 : targetView.CurrentPage);
        var dlg = new SignPdfDialog(eng, startPage, initialOptions, preselectedUnsignedField) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.ResultOptions is null) return;

        if (dlg.PlaceOnPageRequested)
        {
            ShowPages();
            targetView.StartInteractiveSignaturePlacement(dlg.ResultOptions);
            return;
        }

        bool ownsReturnedCert = initialOptions is null || !ReferenceEquals(dlg.ResultOptions.Certificate, initialOptions.Certificate);
        RunUiAction("DSC", "Signing", () => ExecuteSignPdfAsync(targetView, dlg.ResultOptions, disposeCertOnFinish: ownsReturnedCert));
    }

    private async Task ExecuteSignPdfAsync(PdfViewControl view, SignatureOptions opts, bool disposeCertOnFinish = false)
    {
        PdfEngine? eng = Settled(view);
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
        if (Outside.Choose(saveDlg, this, eng) != true)
        {
            if (disposeCertOnFinish) { try { opts.Certificate.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ } }
            return;
        }
        DialogPathMemory.RememberSavePath(saveDlg.FileName);

        string outPath = saveDlg.FileName;

        bool succeeded = false;
        string? missing = null;
        try
        {
            byte[] srcBytes = eng.RawBytes;
            PdfSignatureService.LtvValidationBundle? proofs = opts.EmbedLtvDss
                ? await RunBusyTaskAsync("Asking the issuer of the certificate...", () => PdfSignatureService.GatherProofs(opts)) : null;
            // On the app's own thread, so that the PIN window of a USB token opens in front of the app
            byte[] signedBytes = PdfSignatureService.SignHere(srcBytes, eng.OpenedPassword, opts, proofs, out int place);
            bool stamped = false;
            if (opts.IncludeTimestamp)
                signedBytes = await RunBusyTaskAsync("Fetching the time stamp...", () => PdfSignatureService.WithTimeStamp(signedBytes, place, opts, out stamped));
            missing = PdfSignatureService.MissingFrom(opts, proofs, stamped);
            if (_tabs.FirstOrDefault(t => string.Equals(t.Engine.FilePath, outPath, StringComparison.OrdinalIgnoreCase)) is { } open)
            {
                if (ReferenceEquals(open.Engine, eng) ? !ReferenceEquals(eng.RawBytes, srcBytes) : string.Equals(eng.FilePath, outPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The document was changed while it was being signed. Nothing was saved. Sign it again.");
                if (open.Engine.HasOpenFileLock) open.Engine.DetachFileStreamForOverwrite();
            }
            PdfOperations.SaveAtomic(outPath, signedBytes);
            succeeded = true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("DSC", "Signing failed", ex);
            MessageBox.Show(this, $"Signing failed: {ex.Plain()}", "Digital Signature Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (disposeCertOnFinish) { try { opts.Certificate.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ } }
        }

        if (succeeded && !_isClosed)
        {
            view.CancelSignaturePlacement();
            ShowNewContent(outPath, eng.OpenedPassword);
            OpenPdfFile(outPath);
            ShowToolNote(missing is null ? "Signed" : "Signed, but something is missing", $"Saved as {Path.GetFileName(outPath)}. {missing ?? "Any change after this breaks the signature."}", stays: missing is not null, null, ("Show in folder", () => ShowInFolder(outPath)));
        }
    }

    private void VerifySignatures_Click(object sender, RoutedEventArgs e)
        => RunUiAction("DSC", "Verify signatures", () => OpenVerifySignaturesDialogAsync(_activeView.Engine, -1, goOnline: true));

    /// <param name="goOnline">"Verify Signatures" asks the issuers. Only looking at a signature repeats what is known, unless they were asked already.</param>
    private async Task OpenVerifySignaturesDialogAsync(PdfEngine? eng, int highlightSignatureIndex, bool goOnline)
    {
        if (eng is null) return;
        goOnline = (goOnline || eng.SignaturesCheckedOnline || PdfSignatureService.AlwaysCheckOnline) && !PdfSignatureService.StrictOfflineRevocation;
        try
        {
            string? pwd = eng.OpenedPassword;
            (byte[] raw, List<SignatureVerificationResult> results) = await RunBusyTaskAsync("Verifying digital signatures...", () =>
            {
                byte[] b = eng.RawBytes;
                return (b, PdfSignatureService.VerifySignatures(b, pwd, allowOnlineRevocation: goOnline));
            });
            PrimaryView.ApplyVerifiedSignatures(eng, results, goOnline);
            if (_splitEnabled) SplitView.ApplyVerifiedSignatures(eng, results, goOnline);

            var dlg = new VerifySignaturesDialog(eng.FileName, results, highlightSignatureIndex, allowViewRevision: true, sourcePdfBytes: raw, sourcePassword: pwd, checkedOnline: goOnline) { Owner = this };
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
                string revDir = TempCopies.Folder(TempCopies.Revisions);
                string revPath = Path.Combine(revDir, $"Rev{revSig.Index}_{safeSigner}_{Path.GetFileNameWithoutExtension(eng.FileName)}.pdf");
                SafeFile.WritePdfBytes(revPath, revBytes);
                OpenPdfFile(revPath);
                _activeView.ShowToast($"Viewing exact Revision #{revSig.Index} signed by {revSig.SignerName}");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("DSC", "Signature verification failed", ex);
            MessageBox.Show(this, $"Verification failed: {ex.Plain()}", "Verify Signatures", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OcrPdf_Click(object sender, RoutedEventArgs e)
        => RunUiAction("Tools", "Recognise Text", () => OcrPdfAsync(sender, e));

    private async Task OcrPdfAsync(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("ocr");
        PdfEngine? eng = AcquireEngineForTool("Select PDF for Offline OCR", out bool isStandalone);
        if (eng is null) return;
        try
        {
            bool ocrSearchable = true;
            byte[]? ocrPdfResult = null;
            int ocrCountResult = 0;
            var ocrDoubts = new List<OcrDoubt>();
            string? ocrTextResult = null;
            string fileName = eng.FileName;
            var dlg = new OcrDialog(eng.FileName, eng.PageCount, eng) { Owner = this };
            dlg.ExecuteInDialogAsync = async (d, ctx) =>
            {
                if (d.SelectedPages.Count == 0) return false;
                if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(ctx.Dialog, d.SelectedLanguageTag, out string effectiveLang))
                    return false;

                string? pwd = eng.OpenedPassword;
                bool searchable = d.MakeSearchablePdf;
                var pages = d.SelectedPages;
                bool skipText = d.SkipPagesWithText;
                try
                {
                    if (searchable)
                    {
                        (byte[] updated, int count) = await ctx.Shell.RunInDialogAsync("Running Offline OCR...", async (report, ct) =>
                        {
                            var progress = new Progress<string>(msg => report(msg, null));
                            byte[] srcBytes = await Task.Run(() => eng.RawBytes, ct);
                            ocrDoubts.Clear();
                            return await PdfOcrService.MakeSearchablePdfAsync(srcBytes, pwd, pages, skipText, effectiveLang, progress, ct, ocrDoubts);
                        }, $"Scanning {Words.N(pages.Count, "page")} offline...");
                        ocrSearchable = true;
                        ocrPdfResult = updated;
                        ocrCountResult = count;
                    }
                    else
                    {
                        string text = await ctx.Shell.RunInDialogAsync("Extracting OCR Text...", async (report, ct) =>
                        {
                            var progress = new Progress<string>(msg => report(msg, null));
                            byte[] srcBytes = await Task.Run(() => eng.RawBytes, ct);
                            return await PdfOcrService.ExtractOcrTextAsync(srcBytes, pwd, pages, effectiveLang, progress, ct);
                        }, $"Recognizing text on {Words.N(pages.Count, "page")}...");
                        ocrSearchable = false;
                        ocrTextResult = text;
                    }
                    return true;
                }
                catch (OperationCanceledException)
                {
                    _activeView.ShowToast("OCR cancelled");
                    return false;
                }
                catch (Exception ex)
                {
                    AppLogger.Error("OCR", "OCR operation failed", ex);
                    MessageBox.Show(ctx.Dialog, $"OCR failed: {ex.Plain()}", "OCR Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    return false;
                }
            };
            TabDoc? tab = FindTabForEngine(eng);
            // Text alone, and a file that is not open, need a place to be saved
            if (!await ShowToolAsync(dlg, eng, resultNotSaved: true, asksFirst: () => ocrSearchable ? isStandalone && ocrCountResult > 0 : !string.IsNullOrWhiteSpace(ocrTextResult))) return;

            if (ocrSearchable)
            {
                if (ocrCountResult == 0 || ocrPdfResult is null)
                {
                    NoteUnchanged("No text recognised", "These pages have real text already, or no letters were found", tab, dlg, OcrPdf_Click);
                    return;
                }

                if (isStandalone)
                {
                    var savePdf = new SaveFileDialog
                    {
                        Filter = "PDF Documents (*.pdf)|*.pdf",
                        FileName = Path.GetFileNameWithoutExtension(eng.FileName) + "_searchable.pdf",
                        DefaultExt = ".pdf"
                    };
                    DialogPathMemory.ApplySaveDirectory(savePdf, eng.FilePath);
                    if (Outside.Choose(savePdf, this) != true) return;
                    DialogPathMemory.RememberSavePath(savePdf.FileName);
                    PdfOperations.SaveAtomic(savePdf.FileName, ocrPdfResult);
                    NoteSaved(savePdf.FileName, "Text recognised", $"On {Words.N(ocrCountResult, "page")}{DoubtHint(ocrDoubts.Count)}", null, dlg, OcrPdf_Click, stays: ocrDoubts.Count > 0);
                }
                else if (TakeResult(eng, fileName, ocrPdfResult, "text recognised"))
                {
                    if (tab is null) return;
                    void Compare()
                    {
                        if (!GoToTab(tab)) return;
                        PdfViewControl view = _activeView;
                        PdfEngine? shown = view.Engine;
                        // Another document or a later change may have moved the pages; then the places no longer hold.
                        new OcrDoubtsWindow(ocrDoubts, d =>
                        {
                            if (ReferenceEquals(view.Engine, shown)) view.FocusExternalSearchMatch(new SearchMatch(d.PageIndex, d.Word.Text, [d.Place]));
                            else view.ShowToast("The document has changed since the text was recognised");
                        }) { Owner = this }.Show();
                    }
                    NoteApplied(tab, "Text recognised", $"On {Words.N(ocrCountResult, "page")} of {fileName}, not saved yet{DoubtHint(ocrDoubts.Count)}", dlg, OcrPdf_Click,
                        stays: ocrDoubts.Count > 0, more: ocrDoubts.Count > 0 ? ("Compare numbers", Compare) : null);
                }
            }
            else
            {
                string text = ocrTextResult ?? string.Empty;
                if (string.IsNullOrWhiteSpace(text))
                {
                    NoteUnchanged("No text recognised", "No letters were found on these pages", tab, dlg, OcrPdf_Click);
                    return;
                }
                var saveDlg = new SaveFileDialog
                {
                    Filter = "Text File (*.txt)|*.txt",
                    FileName = Path.GetFileNameWithoutExtension(eng.FileName) + "_ocr.txt",
                    DefaultExt = ".txt"
                };
                DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
                if (Outside.Choose(saveDlg, this) == true)
                {
                    DialogPathMemory.RememberSavePath(saveDlg.FileName);
                    SafeFile.WriteText(saveDlg.FileName, text, System.Text.Encoding.UTF8);
                    NoteSaved(saveDlg.FileName, "Text recognised", $"Saved as {Path.GetFileName(saveDlg.FileName)}", tab, dlg, OcrPdf_Click, openHere: false);
                }
                else
                {
                    if (PdfViewControl.TrySetClipboardText(text))
                        MessageBox.Show(this, $"Copied {text.Length} recognized characters to clipboard.", "OCR Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                    else
                        _activeView.ShowToast("Clipboard is busy — please try copying again");
                }
            }
        }
        finally
        {
            if (isStandalone) eng.Dispose();
        }
    }

    private static string DoubtHint(int count) =>
        count == 0 ? "" : $". {count} number{(count == 1 ? "" : "s")} should be compared with the page";

    private void ExportWord_Click(object sender, RoutedEventArgs e)
        => RunUiAction("Tools", "Export to Word", () => ExportWordAsync(sender, e));

    private async Task ExportWordAsync(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("word");
        PdfEngine? eng = Settled(_activeView);
        if (eng is null) return;

        string? wordOutPath = null;
        var stayed = new HashSet<int>();
        bool recognised = false;
        var dlg = new ExportOfficeDialog(eng.FileName, eng.PageCount, isExcel: false, eng) { Owner = this };
        dlg.ExecuteInDialogAsync = async (d, ctx) =>
        {
            var saveDlg = new SaveFileDialog
            {
                Filter = "Word Document (*.docx)|*.docx",
                FileName = Path.GetFileNameWithoutExtension(eng.FileName) + ".docx",
                DefaultExt = ".docx"
            };
            DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
            if (Outside.Choose(saveDlg, ctx.Dialog) != true) return false;
            DialogPathMemory.RememberSavePath(saveDlg.FileName);

            string outPath = saveDlg.FileName;
            string? pwd = eng.OpenedPassword;
            string prevLangW = PdfOcrService.DefaultLanguageTag;
            if (d.UseOcrForScanned)
            {
                if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(ctx.Dialog, prevLangW, out string effW)) return false;
                PdfOcrService.DefaultLanguageTag = effW;
            }
            try
            {
                await ctx.Shell.RunInDialogAsync("Exporting to Word (.docx)...", async (report, ct) =>
                {
                    var progress = new Progress<string>(msg => report(msg, null));
                    byte[] srcBytes = await Task.Run(() => eng.RawBytes, ct);
                    stayed.Clear();
                    await PdfConverterService.ExportToWordAsync(srcBytes, pwd, outPath, d.SelectedPages, recognised = d.UseOcrForScanned, d.TableStyle, progress, ct, stayed);
                    return true;
                }, $"Converting {Words.N(d.SelectedPages.Count, "page")} to Word...");
                wordOutPath = outPath;
                return true;
            }
            catch (OperationCanceledException)
            {
                _activeView.ShowToast("Word export cancelled");
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Convert", "Export to Word failed", ex);
                MessageBox.Show(ctx.Dialog, $"Word export failed: {ex.Plain()}", "Export to Word Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            finally
            {
                PdfOcrService.DefaultLanguageTag = prevLangW;
            }
        };
        TabDoc? tab = FindTabForEngine(eng);
        if (!await ShowToolAsync(dlg, eng, saysItself: true) || string.IsNullOrEmpty(wordOutPath)) return;
        NoteSaved(wordOutPath, "Saved for Word", $"{Path.GetFileName(wordOutPath)}\n{PdfConverterService.AboutPictures(stayed.Count, recognised)}".Trim(), tab, dlg, ExportWord_Click, openHere: false);
    }

    private void ExportExcel_Click(object sender, RoutedEventArgs e)
        => RunUiAction("Tools", "Export to Excel", () => ExportExcelAsync(sender, e));

    private async Task ExportExcelAsync(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("excel");
        PdfEngine? eng = Settled(_activeView);
        if (eng is null) return;

        string? excelOutPath = null;
        var dlg = new ExportOfficeDialog(eng.FileName, eng.PageCount, isExcel: true, eng) { Owner = this };
        dlg.ExecuteInDialogAsync = async (d, ctx) =>
        {
            var saveDlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = Path.GetFileNameWithoutExtension(eng.FileName) + ".xlsx",
                DefaultExt = ".xlsx"
            };
            DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
            if (Outside.Choose(saveDlg, ctx.Dialog) != true) return false;
            DialogPathMemory.RememberSavePath(saveDlg.FileName);

            string outPath = saveDlg.FileName;
            string? pwd = eng.OpenedPassword;
            string prevLangX = PdfOcrService.DefaultLanguageTag;
            if (d.UseOcrForScanned)
            {
                if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(ctx.Dialog, prevLangX, out string effX)) return false;
                PdfOcrService.DefaultLanguageTag = effX;
            }
            try
            {
                await ctx.Shell.RunInDialogAsync("Exporting to Excel (.xlsx)...", async (report, ct) =>
                {
                    var progress = new Progress<string>(msg => report(msg, null));
                    byte[] srcBytes = await Task.Run(() => eng.RawBytes, ct);
                    await PdfConverterService.ExportToExcelAsync(srcBytes, pwd, outPath, d.SelectedPages, d.SingleCombinedSheet, d.UseOcrForScanned, progress, ct);
                    return true;
                }, $"Extracting tables across {Words.N(d.SelectedPages.Count, "page")}...");
                excelOutPath = outPath;
                return true;
            }
            catch (OperationCanceledException)
            {
                _activeView.ShowToast("Excel export cancelled");
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Convert", "Export to Excel failed", ex);
                MessageBox.Show(ctx.Dialog, $"Excel export failed: {ex.Plain()}", "Export to Excel Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            finally
            {
                PdfOcrService.DefaultLanguageTag = prevLangX;
            }
        };
        TabDoc? tab = FindTabForEngine(eng);
        if (!await ShowToolAsync(dlg, eng, saysItself: true) || string.IsNullOrEmpty(excelOutPath)) return;
        NoteSaved(excelOutPath, "Saved for Excel", Path.GetFileName(excelOutPath), tab, dlg, ExportExcel_Click, openHere: false);
    }

    private void ExportPowerPoint_Click(object sender, RoutedEventArgs e)
        => RunExtendedExport(ExtendedExportKind.PowerPoint, "pptx", "PowerPoint Presentation (*.pptx)|*.pptx", ".pptx");

    private void ExportHtml_Click(object sender, RoutedEventArgs e)
        => RunExtendedExport(ExtendedExportKind.Html, "html", "HTML Web Page (*.html)|*.html", ".html");

    private void ExportMarkdown_Click(object sender, RoutedEventArgs e)
        => RunExtendedExport(ExtendedExportKind.Markdown, "markdown", "Markdown Document (*.md)|*.md", ".md");

    private void RunExtendedExport(ExtendedExportKind kind, string usageKey, string filter, string ext)
        => RunUiAction("Tools", "Export", () => RunExtendedExportAsync(kind, usageKey, filter, ext));

    private async Task RunExtendedExportAsync(ExtendedExportKind kind, string usageKey, string filter, string ext)
    {
        ToolUsageStore.Record(usageKey);
        PdfEngine? eng = Settled(_activeView);
        if (eng is null) return;

        string label = kind switch { ExtendedExportKind.PowerPoint => "PowerPoint", ExtendedExportKind.Html => "HTML", _ => "Markdown" };
        string? extOutPath = null;
        var stayed = new HashSet<int>();
        bool recognised = false;
        var dlg = new ExportExtendedDialog(eng.FileName, eng.PageCount, kind) { Owner = this };
        dlg.ExecuteInDialogAsync = async (d, ctx) =>
        {
            var saveDlg = new SaveFileDialog
            {
                Filter = filter,
                FileName = Path.GetFileNameWithoutExtension(eng.FileName) + ext,
                DefaultExt = ext
            };
            DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
            if (Outside.Choose(saveDlg, ctx.Dialog) != true) return false;
            DialogPathMemory.RememberSavePath(saveDlg.FileName);

            string outPath = saveDlg.FileName;
            string? pwd = eng.OpenedPassword;
            string prevLang = PdfOcrService.DefaultLanguageTag;
            if (d.UseOcrForScanned)
            {
                if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(ctx.Dialog, prevLang, out string eff)) return false;
                PdfOcrService.DefaultLanguageTag = eff;
            }
            try
            {
                await ctx.Shell.RunInDialogAsync($"Exporting to {label}...", async (report, ct) =>
                {
                    var progress = new Progress<string>(msg => report(msg, null));
                    byte[] srcBytes = await Task.Run(() => eng.RawBytes, ct);
                    stayed.Clear();
                    recognised = d.UseOcrForScanned;
                    if (kind == ExtendedExportKind.PowerPoint)
                        await PdfConverterService.ExportToPowerPointAsync(srcBytes, pwd, outPath, d.SelectedPages, d.UseOcrForScanned, progress, ct, stayed);
                    else if (kind == ExtendedExportKind.Html)
                        await PdfConverterService.ExportToHtmlAsync(srcBytes, pwd, outPath, d.SelectedPages, d.UseOcrForScanned, d.SecondaryOptionChecked, progress, ct, stayed);
                    else
                        await PdfConverterService.ExportToMarkdownAsync(srcBytes, pwd, outPath, d.SelectedPages, d.UseOcrForScanned, d.SecondaryOptionChecked, progress, ct);
                    return true;
                }, $"Exporting {Words.N(d.SelectedPages.Count, "page")} to {label}...");
                extOutPath = outPath;
                return true;
            }
            catch (OperationCanceledException)
            {
                _activeView.ShowToast($"{label} export cancelled");
                return false;
            }
            catch (Exception ex)
            {
                AppLogger.Error("Convert", $"Export to {label} failed", ex);
                MessageBox.Show(ctx.Dialog, $"{label} export failed: {ex.Plain()}", $"Export to {label} Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            finally
            {
                PdfOcrService.DefaultLanguageTag = prevLang;
            }
        };
        TabDoc? tab = FindTabForEngine(eng);
        if (!await ShowToolAsync(dlg, eng, saysItself: true) || string.IsNullOrEmpty(extOutPath)) return;
        NoteSaved(extOutPath, $"Saved as {label}", $"{Path.GetFileName(extOutPath)}\n{PdfConverterService.AboutPictures(stayed.Count, recognised)}".Trim(), tab, dlg, (_, _) => RunExtendedExport(kind, usageKey, filter, ext), openHere: false);
    }

    private async void ConvertToPdfA_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ToolUsageStore.Record("pdfa");
            PdfEngine? eng = Settled(_activeView);
            if (eng is null) return;

            string? pwd = eng.OpenedPassword;
            PdfAValidationReport current = await Task.Run(() => PdfArchivalService.ValidatePdfA(eng.RawBytes, pwd));
            string? pdfaOutPath = null;
            PdfAValidationReport? pdfaVerified = null;
            var dlg = new ConvertToPdfADialog(eng.FileName, current) { Owner = this };
            dlg.ExecuteInDialogAsync = async (d, ctx) =>
            {
                string suffix = d.SelectedConformance == PdfAConformance.PdfA1b ? "_PDFA1b.pdf" : "_PDFA2b.pdf";
                var saveDlg = new SaveFileDialog
                {
                    Filter = "PDF/A Archival Document (*.pdf)|*.pdf",
                    FileName = Path.GetFileNameWithoutExtension(eng.FileName) + suffix,
                    DefaultExt = ".pdf"
                };
                DialogPathMemory.ApplySaveDirectory(saveDlg, eng.FilePath);
                if (Outside.Choose(saveDlg, ctx.Dialog, eng) != true) return false;
                DialogPathMemory.RememberSavePath(saveDlg.FileName);

                (PdfAConformance conformance, bool flatten) = (d.SelectedConformance, d.FlattenAnnotations); // the window may only be read here, not beside it
                string outPath = saveDlg.FileName;

                try
                {
                    byte[] srcBytes = (eng.HasOpenFileLock && string.Equals(outPath, eng.FilePath, StringComparison.OrdinalIgnoreCase))
                        ? eng.DetachFileStreamForOverwrite()
                        : eng.RawBytes;
                    pdfaVerified = await ctx.Shell.RunInDialogAsync("Converting to PDF/A...", async (report, ct) =>
                    {
                        return await Task.Run(() =>
                        {
                            report("Making the PDF/A file...", 35);
                            byte[] pdfaBytes = PdfArchivalService.ConvertToPdfA(srcBytes, pwd, conformance, flatten, Path.GetFileNameWithoutExtension(eng.FileName), ct: ct);
                            ct.ThrowIfCancellationRequested();
                            report("Saving and checking...", 85);
                            PdfOperations.SaveAtomic(outPath, pdfaBytes);
                            return PdfArchivalService.ValidatePdfA(pdfaBytes);
                        }, ct);
                    }, "This can take a moment for long documents");
                    pdfaOutPath = outPath;
                    return true;
                }
                catch (OperationCanceledException)
                {
                    _activeView.ShowToast("PDF/A conversion cancelled");
                    return false;
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Archive", "Convert to PDF/A failed", ex);
                    MessageBox.Show(ctx.Dialog, $"PDF/A conversion failed: {ex.Plain()}", "PDF/A Conversion Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    return false;
                }
            };
            TabDoc? tab = FindTabForEngine(eng);
            if (!await ShowToolAsync(dlg, eng, saysItself: true) || string.IsNullOrEmpty(pdfaOutPath) || pdfaVerified is null) return;
            bool wasProtected = IsProtected(eng);
            string signedNote = SignatureNote(eng);
            ShowNewContent(pdfaOutPath, null);
            NoteSaved(pdfaOutPath, pdfaVerified.IsCompliant ? "Saved as PDF/A" : "Saved, but not fully PDF/A", (pdfaVerified.IsCompliant ? $"{Path.GetFileName(pdfaOutPath)} keeps its look for many years ({pdfaVerified.DeclaredConformance})." : pdfaVerified.Summary) + (wasProtected ? " It opens without a password: PDF/A may not have one." : "") + signedNote, tab, dlg, ConvertToPdfA_Click, stays: !pdfaVerified.IsCompliant);
        }
        catch (OperationCanceledException) { /* Expected cancellation */ }
        catch (Exception ex)
        {
            ReportAsyncEventFailure("Archive", "Convert to PDF/A", ex);
        }
    }
}
