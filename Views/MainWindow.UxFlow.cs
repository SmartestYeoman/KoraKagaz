using System.IO;
using System.Windows;

namespace KoraKagaz;

public enum DroppedFileCategory
{
    Unsupported,
    Pdf,
    OfficeOrWeb,
    Image,
    ArchiveZip
}

/// <summary>
/// Phase B5 Effortless UX Engine:
/// 1. Universal Multi-Format Drag-and-Drop Intake (PDF, Office/Web -> PDF, Images -> PDF, ZIP -> Bulk/Annexure).
/// 2. Contextual Action-First Smart Strip (surfaces 1-click Split/Compare/Reconcile/Unlock pills only when relevant).
/// </summary>
public partial class MainWindow
{
    private bool _smartStripDismissed;

    private static readonly HashSet<string> OfficeDropExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx", ".md", ".markdown", ".html", ".htm", ".csv", ".txt"
    };

    private static readonly HashSet<string> ImageDropExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".webp"
    };

    public static DroppedFileCategory ClassifyDroppedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return DroppedFileCategory.Unsupported;
        string ext = Path.GetExtension(path);
        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return DroppedFileCategory.Pdf;
        if (OfficeDropExts.Contains(ext)) return DroppedFileCategory.OfficeOrWeb;
        if (ImageDropExts.Contains(ext)) return DroppedFileCategory.Image;
        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)) return DroppedFileCategory.ArchiveZip;
        return DroppedFileCategory.Unsupported;
    }

    public static bool HasAnySupportedDropFile(IEnumerable<string>? files)
        => files is not null && files.Any(f => ClassifyDroppedFile(f) != DroppedFileCategory.Unsupported);

    /// <summary>Converts a dropped Office/Web/Text file or list of dropped images into a crisp offline PDF in a local temp folder.</summary>
    public static string ConvertDroppedFilesToTempPdf(IReadOnlyList<string> paths, string? customOutDir = null)
    {
        string outDir = customOutDir ?? TempCopies.Folder(TempCopies.Converted);
        Directory.CreateDirectory(outDir);

        if (paths.Count == 1 && ClassifyDroppedFile(paths[0]) == DroppedFileCategory.OfficeOrWeb)
        {
            string src = paths[0];
            string stem = Path.GetFileNameWithoutExtension(src);
            byte[] pdfBytes = OfficeToPdfService.ConvertFileToPdf(src);
            string dst = SafeFile.FreePath(outDir, $"{stem}.pdf");
            PdfOperations.SaveAtomic(dst, pdfBytes);
            return dst;
        }

        var imgs = paths.Where(p => ClassifyDroppedFile(p) == DroppedFileCategory.Image && File.Exists(p)).ToList();
        if (imgs.Count > 0)
        {
            string stem = imgs.Count == 1 ? Path.GetFileNameWithoutExtension(imgs[0]) : $"Images_Combined_{imgs.Count}pg";
            byte[] pdfBytes = ImagePdfService.CreatePdfFromImageFiles(imgs, ImagePdfPageMode.A4Fit, marginPt: 24.0);
            string dst = SafeFile.FreePath(outDir, $"{stem}.pdf");
            PdfOperations.SaveAtomic(dst, pdfBytes);
            return dst;
        }

        throw new NotSupportedException("No convertible Office, Web, or Image files were provided.");
    }

    private async Task HandleUniversalFileDropAsync(string[] files, int splitSide)
    {
        var pdfs = new List<string>();
        var office = new List<string>();
        var images = new List<string>();
        var zips = new List<string>();
        var others = new List<string>();

        foreach (string f in files)
        {
            if (!File.Exists(f)) { others.Add(f); continue; }
            switch (ClassifyDroppedFile(f))
            {
                case DroppedFileCategory.Pdf: pdfs.Add(f); break;
                case DroppedFileCategory.OfficeOrWeb: office.Add(f); break;
                case DroppedFileCategory.Image: images.Add(f); break;
                case DroppedFileCategory.ArchiveZip: zips.Add(f); break;
                default: others.Add(f); break;
            }
        }
        if (others.Count > 0)
            SayFailed($"{Words.N(others.Count, "dropped item")} not opened", $"{string.Join(", ", others.Take(5).Select(f => Path.GetFileName(Path.TrimEndingDirectorySeparator(f))))}{(others.Count > 5 ? " and more" : "")}: folders and this kind of file cannot be opened. PDF, Word, Excel, PowerPoint, web pages, text, pictures and ZIP can.");

        async Task OpenDroppedPdfOnSideAsync(string pdfPath, bool applySplitSide)
        {
            if (!applySplitSide || splitSide == 0)
            {
                await OpenPdfFilesAsync([pdfPath], intoSplit: false);
                return;
            }
            if (splitSide == 2)
            {
                await OpenPdfFilesAsync([pdfPath], intoSplit: true);
                return;
            }
            // splitSide == 1 (Left Split Pane): keep existing doc on Right if not yet split, and open dropped doc on Left
            if (!_splitEnabled && _activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
            {
                int prevActive = _activeTabIndex;
                await OpenPdfFilesAsync([pdfPath], intoSplit: false);
                OpenTabInSplitPane(prevActive);
                SetActivePane(PrimaryView);
            }
            else
            {
                SetActivePane(PrimaryView);
                await OpenPdfFilesAsync([pdfPath], intoSplit: false);
                SetActivePane(PrimaryView);
            }
        }

        bool usedSplitSlot = false;
        if (pdfs.Count > 0)
        {
            if (splitSide == 0)
            {
                await OpenPdfFilesAsync(pdfs, intoSplit: false);
                usedSplitSlot = true;
            }
            else
            {
                await OpenDroppedPdfOnSideAsync(pdfs[0], applySplitSide: true);
                usedSplitSlot = true;
                if (pdfs.Count > 1)
                    await OpenPdfFilesAsync(pdfs.Skip(1).ToList(), intoSplit: false);
            }
        }

        if (office.Count > 0)
        {
            try
            {
                List<BatchItemResult> results = await RunBusyTaskAsync(
                    "Converting to PDF...",
                    () => OfficeToPdfService.ConvertFilesAsync(office, TempCopies.Folder(TempCopies.Converted), OfficePdfOrientation.Auto, (_, _) => { }, CancellationToken.None).GetAwaiter().GetResult());
                List<string> converted = [.. results.Where(r => r.Succeeded).Select(r => r.OutputPath!)];
                foreach (string cPdf in converted)
                {
                    await OpenDroppedPdfOnSideAsync(cPdf, applySplitSide: !usedSplitSlot);
                    usedSplitSlot = true;
                }
                if (converted.Count > 0) _activeView.ShowToast($"Converted {Words.N(converted.Count, "file")} to PDF. Press Ctrl+S to keep {(converted.Count == 1 ? "it" : "them")}");
                ShowProblems("Drop a File", $"{converted.Count} of {Words.N(office.Count, "file")} converted", [.. results.Where(r => !r.Succeeded).Select(r => $"{Path.GetFileName(r.InputPath)}: {r.Note}"), .. results.SelectMany(r => r.Missing.Select(m => $"{Path.GetFileName(r.InputPath)}: {m}"))]);
            }
            catch (Exception ex)
            {
                AppLogger.Error("DropIntake", "Failed to convert dropped Office/Web file", ex);
                MessageBox.Show(this, $"Could not convert dropped file to PDF:\n{ex.Plain()}", "Drop Conversion Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        if (images.Count > 0)
        {
            try
            {
                string imgPdf = await RunBusyTaskAsync(
                    "Making a PDF from the pictures...",
                    () => ConvertDroppedFilesToTempPdf(images));
                await OpenDroppedPdfOnSideAsync(imgPdf, applySplitSide: !usedSplitSlot);
                _activeView.ShowToast($"Created PDF from {images.Count} images — press Ctrl+S to keep it");
            }
            catch (Exception ex)
            {
                AppLogger.Error("DropIntake", "Failed to build PDF from dropped images", ex);
                MessageBox.Show(this, $"Could not build PDF from dropped images:\n{ex.Plain()}", "Images to PDF Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        if (zips.Count > 0)
        {
            MessageBoxResult choice = MessageBox.Show(
                this,
                $"What do you want to do with '{Path.GetFileName(zips[0])}'?\n\nYes: black out private data in all its files\nNo: build one PDF from its files",
                "ZIP File",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);
            if (choice == MessageBoxResult.Yes)
                OpenBulkRedactZipDialog(zips);
            else if (choice == MessageBoxResult.No)
                OpenAnnexureCompilerDialog(zips);
        }
    }

    // --- Contextual Action-First Smart Strip ---

    internal void SyncSmartContextStrip()
    {
        if (SmartContextStrip is null) return;
        PdfViewControl? view = _activeView;
        PdfEngine? eng = view?.Engine;
        bool viewerVisible = !_showingHome && !_showingOrganizeGrid && view is not null && eng is not null;
        if (!viewerVisible || _smartStripDismissed || view!.HasContextualBannerVisible)
        {
            SmartContextStrip.Visibility = Visibility.Collapsed;
            return;
        }

        SmartContextStrip.Visibility = eng!.IsEncrypted ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SmartUnlock_Click(object sender, RoutedEventArgs e) => SecurityPdf_Click(sender, e);

    private void SmartStripDismiss_Click(object sender, RoutedEventArgs e)
    {
        _smartStripDismissed = true;
        if (SmartContextStrip is not null)
            SmartContextStrip.Visibility = Visibility.Collapsed;
    }
}
