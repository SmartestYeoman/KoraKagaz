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
        string outDir = customOutDir ?? Path.Combine(Path.GetTempPath(), "KoraKagaz_DropConverted");
        Directory.CreateDirectory(outDir);

        if (paths.Count == 1 && ClassifyDroppedFile(paths[0]) == DroppedFileCategory.OfficeOrWeb)
        {
            string src = paths[0];
            string stem = Path.GetFileNameWithoutExtension(src);
            byte[] pdfBytes = OfficeToPdfService.ConvertFileToPdf(src);
            string dst = Path.Combine(outDir, $"{stem}.pdf");
            if (File.Exists(dst))
                dst = Path.Combine(outDir, $"{stem}_{DateTime.Now:HHmmss}.pdf");
            PdfOperations.SaveAtomic(dst, pdfBytes);
            return dst;
        }

        var imgs = paths.Where(p => ClassifyDroppedFile(p) == DroppedFileCategory.Image && File.Exists(p)).ToList();
        if (imgs.Count > 0)
        {
            string stem = imgs.Count == 1 ? Path.GetFileNameWithoutExtension(imgs[0]) : $"Images_Combined_{imgs.Count}pg";
            byte[] pdfBytes = ImagePdfService.CreatePdfFromImageFiles(imgs, ImagePdfPageMode.A4Fit, marginPt: 24.0);
            string dst = Path.Combine(outDir, $"{stem}.pdf");
            if (File.Exists(dst))
                dst = Path.Combine(outDir, $"{stem}_{DateTime.Now:HHmmss}.pdf");
            PdfOperations.SaveAtomic(dst, pdfBytes);
            return dst;
        }

        throw new NotSupportedException("No convertible Office, Web, or Image files were provided.");
    }

    private async void HandleUniversalFileDrop(string[] files, int splitSide)
    {
        var pdfs = new List<string>();
        var office = new List<string>();
        var images = new List<string>();
        var zips = new List<string>();

        foreach (string f in files)
        {
            if (!File.Exists(f)) continue;
            switch (ClassifyDroppedFile(f))
            {
                case DroppedFileCategory.Pdf: pdfs.Add(f); break;
                case DroppedFileCategory.OfficeOrWeb: office.Add(f); break;
                case DroppedFileCategory.Image: images.Add(f); break;
                case DroppedFileCategory.ArchiveZip: zips.Add(f); break;
            }
        }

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
                List<string> converted = await RunBusyTaskAsync(
                    $"Converting {office.Count} dropped file(s) to PDF offline...",
                    () => office.Select(f => ConvertDroppedFilesToTempPdf([f])).ToList());
                foreach (string cPdf in converted)
                {
                    await OpenDroppedPdfOnSideAsync(cPdf, applySplitSide: !usedSplitSlot);
                    usedSplitSlot = true;
                }
                _activeView.ShowToast($"Converted {converted.Count} file(s) to PDF offline — press Ctrl+S to save permanently");
            }
            catch (Exception ex)
            {
                AppLogger.Error("DropIntake", "Failed to convert dropped Office/Web file", ex);
                MessageBox.Show(this, $"Could not convert dropped file to PDF:\n{ex.Message}", "Drop Conversion Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        if (images.Count > 0)
        {
            try
            {
                string imgPdf = await RunBusyTaskAsync(
                    $"Creating PDF from {images.Count} dropped image(s)...",
                    () => ConvertDroppedFilesToTempPdf(images));
                await OpenDroppedPdfOnSideAsync(imgPdf, applySplitSide: !usedSplitSlot);
                _activeView.ShowToast($"Created PDF from {images.Count} image(s) — press Ctrl+S to save permanently");
            }
            catch (Exception ex)
            {
                AppLogger.Error("DropIntake", "Failed to build PDF from dropped images", ex);
                MessageBox.Show(this, $"Could not build PDF from dropped images:\n{ex.Message}", "Images to PDF Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        if (zips.Count > 0)
        {
            MessageBoxResult choice = MessageBox.Show(
                this,
                $"Dropped ZIP archive: '{Path.GetFileName(zips[0])}'\n\n• Click YES to open Bulk Auto-Redactor (scrub PII across all files in ZIP)\n• Click NO to open Annexure Compiler (compile & deduplicate into portal-ready PDFs)",
                "ZIP Archive Dropped",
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
        PdfEngine? eng = _activeView?.Engine;
        bool viewerVisible = !_showingHome && !_showingOrganizeGrid && eng is not null;
        if (!viewerVisible || _smartStripDismissed || _activeView!.HasContextualBannerVisible)
        {
            SmartContextStrip.Visibility = Visibility.Collapsed;
            return;
        }

        bool multiTab = _tabs.Count >= 2 && !_splitEnabled;
        bool isEncrypted = eng!.IsEncrypted;

        if (!multiTab && !isEncrypted)
        {
            SmartContextStrip.Visibility = Visibility.Collapsed;
            return;
        }

        SmartContextLabel.Text = isEncrypted && multiTab
            ? $"{_tabs.Count} tabs • Encrypted PDF:"
            : isEncrypted
                ? "Encrypted PDF:"
                : $"{_tabs.Count} tabs open:";

        SmartSplitBtn.Visibility = multiTab ? Visibility.Visible : Visibility.Collapsed;
        SmartCompareBtn.Visibility = multiTab ? Visibility.Visible : Visibility.Collapsed;
        SmartReconcileBtn.Visibility = multiTab ? Visibility.Visible : Visibility.Collapsed;
        SmartUnlockBtn.Visibility = isEncrypted ? Visibility.Visible : Visibility.Collapsed;

        SmartContextStrip.Visibility = Visibility.Visible;
    }

    private void SmartSplit_Click(object sender, RoutedEventArgs e) => SplitView_Click(sender, e);
    private void SmartCompare_Click(object sender, RoutedEventArgs e) => ComparePdfs_Click(sender, e);
    private void SmartReconcile_Click(object sender, RoutedEventArgs e) => ReconcileDocuments_Click(sender, e);
    private void SmartUnlock_Click(object sender, RoutedEventArgs e) => SecurityPdf_Click(sender, e);

    private void SmartStripDismiss_Click(object sender, RoutedEventArgs e)
    {
        _smartStripDismissed = true;
        if (SmartContextStrip is not null)
            SmartContextStrip.Visibility = Visibility.Collapsed;
    }
}
