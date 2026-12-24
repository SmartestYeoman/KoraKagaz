using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using Path = System.IO.Path;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Image = System.Windows.Controls.Image;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using S = DocumentFormat.OpenXml.Spreadsheet;
using TabControl = System.Windows.Controls.TabControl;
using TabItem = System.Windows.Controls.TabItem;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace KoraKagaz;

public enum BulkRedactionMode { Permanent, ReversiblePlaceholders }

public sealed class BulkRedactionMatch
{
    public bool Selected { get; set; } = true;
    public required string RelativePath { get; init; }
    public required string FileKind { get; init; }
    public required string LocationLabel { get; init; }
    public required string Category { get; init; }
    public required string MatchedText { get; init; }
    public int PageIndex { get; init; }
    public List<PdfRect> PdfRects { get; init; } = [];
    public string FileAndLoc => $"{RelativePath} • {LocationLabel}";
    public string DisplayLine => $"{RelativePath}  ({LocationLabel})  •  [{Category}]  {MatchedText}";
    public override string ToString() => DisplayLine;
}

public sealed class BulkRedactionFileItem
{
    public required string RelativePath { get; init; }
    public required string FileKind { get; init; } // PDF, Word, Excel, Image, Text, CopyThrough
    public required byte[] SourceBytes { get; init; }
    public int ImageWidthPx { get; init; }
    public int ImageHeightPx { get; init; }
    public List<BulkRedactionMatch> Matches { get; } = [];
    public List<RedactionRegion>? EditedPdfRegions { get; set; }
    public List<PdfRect>? EditedImageRegions { get; set; }
    public List<string> CustomExtraTerms { get; } = [];
    public bool Reviewed { get; set; }
    public string? Warning { get; set; }
    public List<int> FailedOcrPages { get; } = [];

    public int ActiveRedactionCount => FileKind switch
    {
        "PDF" when EditedPdfRegions is not null => EditedPdfRegions.Count,
        "Image" when EditedImageRegions is not null => EditedImageRegions.Count,
        _ => Matches.Count(m => m.Selected) + CustomExtraTerms.Count
    };

    public List<RedactionRegion> GetEffectivePdfRegions()
    {
        if (EditedPdfRegions is not null) return [.. EditedPdfRegions];
        var list = new List<RedactionRegion>();
        foreach (BulkRedactionMatch m in Matches.Where(x => x.Selected))
            foreach (PdfRect r in m.PdfRects)
                list.Add(new RedactionRegion(m.PageIndex, r, m.Category));
        return list;
    }

    public List<PdfRect> GetEffectiveImageRegions()
    {
        if (EditedImageRegions is not null) return [.. EditedImageRegions];
        var list = new List<PdfRect>();
        foreach (BulkRedactionMatch m in Matches.Where(x => x.Selected))
            list.AddRange(m.PdfRects);
        return list;
    }
}

public sealed record BulkRedactionPlan(List<BulkRedactionFileItem> Files, PiiScanOptions Options);

public sealed record BulkRedactionResult(
    int TotalFiles,
    int RedactedFiles,
    int TotalRedactions,
    string OutputZipPath,
    string? RestoreMapPath,
    int PlaceholderCount,
    List<string> Warnings,
    List<string>? ExcludedFiles = null);

public static class MultiFormatRedactor
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".webp" };

    public static string ClassifyFileKind(string path)
    {
        string ext = Path.GetExtension(path);
        if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return "PDF";
        if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase)) return "Word";
        if (ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)) return "Excel";
        if (ImageExts.Contains(ext)) return "Image";
        if (ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) || ext.Equals(".csv", StringComparison.OrdinalIgnoreCase)) return "Text";
        return "CopyThrough";
    }

    /// <summary>Expands ZIPs, folders, and individual files into a flat relative-path plan and scans every supported file for PII & QR codes.</summary>
    public static async Task<BulkRedactionPlan> ScanInputsAsync(
        IReadOnlyList<string> inputPaths,
        PiiScanOptions options,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var items = new List<BulkRedactionFileItem>();
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddEntry(string relPath, byte[] bytes)
        {
            string clean = SanitizeZipRelPath(relPath);
            if (string.IsNullOrEmpty(clean)) return;
            string unique = clean;
            int n = 2;
            while (!usedPaths.Add(unique))
            {
                string dir = Path.GetDirectoryName(clean)?.Replace('\\', '/') ?? "";
                string stem = Path.GetFileNameWithoutExtension(clean);
                string ext = Path.GetExtension(clean);
                unique = string.IsNullOrEmpty(dir) ? $"{stem}_{n++}{ext}" : $"{dir}/{stem}_{n++}{ext}";
            }
            items.Add(new BulkRedactionFileItem
            {
                RelativePath = unique,
                FileKind = ClassifyFileKind(unique),
                SourceBytes = bytes
            });
        }

        foreach (string rawPath in inputPaths)
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(rawPath))
            {
                long folderBytes = 0;
                int folderFiles = 0;
                string rootName = Path.GetFileName(rawPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                foreach (string file in Directory.EnumerateFiles(rawPath, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++folderFiles > 5000)
                        throw new InvalidOperationException("Folder exceeds 5,000 file safety limit.");
                    long len = new FileInfo(file).Length;
                    folderBytes += len;
                    if (folderBytes > 250L * 1024 * 1024)
                        throw new InvalidOperationException("Folder exceeds 250 MB safety limit.");
                    string rel = Path.GetRelativePath(rawPath, file).Replace('\\', '/');
                    AddEntry($"{rootName}/{rel}", await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false));
                }
            }
            else if (File.Exists(rawPath))
            {
                if (Path.GetExtension(rawPath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    long totalBytes = 0;
                    int totalEntries = 0;
                    async Task ExpandZipStreamAsync(Stream zipStream, string prefix, int depth)
                    {
                        if (depth > 3) return;
                        using var za = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false);
                        foreach (ZipArchiveEntry entry in za.Entries)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (string.IsNullOrEmpty(entry.Name)) continue;
                            if (entry.FullName.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)) continue;
                            if (++totalEntries > 5000)
                                throw new InvalidOperationException("Archive exceeds 5,000 entry safety limit.");
                            using var es = entry.Open();
                            byte[] data = await ReadEntryCappedAsync(es, () => totalBytes, added => totalBytes += added, 250L * 1024 * 1024, ct).ConfigureAwait(false);

                            string entryPath = string.IsNullOrEmpty(prefix) ? entry.FullName : $"{prefix}/{entry.FullName}";
                            if (Path.GetExtension(entry.Name).Equals(".zip", StringComparison.OrdinalIgnoreCase) && depth < 3)
                            {
                                string nestedPrefix = string.IsNullOrEmpty(prefix)
                                    ? Path.GetFileNameWithoutExtension(entry.Name)
                                    : $"{prefix}/{Path.GetFileNameWithoutExtension(entry.Name)}";
                                try
                                {
                                    await ExpandZipStreamAsync(new MemoryStream(data, writable: false), nestedPrefix, depth + 1).ConfigureAwait(false);
                                    continue;
                                }
                                catch (OperationCanceledException) { throw; }
                                catch (InvalidOperationException) { throw; }
                                catch (Exception ex) { AppLogger.Warn("BulkRedact", $"Nested ZIP expand fallback on '{entryPath}'", ex.Message); }
                            }
                            AddEntry(entryPath, data);
                        }
                    }

                    using var zfs = File.OpenRead(rawPath);
                    await ExpandZipStreamAsync(zfs, "", depth: 0).ConfigureAwait(false);
                }
                else
                {
                    AddEntry(Path.GetFileName(rawPath), await File.ReadAllBytesAsync(rawPath, ct).ConfigureAwait(false));
                }
            }
        }

        for (int i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            BulkRedactionFileItem item = items[i];
            progress?.Report($"Scanning {i + 1}/{items.Count}: {item.RelativePath}...");
            try
            {
                switch (item.FileKind)
                {
                    case "PDF":
                        await ScanPdfItemAsync(item, options, ct).ConfigureAwait(false);
                        break;
                    case "Word":
                        ScanDocxItem(item, options);
                        break;
                    case "Excel":
                        ScanXlsxItem(item, options);
                        break;
                    case "Image":
                        await ScanImageItemAsync(item, options, ct).ConfigureAwait(false);
                        break;
                    case "Text":
                        ScanTextItem(item, options);
                        break;
                    default:
                        item.Warning = "Unsupported format — excluded from clean ZIP by default";
                        break;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                item.Warning = $"Skipped scan ({ex.Message})";
                AppLogger.Warn("BulkRedact", $"Failed scanning '{item.RelativePath}'", ex.Message);
            }
        }

        // Cross-file propagation: PANs, GSTINs, Emails, Client Names & Entities found in ANY file propagate across ALL other files in the ZIP!
        progress?.Report("Propagating discovered client IDs & names across all files...");
        await PropagateMatchesAcrossPlanAsync(items, options, ct).ConfigureAwait(false);

        return new BulkRedactionPlan(items, options);
    }

    private static async Task ScanPdfItemAsync(BulkRedactionFileItem item, PiiScanOptions options, CancellationToken ct)
    {
        using var eng = PdfEngine.OpenBytes(item.SourceBytes, item.RelativePath, Path.GetFileName(item.RelativePath));
        (List<PiiCandidate> hits, _) = await PdfRedaction.ScanForPiiAsync(eng, options, progress: null, ct, failedOcrPages: item.FailedOcrPages).ConfigureAwait(false);
        if (item.FailedOcrPages.Count > 0)
            item.Warning = $"OCR failed on page(s) {string.Join(", ", item.FailedOcrPages)} — unverified scan";
        foreach (PiiCandidate h in hits)
        {
            item.Matches.Add(new BulkRedactionMatch
            {
                Selected = h.Selected,
                RelativePath = item.RelativePath,
                FileKind = "PDF",
                LocationLabel = $"Page {h.PageIndex + 1}",
                Category = h.Category,
                MatchedText = h.MatchedText,
                PageIndex = h.PageIndex,
                PdfRects = h.Rects
            });
        }
    }

    private static void ScanDocxItem(BulkRedactionFileItem item, PiiScanOptions options)
    {
        using var ms = new MemoryStream(item.SourceBytes, writable: false);
        using var doc = WordprocessingDocument.Open(ms, false);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ScanParagraphs(IEnumerable<W.Paragraph> paras, string loc)
        {
            foreach (W.Paragraph p in paras)
            {
                string txt = p.InnerText;
                if (string.IsNullOrWhiteSpace(txt)) continue;
                foreach (TextPiiMatch m in PdfRedaction.ScanTextForPii(txt, options))
                {
                    if (seen.Add($"{m.Category}|{m.MatchedText}"))
                    {
                        item.Matches.Add(new BulkRedactionMatch
                        {
                            RelativePath = item.RelativePath,
                            FileKind = "Word",
                            LocationLabel = loc,
                            Category = m.Category,
                            MatchedText = m.MatchedText
                        });
                    }
                }
            }
        }

        if (doc.MainDocumentPart?.Document?.Body is W.Body body)
            ScanParagraphs(body.Descendants<W.Paragraph>(), "Body/Table");
        if (doc.MainDocumentPart is not null)
        {
            foreach (HeaderPart hp in doc.MainDocumentPart.HeaderParts)
                if (hp.Header is not null) ScanParagraphs(hp.Header.Descendants<W.Paragraph>(), "Header");
            foreach (FooterPart fp in doc.MainDocumentPart.FooterParts)
                if (fp.Footer is not null) ScanParagraphs(fp.Footer.Descendants<W.Paragraph>(), "Footer");
            if (doc.MainDocumentPart.WordprocessingCommentsPart?.Comments is W.Comments cmts)
                ScanParagraphs(cmts.Descendants<W.Paragraph>(), "Comment");
            if (doc.MainDocumentPart.FootnotesPart?.Footnotes is W.Footnotes fns)
                ScanParagraphs(fns.Descendants<W.Paragraph>(), "Footnote");
            if (doc.MainDocumentPart.EndnotesPart?.Endnotes is W.Endnotes ens)
                ScanParagraphs(ens.Descendants<W.Paragraph>(), "Endnote");
            foreach (HyperlinkRelationship hr in doc.MainDocumentPart.HyperlinkRelationships)
            {
                string uri = hr.Uri.OriginalString;
                foreach (TextPiiMatch m in PdfRedaction.ScanTextForPii(uri, options))
                {
                    if (seen.Add($"{m.Category}|{m.MatchedText}"))
                        item.Matches.Add(new BulkRedactionMatch { RelativePath = item.RelativePath, FileKind = "Word", LocationLabel = "Hyperlink", Category = m.Category, MatchedText = m.MatchedText });
                }
            }
        }
    }

    private static void ScanXlsxItem(BulkRedactionFileItem item, PiiScanOptions options)
    {
        using var ms = new MemoryStream(item.SourceBytes, writable: false);
        using var doc = SpreadsheetDocument.Open(ms, false);
        WorkbookPart? wb = doc.WorkbookPart;
        if (wb is null) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Collect(string? txt, string loc)
        {
            if (string.IsNullOrWhiteSpace(txt)) return;
            foreach (TextPiiMatch m in PdfRedaction.ScanTextForPii(txt, options))
            {
                if (seen.Add($"{m.Category}|{m.MatchedText}"))
                {
                    item.Matches.Add(new BulkRedactionMatch
                    {
                        RelativePath = item.RelativePath,
                        FileKind = "Excel",
                        LocationLabel = loc,
                        Category = m.Category,
                        MatchedText = m.MatchedText
                    });
                }
            }
        }

        var sharedStrings = new List<string>();
        if (wb.SharedStringTablePart?.SharedStringTable is S.SharedStringTable sst)
        {
            foreach (S.SharedStringItem si in sst.Elements<S.SharedStringItem>())
            {
                string sVal = si.InnerText;
                sharedStrings.Add(sVal);
                Collect(sVal, "Cells");
            }
        }
        foreach (WorksheetPart wsp in wb.WorksheetParts)
        {
            if (wsp.Worksheet is null) continue;
            foreach (S.Row row in wsp.Worksheet.Descendants<S.Row>())
            {
                var rowTexts = new List<string>();
                foreach (S.Cell c in row.Elements<S.Cell>())
                {
                    string cellRef = c.CellReference?.Value ?? "Cell";
                    string? rawVal = null;
                    if (c.InlineString is not null)
                        rawVal = c.InlineString.InnerText;
                    else if (c.DataType?.Value == S.CellValues.SharedString && int.TryParse(c.CellValue?.Text, out int idx) && idx >= 0 && idx < sharedStrings.Count)
                        rawVal = sharedStrings[idx];
                    else if (c.CellValue is not null)
                    {
                        rawVal = NormalizeExcelNumericForScan(c.CellValue.Text);
                        Collect(rawVal, cellRef);
                    }
                    if (!string.IsNullOrWhiteSpace(c.CellFormula?.Text))
                        Collect(c.CellFormula.Text, $"{cellRef} (Formula)");

                    if (!string.IsNullOrWhiteSpace(rawVal))
                        rowTexts.Add(rawVal.Trim());
                }

                // Scan adjacent label+value pairs in the same row (e.g., Col A = "Assessee Name", Col B = "Vikram Sharma")
                if (rowTexts.Count >= 2)
                {
                    for (int ci = 0; ci < rowTexts.Count - 1; ci++)
                    {
                        string left = rowTexts[ci];
                        if (left.Length <= 40 && (left.EndsWith(':') || left.Contains("name", StringComparison.OrdinalIgnoreCase) ||
                            left.Contains("assessee", StringComparison.OrdinalIgnoreCase) || left.Contains("address", StringComparison.OrdinalIgnoreCase) ||
                            left.Contains("pan", StringComparison.OrdinalIgnoreCase) || left.Contains("gstin", StringComparison.OrdinalIgnoreCase) ||
                            left.Contains("account", StringComparison.OrdinalIgnoreCase) || left.Contains("mobile", StringComparison.OrdinalIgnoreCase)))
                        {
                            string joined = left.EndsWith(':') ? $"{left} {rowTexts[ci + 1]}" : $"{left}: {rowTexts[ci + 1]}";
                            Collect(joined, $"Row {row.RowIndex?.Value}");
                        }
                    }
                }
            }

            if (wsp.WorksheetCommentsPart?.Comments is S.Comments xCmts)
            {
                foreach (S.Comment cmt in xCmts.Descendants<S.Comment>())
                    Collect(cmt.CommentText?.InnerText, "Comment");
            }
            foreach (S.HeaderFooter hf in wsp.Worksheet.Descendants<S.HeaderFooter>())
            {
                Collect(hf.OddHeader?.Text, "Header");
                Collect(hf.OddFooter?.Text, "Footer");
                Collect(hf.EvenHeader?.Text, "Header");
                Collect(hf.EvenFooter?.Text, "Footer");
                Collect(hf.FirstHeader?.Text, "Header");
                Collect(hf.FirstFooter?.Text, "Footer");
            }
            foreach (HyperlinkRelationship hr in wsp.HyperlinkRelationships)
                Collect(hr.Uri.OriginalString, "Hyperlink");
        }
        if (wb.Workbook?.Sheets is not null)
            foreach (S.Sheet sh in wb.Workbook.Sheets.Elements<S.Sheet>())
                Collect(sh.Name?.Value, "SheetName");
        if (wb.Workbook?.DefinedNames is not null)
            foreach (S.DefinedName dn in wb.Workbook.DefinedNames.Elements<S.DefinedName>())
                Collect(dn.Text, "DefinedName");
    }

    internal static string DecodeTextDetectEncoding(byte[] bytes, out Encoding detectedEncoding)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            detectedEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            detectedEncoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            detectedEncoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 4 && (bytes.Length & 1) == 0)
        {
            int sample = Math.Min(bytes.Length, 512);
            int evenNull = 0, oddNull = 0;
            for (int i = 0; i < sample; i += 2)
            {
                if (bytes[i] == 0) evenNull++;
                if (bytes[i + 1] == 0) oddNull++;
            }
            int pairs = sample / 2;
            if (oddNull > pairs / 3 && evenNull < pairs / 10)
            {
                detectedEncoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
                return detectedEncoding.GetString(bytes);
            }
            if (evenNull > pairs / 3 && oddNull < pairs / 10)
            {
                detectedEncoding = new UnicodeEncoding(bigEndian: true, byteOrderMark: false);
                return detectedEncoding.GetString(bytes);
            }
        }
        detectedEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        return Encoding.UTF8.GetString(bytes);
    }

    internal static List<BitmapSource> LoadOrientedFramesFromBytes(byte[] imgBytes)
    {
        var list = new List<BitmapSource>();
        using var ms = new MemoryStream(imgBytes, writable: false);
        BitmapDecoder dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        foreach (BitmapFrame frame in dec.Frames)
        {
            BitmapSource cur = frame;
            try
            {
                if (frame.Metadata is BitmapMetadata meta && meta.ContainsQuery("System.Photo.Orientation")
                    && meta.GetQuery("System.Photo.Orientation") is ushort orient && orient is >= 2 and <= 8)
                {
                    Transform? tx = orient switch
                    {
                        2 => new ScaleTransform(-1, 1),
                        3 => new RotateTransform(180),
                        4 => new ScaleTransform(1, -1),
                        5 => new TransformGroup { Children = { new RotateTransform(90), new ScaleTransform(-1, 1) } },
                        6 => new RotateTransform(90),
                        7 => new TransformGroup { Children = { new RotateTransform(270), new ScaleTransform(-1, 1) } },
                        8 => new RotateTransform(270),
                        _ => null
                    };
                    if (tx is not null) cur = new TransformedBitmap(frame, tx);
                }
            }
            catch (Exception ex) { AppLogger.Warn("BulkRedact", "EXIF orientation read skipped", ex.Message); }
            var bgra = new FormatConvertedBitmap(cur, PixelFormats.Bgra32, null, 0);
            bgra.Freeze();
            list.Add(bgra);
        }
        return list;
    }

    private static async Task ScanImageItemAsync(BulkRedactionFileItem item, PiiScanOptions options, CancellationToken ct)
    {
        List<BitmapSource> frames = LoadOrientedFramesFromBytes(item.SourceBytes);
        for (int fi = 0; fi < frames.Count; fi++)
        {
            BitmapSource bmp = frames[fi];
            double w = bmp.PixelWidth;
            double h = bmp.PixelHeight;
            var sz = new PdfPageSize(w, h);
            string frameLbl = frames.Count > 1 ? $"Frame {fi + 1}" : "OCR";

            if (options.AutoOcrScannedPages)
            {
                try
                {
                    OcrPageResult ocr = await PdfOcrService.RecognizeBitmapAsync(bmp, fi, languageTag: null, ct).ConfigureAwait(false);
                    foreach (PiiCandidate c in PdfRedaction.ScanOcrPageResult(fi, sz, ocr, options))
                    {
                        item.Matches.Add(new BulkRedactionMatch
                        {
                            Selected = c.Selected,
                            RelativePath = item.RelativePath,
                            FileKind = "Image",
                            LocationLabel = frameLbl,
                            Category = c.Category,
                            MatchedText = c.MatchedText,
                            PageIndex = fi,
                            PdfRects = c.Rects
                        });
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    item.FailedOcrPages.Add(fi + 1);
                    item.Warning = $"Image OCR failed on frame {fi + 1} ({ex.Message})";
                    AppLogger.Warn("BulkRedact", $"Image OCR failed on '{item.RelativePath}' frame {fi + 1}", ex.Message);
                }
            }

            if (options.RedactQrCodes)
            {
                List<PdfRect> qrs = await Task.Run(() => PdfRedaction.DetectQrCodeRects(bmp, w, h), ct).ConfigureAwait(false);
                for (int qi = 0; qi < qrs.Count; qi++)
                {
                    item.Matches.Add(new BulkRedactionMatch
                    {
                        Selected = true,
                        RelativePath = item.RelativePath,
                        FileKind = "Image",
                        LocationLabel = frames.Count > 1 ? $"Frame {fi + 1}" : "Image",
                        Category = "QR Code",
                        MatchedText = $"QR Code #{qi + 1}",
                        PageIndex = fi,
                        PdfRects = [qrs[qi]]
                    });
                }
            }
        }
    }

    private static void ScanTextItem(BulkRedactionFileItem item, PiiScanOptions options)
    {
        string text = DecodeTextDetectEncoding(item.SourceBytes, out _);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TextPiiMatch m in PdfRedaction.ScanTextForPii(text, options))
        {
            if (seen.Add($"{m.Category}|{m.MatchedText}"))
            {
                item.Matches.Add(new BulkRedactionMatch
                {
                    RelativePath = item.RelativePath,
                    FileKind = "Text",
                    LocationLabel = "Text",
                    Category = m.Category,
                    MatchedText = m.MatchedText
                });
            }
        }
    }

    /// <summary>Applies all checked redactions across PDF, Word, Excel, Image & Text files and writes a structure-preserving ZIP.</summary>
    public static async Task<BulkRedactionResult> ApplyRedactionsToZipAsync(
        BulkRedactionPlan plan,
        BulkRedactionMode mode,
        string outputZipPath,
        string? restoreMapPath = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        bool scrubFilenames = true)
    {
        var valueToToken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var tokenToValue = new Dictionary<string, string>(StringComparer.Ordinal);
        var catCounters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        string ResolveReplacement(string category, string original)
        {
            if (mode == BulkRedactionMode.Permanent) return "[REDACTED]";
            if (valueToToken.TryGetValue(original, out string? existing)) return existing;
            string tag = new string(category.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
            if (string.IsNullOrEmpty(tag)) tag = "PII";
            int next = catCounters.GetValueOrDefault(tag, 0) + 1;
            catCounters[tag] = next;
            string placeholder = $"[{tag}_{next}]";
            valueToToken[original] = placeholder;
            tokenToValue[placeholder] = original;
            return placeholder;
        }

        // Pre-assign deterministic placeholders across ALL selected text matches so every file in the ZIP uses the same tokens!
        if (mode == BulkRedactionMode.ReversiblePlaceholders)
        {
            foreach (BulkRedactionFileItem fi in plan.Files)
            {
                foreach (BulkRedactionMatch m in fi.Matches.Where(x => x.Selected && x.Category != "QR Code"))
                    ResolveReplacement(m.Category, m.MatchedText);
                foreach (string extra in fi.CustomExtraTerms)
                    if (!string.IsNullOrWhiteSpace(extra)) ResolveReplacement("Custom", extra.Trim());
            }
        }

        int redactedFiles = 0;
        int totalRedactions = 0;
        var warnings = new List<string>();
        var excludedFiles = new List<string>();
        var usedOutPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string tmpZip = $"{outputZipPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var za = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                for (int i = 0; i < plan.Files.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    BulkRedactionFileItem item = plan.Files[i];
                    progress?.Report($"Redacting {i + 1}/{plan.Files.Count}: {item.RelativePath}...");

                    var selected = item.Matches.Where(m => m.Selected).ToList();
                    foreach (string extra in item.CustomExtraTerms)
                    {
                        if (!string.IsNullOrWhiteSpace(extra))
                            selected.Add(new BulkRedactionMatch { RelativePath = item.RelativePath, FileKind = item.FileKind, LocationLabel = "Manual", Category = "Custom", MatchedText = extra.Trim() });
                    }
                    if (item.FileKind == "CopyThrough")
                    {
                        excludedFiles.Add(item.RelativePath);
                        warnings.Add($"EXCLUDED (unsupported format): {item.RelativePath}");
                        continue;
                    }

                    if (!string.IsNullOrEmpty(item.Warning) && !item.Reviewed)
                    {
                        excludedFiles.Add(item.RelativePath);
                        warnings.Add($"EXCLUDED ({item.Warning}): {item.RelativePath}");
                        continue;
                    }

                    int effectiveCount = item.ActiveRedactionCount;
                    byte[] outBytes = item.SourceBytes;
                    string effectiveRelPath = item.RelativePath;
                    bool fileFailed = false;

                    if (effectiveCount > 0 || item.FileKind is "Word" or "Excel")
                    {
                        try
                        {
                            List<RedactionRegion>? pdfRegs = item.FileKind == "PDF" && effectiveCount > 0 ? item.GetEffectivePdfRegions() : null;
                            outBytes = item.FileKind switch
                            {
                                "PDF" when pdfRegs is { Count: > 0 } => await Task.Run(() => RedactPdfRegions(item.SourceBytes, pdfRegs, ct), ct).ConfigureAwait(false),
                                "Word" => RedactDocxBytes(item.SourceBytes, selected, ResolveReplacement),
                                "Excel" => RedactXlsxBytes(item.SourceBytes, selected, ResolveReplacement),
                                "Image" when effectiveCount > 0 => await Task.Run(() => RedactImageRegionsMultiFrame(item.SourceBytes, Path.GetExtension(item.RelativePath), item, out effectiveRelPath), ct).ConfigureAwait(false),
                                "Text" when selected.Count > 0 => RedactTextBytes(item.SourceBytes, selected, ResolveReplacement),
                                _ => item.SourceBytes
                            };

                            if (item.FileKind == "PDF" && pdfRegs is { Count: > 0 })
                            {
                                var burnedTerms = selected.Where(m => m.Category != "QR Code").Select(m => m.MatchedText).ToList();
                                try
                                {
                                    using var srcEng = PdfEngine.OpenBytes(item.SourceBytes, "bulk_src.pdf", "bulk_src.pdf");
                                    burnedTerms.AddRange(PdfRedaction.ExtractTextUnderRegions(srcEng, pdfRegs));
                                }
                                catch (Exception ex) { AppLogger.Warn("BulkRedact", "Manual region leak term extraction skipped", ex.Message); }
                                List<string> pdfLeaks = await Task.Run(() => PdfRedaction.VerifyRedactedPdfLeaks(outBytes, null, burnedTerms), ct).ConfigureAwait(false);
                                if (pdfLeaks.Count > 0)
                                    throw new InvalidOperationException($"Post-redaction PDF leak verification failed ({pdfLeaks.Count} term(s) still extractable)");
                            }

                            if (effectiveCount > 0)
                            {
                                redactedFiles++;
                                totalRedactions += effectiveCount;
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            fileFailed = true;
                            excludedFiles.Add(item.RelativePath);
                            warnings.Add($"EXCLUDED (redaction failed — {ex.Message}): {item.RelativePath}");
                            AppLogger.Error("BulkRedact", $"Redaction failed on '{item.RelativePath}' — excluded from clean ZIP", ex);
                        }
                    }

                    if (fileFailed)
                        continue;

                    string outEntryPath = scrubFilenames
                        ? ScrubSensitiveEntryPath(effectiveRelPath, plan, usedOutPaths, ResolveReplacement)
                        : EnsureUniqueEntryPath(effectiveRelPath, usedOutPaths);
                    ZipArchiveEntry entry = za.CreateEntry(outEntryPath, CompressionLevel.Optimal);
                    using Stream es = entry.Open();
                    await es.WriteAsync(outBytes, ct).ConfigureAwait(false);
                }
            }

            File.Move(tmpZip, outputZipPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch (Exception) { /* Best-effort temp file cleanup */ }
        }

        string? savedMapPath = null;
        if (mode == BulkRedactionMode.ReversiblePlaceholders && tokenToValue.Count > 0)
        {
            savedMapPath = string.IsNullOrWhiteSpace(restoreMapPath)
                ? Path.Combine(Path.GetDirectoryName(outputZipPath) ?? ".", Path.GetFileNameWithoutExtension(outputZipPath) + "_RestoreMap.json")
                : restoreMapPath;
            byte[] mapBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(tokenToValue, JsonOpts));
            await Task.Run(() => PdfOperations.SaveAtomic(savedMapPath, mapBytes), ct).ConfigureAwait(false);
        }

        AppLogger.Action("BulkRedact", $"Redacted {redactedFiles}/{plan.Files.Count} files ({totalRedactions} items, mode={mode}) -> '{outputZipPath}'");
        return new BulkRedactionResult(plan.Files.Count, redactedFiles, totalRedactions, outputZipPath, savedMapPath, tokenToValue.Count, warnings, excludedFiles);
    }

    private static byte[] RedactPdfRegions(byte[] pdfBytes, List<RedactionRegion> regions, CancellationToken ct = default)
    {
        if (regions.Count == 0) return pdfBytes;
        byte[] burned = PdfRedaction.ApplyPermanentRedactions(pdfBytes, password: null, regions, ct: ct);
        try { return PdfOperations.SanitizeDocument(burned, null, stripMetadata: true, removeBookmarks: true, flattenAnnotations: false); }
        catch (Exception ex) { AppLogger.Warn("BulkRedact", "Post-redaction metadata sanitize fallback", ex.Message); return burned; }
    }

    private static byte[] RedactImageRegionsMultiFrame(byte[] imgBytes, string ext, BulkRedactionFileItem item, out string outRelPath)
    {
        outRelPath = item.RelativePath;
        List<BitmapSource> frames = LoadOrientedFramesFromBytes(imgBytes);
        var rectsByFrame = new Dictionary<int, List<PdfRect>>();
        foreach (BulkRedactionMatch m in item.Matches.Where(x => x.Selected))
        {
            if (item.EditedImageRegions is not null && m.PageIndex == 0) continue;
            if (!rectsByFrame.TryGetValue(m.PageIndex, out var list))
                rectsByFrame[m.PageIndex] = list = [];
            list.AddRange(m.PdfRects);
        }
        if (item.EditedImageRegions is not null)
            rectsByFrame[0] = [.. item.EditedImageRegions];

        var outFrames = new List<BitmapSource>(frames.Count);
        for (int fi = 0; fi < frames.Count; fi++)
        {
            BitmapSource bgra = frames[fi];
            int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
            byte[] pixels = new byte[stride * h];
            bgra.CopyPixels(pixels, stride, 0);

            if (rectsByFrame.TryGetValue(fi, out var rects))
            {
                foreach (PdfRect r in rects)
                {
                    int x1 = Math.Clamp((int)Math.Floor(r.Left) - 2, 0, w - 1);
                    int x2 = Math.Clamp((int)Math.Ceiling(r.Right) + 2, 0, w - 1);
                    int y1 = Math.Clamp((int)Math.Floor(h - r.Top) - 2, 0, h - 1);
                    int y2 = Math.Clamp((int)Math.Ceiling(h - r.Bottom) + 2, 0, h - 1);
                    for (int y = y1; y <= y2; y++)
                    {
                        int rowOff = y * stride;
                        for (int x = x1; x <= x2; x++)
                        {
                            int o = rowOff + x * 4;
                            pixels[o] = 0; pixels[o + 1] = 0; pixels[o + 2] = 0; pixels[o + 3] = 255;
                        }
                    }
                }
            }
            var outBmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            outBmp.Freeze();
            outFrames.Add(outBmp);
        }

        string lowExt = ext.ToLowerInvariant();
        using var ms = new MemoryStream();
        BitmapEncoder enc;
        if (lowExt is ".jpg" or ".jpeg")
            enc = new JpegBitmapEncoder { QualityLevel = 90 };
        else if (lowExt is ".tif" or ".tiff")
            enc = new TiffBitmapEncoder { Compression = TiffCompressOption.Zip };
        else if (lowExt == ".bmp")
            enc = new BmpBitmapEncoder();
        else
        {
            enc = new PngBitmapEncoder();
            if (lowExt == ".webp")
                outRelPath = Path.ChangeExtension(item.RelativePath, ".png");
        }

        if (outFrames.Count == 0)
            throw new InvalidDataException("Image contains no decodable frames.");
        if (enc is TiffBitmapEncoder)
            foreach (BitmapSource f in outFrames) enc.Frames.Add(BitmapFrame.Create(f));
        else
            enc.Frames.Add(BitmapFrame.Create(outFrames[0]));
        enc.Save(ms);
        return ms.ToArray();
    }

    private static void VerifyOpenXmlPackageNoLeaks(byte[] pkgBytes, List<(string Find, string Replace)> pairs, string kindLabel)
    {
        if (pairs.Count == 0) return;
        var terms = pairs.Select(p => p.Find).Where(t => t.Length >= 4).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (terms.Count == 0) return;

        using var ms = new MemoryStream(pkgBytes, writable: false);
        using var za = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        long acc = 0;
        var leaks = new List<string>();
        foreach (ZipArchiveEntry e in za.Entries)
        {
            if (string.IsNullOrEmpty(e.Name)) continue;
            string eExt = Path.GetExtension(e.Name).ToLowerInvariant();
            if (eExt is not (".xml" or ".rels" or ".vml" or ".txt")) continue;
            string lowFull = e.FullName.Replace('\\', '/').ToLowerInvariant();
            if (lowFull == "[content_types].xml" || lowFull.Contains("/theme/")
                || lowFull.EndsWith("/styles.xml") || lowFull.EndsWith("/fonttable.xml")
                || lowFull.EndsWith("/numbering.xml") || lowFull.EndsWith("/settings.xml")
                || lowFull.EndsWith("/websettings.xml") || lowFull.EndsWith("/calcchain.xml"))
                continue;
            using Stream es = e.Open();
            byte[] partBytes = ReadEntryCapped(es, ref acc, 128L * 1024 * 1024);
            string xmlText = Encoding.UTF8.GetString(partBytes);
            string decoded = System.Net.WebUtility.HtmlDecode(xmlText);
            foreach (string term in terms)
            {
                if (xmlText.Contains(term, StringComparison.OrdinalIgnoreCase) || decoded.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    leaks.Add($"{e.FullName} still contains redacted value");
                    break;
                }
            }
            if (leaks.Count >= 5) break;
        }
        if (leaks.Count > 0)
            throw new InvalidOperationException($"{kindLabel} post-redaction leak check failed: {string.Join("; ", leaks)}");
    }

    private static void ScrubHyperlinkRelationships(OpenXmlPartContainer container, List<(string Find, string Replace)> pairs)
        => _ = ScrubHyperlinkRelationshipsCount(container, pairs);

    private static int ScrubHyperlinkRelationshipsCount(OpenXmlPartContainer container, List<(string Find, string Replace)> pairs)
    {
        var toReplace = new List<(string Id, Uri NewUri, bool IsExternal)>();
        foreach (HyperlinkRelationship hr in container.HyperlinkRelationships.ToList())
        {
            string orig = hr.Uri.OriginalString;
            string rep = ApplyPairs(orig, pairs);
            if (!string.Equals(orig, rep, StringComparison.Ordinal))
            {
                UriKind kind = hr.IsExternal ? UriKind.Absolute : UriKind.RelativeOrAbsolute;
                Uri safeUri = Uri.TryCreate(rep, kind, out Uri? parsed)
                    ? parsed
                    : new Uri("https://redacted.invalid", UriKind.Absolute);
                toReplace.Add((hr.Id, safeUri, hr.IsExternal));
            }
        }
        foreach (var (id, uri, isExt) in toReplace)
        {
            HyperlinkRelationship? existing = container.HyperlinkRelationships.FirstOrDefault(h => h.Id == id);
            if (existing is not null) container.DeleteReferenceRelationship(existing);
            container.AddHyperlinkRelationship(uri, isExt, id);
        }
        return toReplace.Count;
    }

    private static byte[] RedactDocxBytes(byte[] docxBytes, List<BulkRedactionMatch> selected, Func<string, string, string> resolver)
    {
        var pairs = BuildReplacementPairs(selected, resolver);
        using var ms = new MemoryStream();
        ms.Write(docxBytes, 0, docxBytes.Length);
        ms.Position = 0;
        using (var doc = WordprocessingDocument.Open(ms, true))
        {
            StripOpenXmlProperties(doc);
            if (doc.CustomFilePropertiesPart is not null)
                doc.DeletePart(doc.CustomFilePropertiesPart);
            if (doc.MainDocumentPart is not null)
                foreach (CustomXmlPart cxp in doc.MainDocumentPart.CustomXmlParts.ToList())
                    doc.MainDocumentPart.DeletePart(cxp);

            if (pairs.Count > 0)
            {
                if (doc.MainDocumentPart?.Document?.Body is W.Body body)
                    ReplaceInWordParagraphs(body.Descendants<W.Paragraph>(), pairs);
                if (doc.MainDocumentPart is not null)
                {
                    ScrubHyperlinkRelationships(doc.MainDocumentPart, pairs);
                    foreach (HeaderPart hp in doc.MainDocumentPart.HeaderParts)
                    {
                        ScrubHyperlinkRelationships(hp, pairs);
                        if (hp.Header is not null && ReplaceInWordParagraphs(hp.Header.Descendants<W.Paragraph>(), pairs) > 0)
                            hp.Header.Save();
                    }
                    foreach (FooterPart fp in doc.MainDocumentPart.FooterParts)
                    {
                        ScrubHyperlinkRelationships(fp, pairs);
                        if (fp.Footer is not null && ReplaceInWordParagraphs(fp.Footer.Descendants<W.Paragraph>(), pairs) > 0)
                            fp.Footer.Save();
                    }
                    if (doc.MainDocumentPart.WordprocessingCommentsPart is { } cmtsPart)
                    {
                        ScrubHyperlinkRelationships(cmtsPart, pairs);
                        if (cmtsPart.Comments is W.Comments cmts && ReplaceInWordParagraphs(cmts.Descendants<W.Paragraph>(), pairs) > 0)
                            cmts.Save();
                    }
                    if (doc.MainDocumentPart.FootnotesPart is { } fnsPart)
                    {
                        ScrubHyperlinkRelationships(fnsPart, pairs);
                        if (fnsPart.Footnotes is W.Footnotes fns && ReplaceInWordParagraphs(fns.Descendants<W.Paragraph>(), pairs) > 0)
                            fns.Save();
                    }
                    if (doc.MainDocumentPart.EndnotesPart is { } ensPart)
                    {
                        ScrubHyperlinkRelationships(ensPart, pairs);
                        if (ensPart.Endnotes is W.Endnotes ens && ReplaceInWordParagraphs(ens.Descendants<W.Paragraph>(), pairs) > 0)
                            ens.Save();
                    }
                }
            }
            doc.MainDocumentPart?.Document?.Save();
        }
        byte[] result = ms.ToArray();
        VerifyOpenXmlPackageNoLeaks(result, pairs, "Word (.docx)");
        return result;
    }

    private static byte[] RedactXlsxBytes(byte[] xlsxBytes, List<BulkRedactionMatch> selected, Func<string, string, string> resolver)
    {
        var pairs = BuildReplacementPairs(selected, resolver);
        using var ms = new MemoryStream();
        ms.Write(xlsxBytes, 0, xlsxBytes.Length);
        ms.Position = 0;
        using (var doc = SpreadsheetDocument.Open(ms, true))
        {
            StripOpenXmlProperties(doc);
            if (doc.CustomFilePropertiesPart is not null)
                doc.DeletePart(doc.CustomFilePropertiesPart);

            WorkbookPart? wb = doc.WorkbookPart;
            if (wb is not null)
            {
                foreach (CustomXmlPart cxp in wb.CustomXmlParts.ToList())
                    wb.DeletePart(cxp);
            }
            if (wb is not null && pairs.Count > 0)
            {
                foreach (PivotTableCacheDefinitionPart pcd in wb.PivotTableCacheDefinitionParts.ToList())
                    wb.DeletePart(pcd);

                if (wb.Workbook?.Sheets is not null)
                {
                    bool wbDirty = false;
                    var usedSheetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (S.Sheet sh in wb.Workbook.Sheets.Elements<S.Sheet>())
                    {
                        string? origName = sh.Name?.Value;
                        if (string.IsNullOrEmpty(origName)) continue;
                        string rep = ApplyPairs(origName, pairs);
                        if (!string.Equals(origName, rep, StringComparison.Ordinal))
                        {
                            string cleanName = new string(rep.Select(ch => ch is '[' or ']' or '*' or '?' or '/' or '\\' or ':' ? '_' : ch).ToArray()).Trim();
                            if (cleanName.Length == 0) cleanName = "Sheet_Redacted";
                            string baseName = cleanName.Length > 31 ? cleanName[..31] : cleanName;
                            string candidate = baseName;
                            int suffix = 2;
                            while (!usedSheetNames.Add(candidate))
                            {
                                string suf = $"_{suffix++}";
                                candidate = (baseName.Length + suf.Length > 31 ? baseName[..(31 - suf.Length)] : baseName) + suf;
                            }
                            sh.Name = candidate;
                            wbDirty = true;
                        }
                        else
                        {
                            usedSheetNames.Add(origName);
                        }
                    }
                    if (wb.Workbook.DefinedNames is not null)
                    {
                        foreach (S.DefinedName dn in wb.Workbook.DefinedNames.Elements<S.DefinedName>())
                        {
                            string orig = dn.Text;
                            string rep = ApplyPairs(orig, pairs);
                            if (!string.Equals(orig, rep, StringComparison.Ordinal)) { dn.Text = rep; wbDirty = true; }
                        }
                    }
                    if (wbDirty) wb.Workbook.Save();
                }

                if (wb.SharedStringTablePart?.SharedStringTable is S.SharedStringTable sst)
                {
                    foreach (S.SharedStringItem si in sst.Elements<S.SharedStringItem>())
                    {
                        string orig = si.InnerText;
                        string replaced = ApplyPairs(orig, pairs);
                        if (!string.Equals(orig, replaced, StringComparison.Ordinal))
                        {
                            si.RemoveAllChildren();
                            si.AppendChild(new S.Text(replaced) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve });
                        }
                    }
                    sst.Save();
                }

                foreach (WorksheetPart wsp in wb.WorksheetParts)
                {
                    ScrubHyperlinkRelationships(wsp, pairs);
                    if (wsp.DrawingsPart is not null)
                    {
                        foreach (ChartPart cp in wsp.DrawingsPart.ChartParts)
                        {
                            if (cp.ChartSpace is null) continue;
                            bool chDirty = false;
                            foreach (var leaf in cp.ChartSpace.Descendants<DocumentFormat.OpenXml.OpenXmlLeafTextElement>())
                            {
                                string orig = leaf.Text;
                                if (string.IsNullOrEmpty(orig)) continue;
                                string rep = ApplyPairs(orig, pairs);
                                if (!string.Equals(orig, rep, StringComparison.Ordinal)) { leaf.Text = rep; chDirty = true; }
                            }
                            if (chDirty) cp.ChartSpace.Save();
                        }
                    }
                    if (wsp.Worksheet is null) continue;
                    bool dirty = false;
                    foreach (S.Cell c in wsp.Worksheet.Descendants<S.Cell>())
                    {
                        if (c.CellFormula is not null && !string.IsNullOrEmpty(c.CellFormula.Text))
                        {
                            string repF = ApplyPairs(c.CellFormula.Text, pairs);
                            if (!string.Equals(c.CellFormula.Text, repF, StringComparison.Ordinal))
                            {
                                c.CellFormula.Remove();
                                string displayVal = c.CellValue is not null ? ApplyPairs(c.CellValue.Text, pairs) : repF;
                                c.CellValue?.Remove();
                                c.DataType = S.CellValues.InlineString;
                                c.InlineString = new S.InlineString(new S.Text(displayVal) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve });
                                dirty = true;
                                continue;
                            }
                        }

                        if (c.InlineString is not null)
                        {
                            string orig = c.InlineString.InnerText;
                            string rep = ApplyPairs(orig, pairs);
                            if (!string.Equals(orig, rep, StringComparison.Ordinal))
                            {
                                c.InlineString.RemoveAllChildren();
                                c.InlineString.AppendChild(new S.Text(rep) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve });
                                dirty = true;
                            }
                        }
                        else if (c.DataType?.Value == S.CellValues.String && c.CellValue is not null)
                        {
                            string rep = ApplyPairs(c.CellValue.Text, pairs);
                            if (!string.Equals(c.CellValue.Text, rep, StringComparison.Ordinal))
                            {
                                c.CellValue.Text = rep;
                                dirty = true;
                            }
                        }
                        else if ((c.DataType is null || c.DataType.Value == S.CellValues.Number) && c.CellValue is not null)
                        {
                            string normNum = NormalizeExcelNumericForScan(c.CellValue.Text);
                            string rep = ApplyPairs(normNum, pairs);
                            if (!string.Equals(normNum, rep, StringComparison.Ordinal))
                            {
                                c.CellFormula?.Remove();
                                c.CellValue.Remove();
                                c.DataType = S.CellValues.InlineString;
                                c.InlineString = new S.InlineString(new S.Text(rep) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve });
                                dirty = true;
                            }
                        }
                    }
                    foreach (S.HeaderFooter hf in wsp.Worksheet.Descendants<S.HeaderFooter>())
                    {
                        void ScrubHf(DocumentFormat.OpenXml.OpenXmlLeafTextElement? el)
                        {
                            if (el is null || string.IsNullOrEmpty(el.Text)) return;
                            string rep = ApplyPairs(el.Text, pairs);
                            if (!string.Equals(el.Text, rep, StringComparison.Ordinal)) { el.Text = rep; dirty = true; }
                        }
                        ScrubHf(hf.OddHeader); ScrubHf(hf.OddFooter);
                        ScrubHf(hf.EvenHeader); ScrubHf(hf.EvenFooter);
                        ScrubHf(hf.FirstHeader); ScrubHf(hf.FirstFooter);
                    }
                    if (dirty) wsp.Worksheet.Save();

                    if (wsp.WorksheetCommentsPart?.Comments is S.Comments xCmts)
                    {
                        bool cDirty = false;
                        foreach (S.Comment cmt in xCmts.Descendants<S.Comment>())
                        {
                            if (cmt.CommentText is null) continue;
                            string orig = cmt.CommentText.InnerText;
                            string rep = ApplyPairs(orig, pairs);
                            if (!string.Equals(orig, rep, StringComparison.Ordinal))
                            {
                                cmt.CommentText.RemoveAllChildren();
                                cmt.CommentText.AppendChild(new S.Text(rep) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve });
                                cDirty = true;
                            }
                        }
                        if (cDirty) xCmts.Save();
                    }
                }
            }
        }
        byte[] result = ms.ToArray();
        VerifyOpenXmlPackageNoLeaks(result, pairs, "Excel (.xlsx)");
        return result;
    }

    private static byte[] RedactTextBytes(byte[] textBytes, List<BulkRedactionMatch> selected, Func<string, string, string> resolver)
    {
        var pairs = BuildReplacementPairs(selected, resolver);
        string text = DecodeTextDetectEncoding(textBytes, out Encoding enc);
        string updated = ApplyPairs(text, pairs);
        using var outMs = new MemoryStream();
        byte[] preamble = enc.GetPreamble();
        if (preamble.Length > 0) outMs.Write(preamble, 0, preamble.Length);
        byte[] body = enc.GetBytes(updated);
        outMs.Write(body, 0, body.Length);
        return outMs.ToArray();
    }

    /// <summary>Restores reversible placeholders ([PAN_1], [CLIENT_1], ...) back to original client values in a .docx, .xlsx, .txt/.csv, or .zip.</summary>
    public static int RestorePlaceholders(string inputPath, string restoreMapPath, string outputPath)
    {
        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(restoreMapPath)) ?? [];
        if (map.Count == 0) throw new InvalidOperationException("Restore map is empty.");

        var pairs = map.OrderByDescending(kv => kv.Key.Length)
            .Select(kv => (Find: kv.Key, Replace: kv.Value))
            .ToList();

        string ext = Path.GetExtension(inputPath).ToLowerInvariant();
        if (ext == ".zip")
        {
            int count = 0;
            long totalBytes = 0;
            int entryCount = 0;
            string tmpOut = $"{outputPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var inZip = ZipFile.OpenRead(inputPath))
                using (var outFs = new FileStream(tmpOut, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var outZip = new ZipArchive(outFs, ZipArchiveMode.Create))
                {
                    var usedOutPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (ZipArchiveEntry e in inZip.Entries)
                    {
                        if (string.IsNullOrEmpty(e.Name)) continue;
                        if (++entryCount > 5000)
                            throw new InvalidOperationException("Archive exceeds 5,000 entry safety limit.");
                        string safeName = EnsureUniqueEntryPath(e.FullName, usedOutPaths);
                        if (string.IsNullOrEmpty(safeName)) continue;

                        using var es = e.Open();
                        byte[] bytes = ReadEntryCapped(es, ref totalBytes, 250L * 1024 * 1024);
                        byte[] restored = RestoreBytesByExt(bytes, Path.GetExtension(e.Name), pairs, ref count);
                        var oe = outZip.CreateEntry(safeName, CompressionLevel.Optimal);
                        using var os = oe.Open();
                        os.Write(restored, 0, restored.Length);
                    }
                }
                File.Move(tmpOut, outputPath, overwrite: true);
                return count;
            }
            finally
            {
                try { if (File.Exists(tmpOut)) File.Delete(tmpOut); } catch (Exception) { /* Best-effort temp file cleanup */ }
            }
        }
        else
        {
            int count = 0;
            byte[] restored = RestoreBytesByExt(File.ReadAllBytes(inputPath), ext, pairs, ref count);
            PdfOperations.SaveAtomic(outputPath, restored);
            return count;
        }
    }

    private static byte[] RestoreBytesByExt(byte[] bytes, string ext, List<(string Find, string Replace)> pairs, ref int filesTouched)
    {
        string low = ext.ToLowerInvariant();
        if (low == ".docx")
        {
            using var ms = new MemoryStream();
            ms.Write(bytes, 0, bytes.Length);
            ms.Position = 0;
            using (var doc = WordprocessingDocument.Open(ms, true))
            {
                int hits = 0;
                if (doc.MainDocumentPart?.Document?.Body is W.Body b) hits += ReplaceInWordParagraphs(b.Descendants<W.Paragraph>(), pairs);
                if (doc.MainDocumentPart is not null)
                {
                    if (ScrubHyperlinkRelationshipsCount(doc.MainDocumentPart, pairs) > 0) hits++;
                    foreach (HeaderPart hp in doc.MainDocumentPart.HeaderParts)
                    {
                        if (ScrubHyperlinkRelationshipsCount(hp, pairs) > 0) hits++;
                        if (hp.Header is not null && ReplaceInWordParagraphs(hp.Header.Descendants<W.Paragraph>(), pairs) > 0) { hp.Header.Save(); hits++; }
                    }
                    foreach (FooterPart fp in doc.MainDocumentPart.FooterParts)
                    {
                        if (ScrubHyperlinkRelationshipsCount(fp, pairs) > 0) hits++;
                        if (fp.Footer is not null && ReplaceInWordParagraphs(fp.Footer.Descendants<W.Paragraph>(), pairs) > 0) { fp.Footer.Save(); hits++; }
                    }
                    if (doc.MainDocumentPart.WordprocessingCommentsPart is { } cmtsPart)
                    {
                        if (ScrubHyperlinkRelationshipsCount(cmtsPart, pairs) > 0) hits++;
                        if (cmtsPart.Comments is W.Comments cmts && ReplaceInWordParagraphs(cmts.Descendants<W.Paragraph>(), pairs) > 0) { cmts.Save(); hits++; }
                    }
                    if (doc.MainDocumentPart.FootnotesPart is { } fnsPart)
                    {
                        if (ScrubHyperlinkRelationshipsCount(fnsPart, pairs) > 0) hits++;
                        if (fnsPart.Footnotes is W.Footnotes fns && ReplaceInWordParagraphs(fns.Descendants<W.Paragraph>(), pairs) > 0) { fns.Save(); hits++; }
                    }
                    if (doc.MainDocumentPart.EndnotesPart is { } ensPart)
                    {
                        if (ScrubHyperlinkRelationshipsCount(ensPart, pairs) > 0) hits++;
                        if (ensPart.Endnotes is W.Endnotes ens && ReplaceInWordParagraphs(ens.Descendants<W.Paragraph>(), pairs) > 0) { ens.Save(); hits++; }
                    }
                }
                if (hits > 0) filesTouched++;
                doc.MainDocumentPart?.Document?.Save();
            }
            return ms.ToArray();
        }
        if (low == ".xlsx")
        {
            using var ms = new MemoryStream();
            ms.Write(bytes, 0, bytes.Length);
            ms.Position = 0;
            using (var doc = SpreadsheetDocument.Open(ms, true))
            {
                bool touched = false;
                WorkbookPart? wb = doc.WorkbookPart;
                if (wb?.SharedStringTablePart?.SharedStringTable is S.SharedStringTable sst)
                {
                    foreach (S.SharedStringItem si in sst.Elements<S.SharedStringItem>())
                    {
                        string o = si.InnerText, r = ApplyPairs(o, pairs);
                        if (!string.Equals(o, r, StringComparison.Ordinal))
                        {
                            si.RemoveAllChildren();
                            si.AppendChild(new S.Text(r) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve });
                            touched = true;
                        }
                    }
                    if (touched) sst.Save();
                }
                if (wb is not null)
                {
                    var sheetPairs = pairs.Select(p => (
                        Find: new string(p.Find.Select(ch => ch is '[' or ']' or '*' or '?' or '/' or '\\' or ':' ? '_' : ch).ToArray()),
                        Replace: p.Replace)).ToList();
                    if (wb.Workbook is not null)
                    {
                        bool wbDirty = false;
                        if (wb.Workbook.Sheets is not null)
                        {
                            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (S.Sheet sh in wb.Workbook.Sheets.Elements<S.Sheet>())
                            {
                                string? orig = sh.Name?.Value;
                                if (string.IsNullOrEmpty(orig)) continue;
                                string rep = ApplyPairs(ApplyPairs(orig, pairs), sheetPairs);
                                if (!string.Equals(orig, rep, StringComparison.Ordinal))
                                {
                                    string clean = new string(rep.Select(ch => ch is '[' or ']' or '*' or '?' or '/' or '\\' or ':' ? '_' : ch).ToArray()).Trim();
                                    if (clean.Length == 0) clean = orig;
                                    string baseN = clean.Length > 31 ? clean[..31] : clean;
                                    string cand = baseN;
                                    int suf = 2;
                                    while (!usedNames.Add(cand))
                                    {
                                        string sfx = $"_{suf++}";
                                        cand = (baseN.Length + sfx.Length > 31 ? baseN[..(31 - sfx.Length)] : baseN) + sfx;
                                    }
                                    sh.Name = cand;
                                    wbDirty = touched = true;
                                }
                                else usedNames.Add(orig);
                            }
                        }
                        if (wb.Workbook.DefinedNames is not null)
                        {
                            foreach (S.DefinedName dn in wb.Workbook.DefinedNames.Elements<S.DefinedName>())
                            {
                                string o = dn.Text, r = ApplyPairs(o, pairs);
                                if (!string.Equals(o, r, StringComparison.Ordinal)) { dn.Text = r; wbDirty = touched = true; }
                            }
                        }
                        if (wbDirty) wb.Workbook.Save();
                    }

                    foreach (WorksheetPart wsp in wb.WorksheetParts)
                    {
                        if (ScrubHyperlinkRelationshipsCount(wsp, pairs) > 0) touched = true;
                        if (wsp.DrawingsPart is not null)
                        {
                            foreach (ChartPart cp in wsp.DrawingsPart.ChartParts)
                            {
                                if (cp.ChartSpace is null) continue;
                                bool chDirty = false;
                                foreach (var leaf in cp.ChartSpace.Descendants<DocumentFormat.OpenXml.OpenXmlLeafTextElement>())
                                {
                                    string o = leaf.Text;
                                    if (string.IsNullOrEmpty(o)) continue;
                                    string r = ApplyPairs(o, pairs);
                                    if (!string.Equals(o, r, StringComparison.Ordinal)) { leaf.Text = r; chDirty = touched = true; }
                                }
                                if (chDirty) cp.ChartSpace.Save();
                            }
                        }
                        if (wsp.Worksheet is not null)
                        {
                            bool d = false;
                            foreach (S.Cell c in wsp.Worksheet.Descendants<S.Cell>())
                            {
                                if (c.InlineString is not null)
                                {
                                    string o = c.InlineString.InnerText, r = ApplyPairs(o, pairs);
                                    if (!string.Equals(o, r, StringComparison.Ordinal))
                                    {
                                        c.InlineString.RemoveAllChildren();
                                        c.InlineString.AppendChild(new S.Text(r) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve });
                                        d = touched = true;
                                    }
                                }
                                else if (c.DataType?.Value == S.CellValues.String && c.CellValue is not null)
                                {
                                    string r = ApplyPairs(c.CellValue.Text, pairs);
                                    if (!string.Equals(c.CellValue.Text, r, StringComparison.Ordinal))
                                    {
                                        c.CellValue.Text = r;
                                        d = touched = true;
                                    }
                                }
                            }
                            foreach (S.HeaderFooter hf in wsp.Worksheet.Descendants<S.HeaderFooter>())
                            {
                                void RestoreHf(DocumentFormat.OpenXml.OpenXmlLeafTextElement? el)
                                {
                                    if (el is null || string.IsNullOrEmpty(el.Text)) return;
                                    string r = ApplyPairs(el.Text, pairs);
                                    if (!string.Equals(el.Text, r, StringComparison.Ordinal)) { el.Text = r; d = touched = true; }
                                }
                                RestoreHf(hf.OddHeader); RestoreHf(hf.OddFooter);
                                RestoreHf(hf.EvenHeader); RestoreHf(hf.EvenFooter);
                                RestoreHf(hf.FirstHeader); RestoreHf(hf.FirstFooter);
                            }
                            if (d) wsp.Worksheet.Save();
                        }
                        if (wsp.WorksheetCommentsPart?.Comments is S.Comments xCmts)
                        {
                            bool cDirty = false;
                            foreach (S.Comment cmt in xCmts.Descendants<S.Comment>())
                            {
                                if (cmt.CommentText is null) continue;
                                string o = cmt.CommentText.InnerText, r = ApplyPairs(o, pairs);
                                if (!string.Equals(o, r, StringComparison.Ordinal))
                                {
                                    cmt.CommentText.RemoveAllChildren();
                                    cmt.CommentText.AppendChild(new S.Text(r) { Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve });
                                    cDirty = touched = true;
                                }
                            }
                            if (cDirty) xCmts.Save();
                        }
                    }
                }
                if (touched) filesTouched++;
            }
            return ms.ToArray();
        }
        if (low is ".txt" or ".csv" or ".md" or ".json")
        {
            string o = DecodeTextDetectEncoding(bytes, out Encoding encDet);
            string r = ApplyPairs(o, pairs);
            if (!string.Equals(o, r, StringComparison.Ordinal)) filesTouched++;
            var b = encDet.GetBytes(r); var pre = encDet.GetPreamble(); return pre.Length > 0 ? [.. pre, .. b] : b;
        }
        return bytes;
    }

    private static int ReplaceInWordParagraphs(IEnumerable<W.Paragraph> paragraphs, List<(string Find, string Replace)> pairs)
    {
        static bool ScrubSplitNodes<T>(List<T> nodes, List<(string Find, string Replace)> reps)
            where T : DocumentFormat.OpenXml.OpenXmlLeafTextElement
        {
            if (nodes.Count == 0) return false;
            string joined = string.Concat(nodes.Select(n => n.Text));
            string updated = ApplyPairs(joined, reps);
            if (string.Equals(joined, updated, StringComparison.Ordinal)) return false;

            foreach (T n in nodes)
            {
                string r = ApplyPairs(n.Text, reps);
                if (!string.Equals(n.Text, r, StringComparison.Ordinal))
                {
                    n.Text = r;
                    if (n is W.Text wt) wt.Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve;
                    else if (n is W.DeletedText dt) dt.Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve;
                }
            }
            string after = string.Concat(nodes.Select(n => n.Text));
            if (!string.Equals(after, updated, StringComparison.Ordinal))
            {
                nodes[0].Text = updated;
                if (nodes[0] is W.Text wt0) wt0.Space = DocumentFormat.OpenXml.SpaceProcessingModeValues.Preserve;
                for (int i = 1; i < nodes.Count; i++) nodes[i].Text = string.Empty;
            }
            return true;
        }

        int replacedCount = 0;
        foreach (W.Paragraph p in paragraphs)
        {
            bool touched = false;
            touched |= ScrubSplitNodes(p.Descendants<W.Text>().ToList(), pairs);
            touched |= ScrubSplitNodes(p.Descendants<W.DeletedText>().ToList(), pairs);
            touched |= ScrubSplitNodes(p.Descendants<W.FieldCode>().ToList(), pairs);
            foreach (W.SimpleField sf in p.Descendants<W.SimpleField>())
            {
                string? instr = sf.Instruction?.Value;
                if (!string.IsNullOrEmpty(instr))
                {
                    string rep = ApplyPairs(instr, pairs);
                    if (!string.Equals(instr, rep, StringComparison.Ordinal)) { sf.Instruction = rep; touched = true; }
                }
            }
            if (touched) replacedCount++;
        }
        return replacedCount;
    }

    private static List<(string Find, string Replace)> BuildReplacementPairs(List<BulkRedactionMatch> selected, Func<string, string, string> resolver)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (BulkRedactionMatch m in selected)
        {
            if (string.IsNullOrWhiteSpace(m.MatchedText) || m.Category == "QR Code") continue;
            dict[m.MatchedText] = resolver(m.Category, m.MatchedText);
        }
        return dict.OrderByDescending(kv => kv.Key.Length).Select(kv => (kv.Key, kv.Value)).ToList();
    }

    private static string ApplyPairs(string input, List<(string Find, string Replace)> pairs)
    {
        string cur = input;
        foreach (var (find, rep) in pairs)
        {
            if (find.Length > 0 && cur.Contains(find, StringComparison.OrdinalIgnoreCase))
                cur = cur.Replace(find, rep, StringComparison.OrdinalIgnoreCase);
        }
        return cur;
    }

    private static void StripOpenXmlProperties(OpenXmlPackage pkg)
    {
        try
        {
            pkg.PackageProperties.Creator = string.Empty;
            pkg.PackageProperties.LastModifiedBy = string.Empty;
            pkg.PackageProperties.Title = string.Empty;
            pkg.PackageProperties.Subject = string.Empty;
            pkg.PackageProperties.Description = string.Empty;
            pkg.PackageProperties.Keywords = string.Empty;
        }
        catch (Exception ex) { AppLogger.Warn("BulkRedact", "OpenXML property strip skipped", ex.Message); }
    }

    private static string NormalizeExcelNumericForScan(string raw)
    {
        string s = raw.Trim();
        if (s.Length == 0) return s;
        if ((s.Contains('E') || s.Contains('e')) &&
            decimal.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out decimal dec) &&
            dec == Math.Truncate(dec))
        {
            return dec.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        }
        return s;
    }

    private static async Task PropagateMatchesAcrossPlanAsync(List<BulkRedactionFileItem> items, PiiScanOptions options, CancellationToken ct)
    {
        if (items.Count <= 1) return;

        var sharedTerms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string kw in options.CustomKeywords)
        {
            string c = kw.Trim();
            if (c.Length >= 3) sharedTerms.TryAdd(c, "Keyword");
        }
        foreach (BulkRedactionFileItem fi in items)
        {
            foreach (BulkRedactionMatch m in fi.Matches)
            {
                if (!m.Selected || m.Category == "QR Code") continue;
                string v = m.MatchedText.Trim();
                if (v.Length < 4 || v.Length > 100) continue;
                sharedTerms.TryAdd(v, m.Category);
            }
        }
        if (sharedTerms.Count == 0) return;

        var termList = sharedTerms.Select(kv => (Category: kv.Value, Term: kv.Key))
            .OrderByDescending(t => t.Term.Length)
            .ToList();

        foreach (BulkRedactionFileItem item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Warning is not null) continue;
            var existingVals = new HashSet<string>(item.Matches.Select(m => m.MatchedText.Trim()), StringComparer.OrdinalIgnoreCase);

            if (item.FileKind == "PDF")
            {
                var missing = termList.Where(t => !existingVals.Contains(t.Term)).ToList();
                if (missing.Count == 0) continue;
                try
                {
                    using var eng = PdfEngine.OpenBytes(item.SourceBytes, item.RelativePath, Path.GetFileName(item.RelativePath));
                    List<PiiCandidate> extra = await PdfRedaction.FindTermsInPdfAsync(eng, missing, options.AutoOcrScannedPages, ct).ConfigureAwait(false);
                    foreach (PiiCandidate h in extra)
                    {
                        item.Matches.Add(new BulkRedactionMatch
                        {
                            Selected = true,
                            RelativePath = item.RelativePath,
                            FileKind = "PDF",
                            LocationLabel = $"Page {h.PageIndex + 1} (Cross-File)",
                            Category = h.Category,
                            MatchedText = h.MatchedText,
                            PageIndex = h.PageIndex,
                            PdfRects = h.Rects
                        });
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { AppLogger.Warn("BulkRedact", $"Audit PDF scan skipped on '{item.RelativePath}'", ex.Message); }
            }
            else if (item.FileKind is "Word" or "Excel" or "Text")
            {
                string rawCorpus = ExtractRawSearchableText(item);
                if (string.IsNullOrEmpty(rawCorpus)) continue;
                foreach (var (cat, term) in termList)
                {
                    if (existingVals.Contains(term)) continue;
                    if (rawCorpus.Contains(term, StringComparison.OrdinalIgnoreCase))
                    {
                        existingVals.Add(term);
                        item.Matches.Add(new BulkRedactionMatch
                        {
                            Selected = true,
                            RelativePath = item.RelativePath,
                            FileKind = item.FileKind,
                            LocationLabel = "Cross-File",
                            Category = cat,
                            MatchedText = term
                        });
                    }
                }
            }
        }
    }

    private static string ExtractRawSearchableText(BulkRedactionFileItem item)
    {
        try
        {
            if (item.FileKind == "Text") return DecodeTextDetectEncoding(item.SourceBytes, out _);
            if (item.FileKind == "Word")
            {
                using var ms = new MemoryStream(item.SourceBytes, writable: false);
                using var doc = WordprocessingDocument.Open(ms, false);
                var sb = new StringBuilder();
                if (doc.MainDocumentPart?.Document?.Body is W.Body b) sb.AppendLine(b.InnerText);
                if (doc.MainDocumentPart is not null)
                {
                    foreach (HeaderPart hp in doc.MainDocumentPart.HeaderParts)
                    {
                        if (hp.Header is not null) sb.AppendLine(hp.Header.InnerText);
                        foreach (HyperlinkRelationship hr in hp.HyperlinkRelationships) sb.AppendLine(hr.Uri.OriginalString);
                    }
                    foreach (FooterPart fp in doc.MainDocumentPart.FooterParts)
                    {
                        if (fp.Footer is not null) sb.AppendLine(fp.Footer.InnerText);
                        foreach (HyperlinkRelationship hr in fp.HyperlinkRelationships) sb.AppendLine(hr.Uri.OriginalString);
                    }
                    if (doc.MainDocumentPart.WordprocessingCommentsPart?.Comments is W.Comments cmts) sb.AppendLine(cmts.InnerText);
                    if (doc.MainDocumentPart.FootnotesPart?.Footnotes is W.Footnotes fns) sb.AppendLine(fns.InnerText);
                    if (doc.MainDocumentPart.EndnotesPart?.Endnotes is W.Endnotes ens) sb.AppendLine(ens.InnerText);
                    foreach (HyperlinkRelationship hr in doc.MainDocumentPart.HyperlinkRelationships) sb.AppendLine(hr.Uri.OriginalString);
                }
                return sb.ToString();
            }
            if (item.FileKind == "Excel")
            {
                using var ms = new MemoryStream(item.SourceBytes, writable: false);
                using var doc = SpreadsheetDocument.Open(ms, false);
                var sb = new StringBuilder();
                WorkbookPart? wb = doc.WorkbookPart;
                if (wb?.SharedStringTablePart?.SharedStringTable is S.SharedStringTable sst)
                    foreach (S.SharedStringItem si in sst.Elements<S.SharedStringItem>()) sb.AppendLine(si.InnerText);
                if (wb?.Workbook?.Sheets is not null)
                    foreach (S.Sheet sh in wb.Workbook.Sheets.Elements<S.Sheet>()) if (!string.IsNullOrEmpty(sh.Name?.Value)) sb.AppendLine(sh.Name.Value);
                if (wb?.Workbook?.DefinedNames is not null)
                    foreach (S.DefinedName dn in wb.Workbook.DefinedNames.Elements<S.DefinedName>()) sb.AppendLine(dn.Text);
                if (wb is not null)
                {
                    foreach (WorksheetPart wsp in wb.WorksheetParts)
                    {
                        foreach (HyperlinkRelationship hr in wsp.HyperlinkRelationships) sb.AppendLine(hr.Uri.OriginalString);
                        if (wsp.WorksheetCommentsPart?.Comments is S.Comments xCmts)
                            foreach (S.Comment cmt in xCmts.Descendants<S.Comment>()) if (cmt.CommentText is not null) sb.AppendLine(cmt.CommentText.InnerText);
                        if (wsp.Worksheet is null) continue;
                        foreach (S.Cell c in wsp.Worksheet.Descendants<S.Cell>())
                        {
                            if (c.InlineString is not null) sb.AppendLine(c.InlineString.InnerText);
                            else if (c.CellValue is not null) sb.AppendLine(NormalizeExcelNumericForScan(c.CellValue.Text));
                            if (!string.IsNullOrWhiteSpace(c.CellFormula?.Text)) sb.AppendLine(c.CellFormula.Text);
                        }
                        foreach (S.HeaderFooter hf in wsp.Worksheet.Descendants<S.HeaderFooter>())
                        {
                            sb.AppendLine(hf.OddHeader?.Text).AppendLine(hf.OddFooter?.Text)
                              .AppendLine(hf.EvenHeader?.Text).AppendLine(hf.EvenFooter?.Text)
                              .AppendLine(hf.FirstHeader?.Text).AppendLine(hf.FirstFooter?.Text);
                        }
                    }
                }
                return sb.ToString();
            }
        }
        catch (Exception ex) { AppLogger.Warn("BulkRedact", "Text extraction for audit skipped", ex.Message); }
        return string.Empty;
    }

    private static string ScrubSensitiveEntryPath(
        string relPath,
        BulkRedactionPlan plan,
        HashSet<string> usedOutPaths,
        Func<string, string, string> resolver)
    {
        var allTerms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string kw in plan.Options.CustomKeywords)
            if (kw.Trim().Length >= 3) allTerms.TryAdd(kw.Trim(), "Keyword");
        foreach (BulkRedactionFileItem fi in plan.Files)
        {
            foreach (BulkRedactionMatch m in fi.Matches.Where(x => x.Selected && x.Category != "QR Code"))
                if (m.MatchedText.Trim().Length >= 4) allTerms.TryAdd(m.MatchedText.Trim(), m.Category);
            foreach (string extra in fi.CustomExtraTerms)
                if (extra.Trim().Length >= 3) allTerms.TryAdd(extra.Trim(), "Custom");
        }

        string ext = Path.GetExtension(relPath);
        string withoutExt = ext.Length > 0 ? relPath[..^ext.Length] : relPath;

        foreach (TextPiiMatch fm in PdfRedaction.ScanTextForPii(withoutExt.Replace('_', ' '), plan.Options))
            if (fm.MatchedText.Length >= 4) allTerms.TryAdd(fm.MatchedText, fm.Category);

        string scrubbed = withoutExt;
        foreach (var kv in allTerms.OrderByDescending(k => k.Key.Length))
        {
            if (scrubbed.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
            {
                string rep = resolver(kv.Value, kv.Key);
                foreach (char bad in Path.GetInvalidFileNameChars()) rep = rep.Replace(bad, '_');
                scrubbed = scrubbed.Replace(kv.Key, rep, StringComparison.OrdinalIgnoreCase);
            }
        }

        return EnsureUniqueEntryPath(scrubbed + ext, usedOutPaths);
    }

    private static string EnsureUniqueEntryPath(string relPath, HashSet<string> used)
    {
        string clean = SanitizeZipRelPath(relPath);
        if (string.IsNullOrEmpty(clean)) return string.Empty;
        string candidate = clean;
        int n = 2;
        while (!used.Add(candidate))
        {
            string dir = Path.GetDirectoryName(clean)?.Replace('\\', '/') ?? "";
            string stem = Path.GetFileNameWithoutExtension(clean);
            string ext = Path.GetExtension(clean);
            candidate = string.IsNullOrEmpty(dir) ? $"{stem}_{n++}{ext}" : $"{dir}/{stem}_{n++}{ext}";
        }
        return candidate;
    }

    internal static byte[] ReadEntryCapped(Stream entryStream, ref long cumulativeBytes, long maxTotalBytes = 250L * 1024 * 1024)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[65536];
        int n;
        while ((n = entryStream.Read(buf, 0, buf.Length)) > 0)
        {
            cumulativeBytes += n;
            if (cumulativeBytes > maxTotalBytes)
                throw new InvalidOperationException($"Archive exceeds {maxTotalBytes / (1024 * 1024)} MB safety expansion limit.");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private static async Task<byte[]> ReadEntryCappedAsync(
        Stream entryStream,
        Func<long> getTotal,
        Action<long> addTotal,
        long maxTotalBytes,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[65536];
        int n;
        while ((n = await entryStream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false)) > 0)
        {
            addTotal(n);
            if (getTotal() > maxTotalBytes)
                throw new InvalidOperationException($"Archive exceeds {maxTotalBytes / (1024 * 1024)} MB safety expansion limit.");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    internal static string SanitizeZipRelPath(string raw)
    {
        string norm = (raw ?? string.Empty).Replace('\\', '/').TrimStart('/');
        var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(seg => seg.Trim())
            .Where(seg => seg.Length > 0 && seg != "." && seg != ".." && !seg.Contains(':') && !seg.Any(c => c < 32))
            .ToArray();
        return string.Join("/", parts);
    }

    /// <summary>Builds a live redacted text preview for Word (.docx), Excel (.xlsx), or Text/CSV files during full-screen review.</summary>
    public static string BuildOfficeLivePreviewText(BulkRedactionFileItem item, BulkRedactionMode mode)
    {
        var selected = item.Matches.Where(m => m.Selected).ToList();
        foreach (string extra in item.CustomExtraTerms)
        {
            if (!string.IsNullOrWhiteSpace(extra))
                selected.Add(new BulkRedactionMatch { RelativePath = item.RelativePath, FileKind = item.FileKind, LocationLabel = "Manual", Category = "Custom", MatchedText = extra.Trim() });
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var counters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string Resolve(string cat, string val)
        {
            if (mode == BulkRedactionMode.Permanent) return "[REDACTED]";
            if (map.TryGetValue(val, out string? ex)) return ex;
            string tag = new string(cat.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
            if (string.IsNullOrEmpty(tag)) tag = "PII";
            int n = counters.GetValueOrDefault(tag, 0) + 1;
            counters[tag] = n;
            return map[val] = $"[{tag}_{n}]";
        }
        var pairs = BuildReplacementPairs(selected, Resolve);

        try
        {
            if (item.FileKind == "Word")
            {
                using var ms = new MemoryStream(item.SourceBytes, writable: false);
                using var doc = WordprocessingDocument.Open(ms, false);
                var sb = new StringBuilder();
                if (doc.MainDocumentPart is not null)
                {
                    foreach (HeaderPart hp in doc.MainDocumentPart.HeaderParts)
                    {
                        if (hp.Header is null) continue;
                        string t = ApplyPairs(hp.Header.InnerText, pairs).Trim();
                        if (!string.IsNullOrEmpty(t)) sb.AppendLine($"[HEADER] {t}");
                    }
                    if (doc.MainDocumentPart.Document?.Body is W.Body body)
                    {
                        foreach (W.Paragraph p in body.Descendants<W.Paragraph>())
                        {
                            string t = ApplyPairs(p.InnerText, pairs);
                            if (!string.IsNullOrWhiteSpace(t)) sb.AppendLine(t);
                        }
                    }
                    foreach (FooterPart fp in doc.MainDocumentPart.FooterParts)
                    {
                        if (fp.Footer is null) continue;
                        string t = ApplyPairs(fp.Footer.InnerText, pairs).Trim();
                        if (!string.IsNullOrEmpty(t)) sb.AppendLine($"[FOOTER] {t}");
                    }
                }
                return sb.Length > 0 ? sb.ToString() : "(Empty Word document)";
            }

            if (item.FileKind == "Excel")
            {
                using var ms = new MemoryStream(item.SourceBytes, writable: false);
                using var doc = SpreadsheetDocument.Open(ms, false);
                WorkbookPart? wb = doc.WorkbookPart;
                if (wb is null) return "(Empty Excel workbook)";

                var sharedStrings = new List<string>();
                if (wb.SharedStringTablePart?.SharedStringTable is S.SharedStringTable sst)
                {
                    foreach (S.SharedStringItem si in sst.Elements<S.SharedStringItem>())
                        sharedStrings.Add(si.InnerText);
                }

                var sb = new StringBuilder();
                int sIdx = 0;
                foreach (S.Sheet sheet in wb.Workbook?.Sheets?.Elements<S.Sheet>() ?? [])
                {
                    sIdx++;
                    string? relId = sheet.Id?.Value;
                    if (string.IsNullOrEmpty(relId) || wb.GetPartById(relId) is not WorksheetPart wsp || wsp.Worksheet is null) continue;
                    sb.AppendLine($"=== Sheet {sIdx}: {sheet.Name?.Value ?? $"Sheet{sIdx}"} ===");
                    int rowsShown = 0;
                    foreach (S.Row row in wsp.Worksheet.Descendants<S.Row>())
                    {
                        var cells = new List<string>();
                        foreach (S.Cell c in row.Elements<S.Cell>())
                        {
                            string val = "";
                            if (c.InlineString is not null) val = c.InlineString.InnerText;
                            else if (c.DataType?.Value == S.CellValues.SharedString && int.TryParse(c.CellValue?.Text, out int idx) && idx >= 0 && idx < sharedStrings.Count)
                                val = sharedStrings[idx];
                            else if (c.CellValue is not null) val = c.CellValue.Text;
                            cells.Add(ApplyPairs(val, pairs));
                        }
                        if (cells.Any(x => !string.IsNullOrWhiteSpace(x)))
                        {
                            sb.AppendLine(string.Join("  |  ", cells));
                            if (++rowsShown >= 400) { sb.AppendLine("... (preview truncated at 400 rows; full workbook is scrubbed on export)"); break; }
                        }
                    }
                    sb.AppendLine();
                }
                return sb.Length > 0 ? sb.ToString() : "(No visible cells)";
            }

            if (item.FileKind == "Text")
                return ApplyPairs(DecodeTextDetectEncoding(item.SourceBytes, out _), pairs);
        }
        catch (Exception ex)
        {
            return $"Preview unavailable: {ex.Message}";
        }
        return "(Binary file — copied unchanged)";
    }

    internal static BitmapSource LoadBitmapFromBytes(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.StreamSource = ms;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }
}

// ===========================================================================
// Universal ZIP / Multi-Format Auto-Redactor & Placeholder Restore Dialog
// ===========================================================================
public sealed class MultiFormatRedactDialog : FluentWindow
{
    private readonly List<string> _inputPaths = [];
    private readonly TextBlock _inputsSummary;
    private readonly CheckBox _chkPan, _chkAadhaar, _chkGstin, _chkTan, _chkDin, _chkMobile, _chkEmail, _chkIfsc, _chkBank, _chkNames, _chkQr, _chkAutoOcr, _chkScrubNames;
    private readonly TextBox _keywordsBox;
    private readonly RadioButton _rbPermanent;
    private readonly RadioButton _rbPlaceholders;
    private readonly ListBox _matchesList;
    private readonly TextBlock _statusText;
    private readonly Button _reviewBtn;
    private readonly Button _redactBtn;
    private readonly ObservableCollection<BulkRedactionMatch> _matches = [];
    private readonly CancellationTokenSource _dlgCts = new();
    private bool _isClosed;
    private bool _isScanning;
    private BulkRedactionPlan? _currentPlan;

    // Restore Tab controls
    private readonly TextBox _mapPathBox;
    private readonly TextBox _scrubbedFileBox;
    private readonly TextBlock _restoreStatus;

    public MultiFormatRedactDialog(IReadOnlyList<string>? initialPaths = null)
    {
        Grid body = DialogChrome.CreateShell(this, "Bulk Auto-Redactor (ZIP & Office)", 820, 650, resizable: true);
        Closed += (_, _) => { _isClosed = true; _dlgCts.Cancel(); _dlgCts.Dispose(); };
        var tabs = new TabControl();

        // --- TAB 1: Scan & Redact ZIP / PDF / Word / Excel / Images ---
        var tab1 = new TabItem { Header = "1. Scan & Redact ZIP / Office / PDF" };
        var g1 = new Grid();
        g1.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g1.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g1.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g1.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Card 1: Sources & Detection Rules
        var rulesStack = new StackPanel();
        var inputBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var addFilesBtn = new Button { Content = "+ Add ZIP / Files...", Padding = new Thickness(12, 5, 12, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) };
        var addFolderBtn = new Button { Content = "+ Add Folder...", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0) };
        var clearBtn = new Button { Content = "Clear", Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 10, 0) };
        addFilesBtn.Click += (_, _) => AddFilesOrZips();
        addFolderBtn.Click += (_, _) => AddFolder();
        DockPanel.SetDock(addFilesBtn, Dock.Left);
        DockPanel.SetDock(addFolderBtn, Dock.Left);
        DockPanel.SetDock(clearBtn, Dock.Left);
        _inputsSummary = new TextBlock { Text = "Drop or add a .zip, folder, or mixed PDF / Word (.docx) / Excel (.xlsx) / Image files", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _inputsSummary.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        inputBar.Children.Add(addFilesBtn);
        inputBar.Children.Add(addFolderBtn);
        inputBar.Children.Add(clearBtn);
        inputBar.Children.Add(_inputsSummary);
        rulesStack.Children.Add(inputBar);

        var checksWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        CheckBox Mk(string label, bool on) => new() { Content = label, IsChecked = on, Margin = new Thickness(0, 0, 14, 4), FontSize = 11.8 };
        _chkPan = Mk("PAN", true);
        _chkAadhaar = Mk("Aadhaar", true);
        _chkGstin = Mk("GSTIN", true);
        _chkTan = Mk("TAN", true);
        _chkDin = Mk("DIN/UDIN/CIN", true);
        _chkMobile = Mk("Mobile", true);
        _chkEmail = Mk("Email", true);
        _chkIfsc = Mk("IFSC", false);
        _chkBank = Mk("Bank A/C & UPI", true);
        _chkNames = Mk("Client Names & Addresses", true);
        _chkQr = Mk("QR Codes", true);
        _chkAutoOcr = Mk("Auto-OCR Scans/Images", true);
        _chkScrubNames = Mk("Scrub Filenames", true);
        foreach (CheckBox cb in new[] { _chkPan, _chkAadhaar, _chkGstin, _chkTan, _chkDin, _chkMobile, _chkEmail, _chkIfsc, _chkBank, _chkNames, _chkQr, _chkAutoOcr, _chkScrubNames })
            checksWrap.Children.Add(cb);
        rulesStack.Children.Add(checksWrap);

        _keywordsBox = new TextBox { Margin = new Thickness(0, 0, 0, 6) };
        var mfrProfRow = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var mfrProfLbl = new TextBlock { Text = "Saved Profile:", VerticalAlignment = VerticalAlignment.Center, FontSize = 11.6, Opacity = 0.80, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(mfrProfLbl, Dock.Left);
        var mfrProfCombo = new ComboBox { FontSize = 11.6, ItemsSource = RedactionProfileStore.LoadAll(), Margin = new Thickness(0, 0, 6, 0) };
        if (mfrProfCombo.Items.Count > 0) mfrProfCombo.SelectedIndex = 0;
        var mfrSaveProfBtn = new Button { Content = "Save Profile", Padding = new Thickness(8, 3, 8, 3), FontSize = 11.0 };
        DockPanel.SetDock(mfrSaveProfBtn, Dock.Right);
        mfrProfRow.Children.Add(mfrProfLbl);
        mfrProfRow.Children.Add(mfrSaveProfBtn);
        mfrProfRow.Children.Add(mfrProfCombo);
        mfrProfCombo.SelectionChanged += (_, _) =>
        {
            if (mfrProfCombo.SelectedItem is not RedactionProfile rp) return;
            _chkPan.IsChecked = rp.Pan; _chkAadhaar.IsChecked = rp.Aadhaar; _chkGstin.IsChecked = rp.Gstin;
            _chkTan.IsChecked = rp.Tan; _chkDin.IsChecked = rp.DinUdinCin; _chkMobile.IsChecked = rp.Mobile;
            _chkEmail.IsChecked = rp.Email; _chkIfsc.IsChecked = rp.Ifsc; _chkBank.IsChecked = rp.BankAndUpi;
            _chkNames.IsChecked = rp.ClientNamesAddresses; _chkQr.IsChecked = rp.QrCodes;
            _chkAutoOcr.IsChecked = rp.AutoOcr; _chkScrubNames.IsChecked = rp.ScrubFilenames;
            if (!rp.IsBuiltIn) _keywordsBox.Text = rp.CustomKeywordsCsv;
        };
        mfrSaveProfBtn.Click += (_, _) =>
        {
            var dlgName = new NoteInputDialog { Owner = this, Title = "Save Redaction Profile Name" };
            if (dlgName.ShowDialog() != true || string.IsNullOrWhiteSpace(dlgName.NoteText)) return;
            try
            {
                RedactionProfileStore.SaveUserProfile(new RedactionProfile(
                    dlgName.NoteText.Trim().Split('\n')[0], _chkPan.IsChecked == true, _chkAadhaar.IsChecked == true,
                    _chkGstin.IsChecked == true, _chkTan.IsChecked == true, _chkDin.IsChecked == true,
                    _chkMobile.IsChecked == true, _chkEmail.IsChecked == true, _chkIfsc.IsChecked == true,
                    _chkBank.IsChecked == true, _chkNames.IsChecked == true, _chkQr.IsChecked == true,
                    _chkAutoOcr.IsChecked == true, _chkScrubNames.IsChecked == true, _keywordsBox.Text.Trim()));
                mfrProfCombo.ItemsSource = RedactionProfileStore.LoadAll();
                mfrProfCombo.SelectedIndex = mfrProfCombo.Items.Count - 1;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Save Profile", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        rulesStack.Children.Add(mfrProfRow);
        rulesStack.Children.Add(DialogChrome.SectionLabel("Custom client names / keywords to redact across all files (comma-separated):"));
        rulesStack.Children.Add(_keywordsBox);

        var modeRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        _rbPermanent = new RadioButton
        {
            Content = new TextBlock { Text = "Permanent Redaction (Black boxes / [REDACTED])", FontSize = 12.0 },
            IsChecked = true,
            Margin = new Thickness(0, 0, 16, 4)
        };
        _rbPlaceholders = new RadioButton
        {
            Content = new TextBlock { Text = "Reversible Placeholders ([PAN_1] + Restore Map)", FontSize = 12.0 },
            Margin = new Thickness(0, 0, 8, 4)
        };
        modeRow.Children.Add(_rbPermanent);
        modeRow.Children.Add(_rbPlaceholders);
        rulesStack.Children.Add(modeRow);

        var ocrRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        ocrRow.Children.Add(new TextBlock { Text = "OCR Language:", VerticalAlignment = VerticalAlignment.Center, FontSize = 11.8, Opacity = 0.80, Margin = new Thickness(0, 0, 8, 0) });
        var bulkOcrChoices = PdfOcrService.GetLanguageChoices();
        var bulkOcrCombo = new ComboBox { Width = 330, FontSize = 11.8 };
        int bulkSelIdx = 0;
        for (int bi = 0; bi < bulkOcrChoices.Count; bi++)
        {
            bulkOcrCombo.Items.Add(bulkOcrChoices[bi].DisplayName);
            if (bulkOcrChoices[bi].Tag.Equals(PdfOcrService.DefaultLanguageTag, StringComparison.OrdinalIgnoreCase))
                bulkSelIdx = bi;
        }
        if (bulkOcrCombo.Items.Count > 0) bulkOcrCombo.SelectedIndex = bulkSelIdx;
        bulkOcrCombo.SelectionChanged += (_, _) =>
        {
            if (bulkOcrCombo.SelectedIndex >= 0 && bulkOcrCombo.SelectedIndex < bulkOcrChoices.Count)
                PdfOcrService.DefaultLanguageTag = bulkOcrChoices[bulkOcrCombo.SelectedIndex].Tag;
        };
        ocrRow.Children.Add(bulkOcrCombo);
        rulesStack.Children.Add(ocrRow);

        Border rulesCard = DialogChrome.SectionCard(
            "Sources, PII Rules & Output Mode",
            null,
            rulesStack,
            padding: new Thickness(12, 9, 12, 10));
        Grid.SetRow(rulesCard, 0);
        g1.Children.Add(rulesCard);

        // Row 1: Scan + Select/Deselect bar
        var scanRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var scanBtn = new Button { Content = "Scan All Files", Padding = new Thickness(14, 5, 14, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0) };
        var toggleBtn = new Button { Content = "Select / Deselect All", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 10, 0) };
        scanBtn.Click += async (_, _) => await RunScanAsync();
        toggleBtn.Click += (_, _) => ToggleAllMatches();
        DockPanel.SetDock(scanBtn, Dock.Left);
        DockPanel.SetDock(toggleBtn, Dock.Left);
        _statusText = new TextBlock { Text = "Ready — add a ZIP or files, then click 'Scan All Files'.", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        scanRow.Children.Add(scanBtn);
        scanRow.Children.Add(toggleBtn);
        scanRow.Children.Add(_statusText);
        Grid.SetRow(scanRow, 1);
        g1.Children.Add(scanRow);

        // Row 2: Grouped match checklist
        _matchesList = new ListBox
        {
            ItemsSource = _matches,
            Tag = "Add a ZIP, folder, or mixed Office/PDF files above, then click 'Scan All Files' to preview PII matches"
        };
        _matchesList.ItemTemplate = BuildBulkMatchCardTemplate(onCheckboxClick: null);
        Grid.SetRow(_matchesList, 2);
        g1.Children.Add(_matchesList);

        // Row 3: Sticky Action Bar
        var close1 = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(16, 6, 16, 6) };
        _reviewBtn = new Button { Content = "Review & Edit Full-Screen...", Padding = new Thickness(15, 6, 15, 6), FontWeight = FontWeights.SemiBold, IsEnabled = false };
        _reviewBtn.Click += (_, _) => OpenFullScreenReview();
        _redactBtn = new Button { Content = "Redact & Export Clean ZIP...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold, IsEnabled = false };
        _redactBtn.Click += async (_, _) => await RunExportAsync();
        clearBtn.Click += (_, _) => { _inputPaths.Clear(); _currentPlan = null; _matches.Clear(); _reviewBtn.IsEnabled = false; _redactBtn.IsEnabled = false; UpdateInputsSummary(); };
        Border footer1 = DialogChrome.CreateActionBar(null, [close1, _reviewBtn, _redactBtn]);
        Grid.SetRow(footer1, 3);
        g1.Children.Add(footer1);

        tab1.Content = g1;

        // --- TAB 2: 1-Click Placeholder Restore ---
        var tab2 = new TabItem { Header = "2. Restore Placeholders from Map" };
        var st2 = new StackPanel();

        var restoreBody = new StackPanel();
        restoreBody.Children.Add(DialogChrome.SectionLabel("Local Restore Map (.json):"));
        var mapRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var browseMap = new Button { Content = "Browse...", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        _mapPathBox = new TextBox();
        browseMap.Click += (_, _) =>
        {
            var d = new OpenFileDialog { Filter = "Restore Map (*.json)|*.json|All Files (*.*)|*.*" };
            if (d.ShowDialog(this) == true) _mapPathBox.Text = d.FileName;
        };
        DockPanel.SetDock(browseMap, Dock.Right);
        mapRow.Children.Add(browseMap);
        mapRow.Children.Add(_mapPathBox);
        restoreBody.Children.Add(mapRow);

        restoreBody.Children.Add(DialogChrome.SectionLabel("Scrubbed File or Archive (.docx, .xlsx, .txt, .zip):"));
        var fileRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var browseFile = new Button { Content = "Browse...", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        _scrubbedFileBox = new TextBox();
        browseFile.Click += (_, _) =>
        {
            var d = new OpenFileDialog { Filter = "Supported (*.docx;*.xlsx;*.txt;*.csv;*.zip)|*.docx;*.xlsx;*.txt;*.csv;*.zip|All Files (*.*)|*.*" };
            if (d.ShowDialog(this) == true) _scrubbedFileBox.Text = d.FileName;
        };
        DockPanel.SetDock(browseFile, Dock.Right);
        fileRow.Children.Add(browseFile);
        fileRow.Children.Add(_scrubbedFileBox);
        restoreBody.Children.Add(fileRow);

        var restoreBtn = new Button { Content = "Restore Original Values & Save As...", Padding = new Thickness(16, 7, 16, 7), FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
        DialogChrome.StylePrimaryButton(restoreBtn);
        restoreBtn.Click += (_, _) => RunRestore();
        restoreBody.Children.Add(restoreBtn);

        _restoreStatus = new TextBlock { Text = "", TextWrapping = TextWrapping.Wrap };
        _restoreStatus.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        restoreBody.Children.Add(_restoreStatus);

        st2.Children.Add(DialogChrome.SectionCard(
            "1-Click Placeholder Restore",
            "Reverse [PAN_1], [GSTIN_1], [KEYWORD_1] placeholders back to original client values in any scrubbed .docx, .xlsx, .txt, or .zip using your local _RestoreMap.json.",
            restoreBody));
        tab2.Content = st2;

        tabs.Items.Add(tab1);
        tabs.Items.Add(tab2);
        body.Children.Add(tabs);

        AllowDrop = true;
        Drop += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] dropped)
            {
                foreach (string p in dropped)
                    if (!_inputPaths.Contains(p, StringComparer.OrdinalIgnoreCase)) _inputPaths.Add(p);
                UpdateInputsSummary();
            }
        };

        if (initialPaths is { Count: > 0 })
        {
            foreach (string p in initialPaths)
                if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)) && !_inputPaths.Contains(p, StringComparer.OrdinalIgnoreCase))
                    _inputPaths.Add(p);
            UpdateInputsSummary();
        }
    }

    private void AddFilesOrZips()
    {
        var d = new OpenFileDialog
        {
            Title = "Select ZIP Archives, PDFs, Word, Excel or Image Files",
            Multiselect = true,
            Filter = "All Supported (*.zip;*.pdf;*.docx;*.xlsx;*.png;*.jpg;*.jpeg;*.txt;*.csv)|*.zip;*.pdf;*.docx;*.xlsx;*.png;*.jpg;*.jpeg;*.txt;*.csv|All Files (*.*)|*.*"
        };
        if (d.ShowDialog(this) == true)
        {
            foreach (string f in d.FileNames)
                if (!_inputPaths.Contains(f, StringComparer.OrdinalIgnoreCase)) _inputPaths.Add(f);
            UpdateInputsSummary();
        }
    }

    private void AddFolder()
    {
        var d = new OpenFolderDialog { Title = "Select Folder of Client Files to Redact" };
        if (d.ShowDialog(this) == true && !_inputPaths.Contains(d.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            _inputPaths.Add(d.FolderName);
            UpdateInputsSummary();
        }
    }

    private void UpdateInputsSummary()
    {
        _inputsSummary.Text = _inputPaths.Count == 0
            ? "Drop or add a .zip, folder, or mixed PDF / Word (.docx) / Excel (.xlsx) / Image files"
            : $"{_inputPaths.Count} source(s) queued: {string.Join(", ", _inputPaths.Select(Path.GetFileName))}";
    }

    private void ToggleAllMatches()
    {
        bool anyUnchecked = _matches.Any(m => !m.Selected);
        foreach (BulkRedactionMatch m in _matches) m.Selected = anyUnchecked;
        _matchesList.Items.Refresh();
    }

    private async Task RunScanAsync()
    {
        if (_isScanning) return;
        if (_inputPaths.Count == 0)
        {
            MessageBox.Show(this, "Add at least one ZIP, folder, or file first.", "Bulk Redactor", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        List<string> keywords = _keywordsBox.Text.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length >= 2).ToList();

        var opts = new PiiScanOptions(
            Pan: _chkPan.IsChecked == true,
            Aadhaar: _chkAadhaar.IsChecked == true,
            Gstin: _chkGstin.IsChecked == true,
            Mobile: _chkMobile.IsChecked == true,
            Email: _chkEmail.IsChecked == true,
            Ifsc: _chkIfsc.IsChecked == true,
            DinCin: _chkDin.IsChecked == true,
            CustomKeywords: keywords,
            Tan: _chkTan.IsChecked == true,
            BankPassport: _chkBank.IsChecked == true,
            AutoOcrScannedPages: _chkAutoOcr.IsChecked == true,
            ClientNamesAddresses: _chkNames.IsChecked == true,
            RedactQrCodes: _chkQr.IsChecked == true);

        string prevBulkLang = PdfOcrService.DefaultLanguageTag;
        if (opts.AutoOcrScannedPages)
        {
            if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(this, prevBulkLang, out string effBulkLang))
                return;
            PdfOcrService.DefaultLanguageTag = effBulkLang;
        }

        _isScanning = true;
        _matches.Clear();
        _reviewBtn.IsEnabled = false;
        _redactBtn.IsEnabled = false;
        _statusText.Text = "Scanning archive & files...";
        var prog = new Progress<string>(msg => { if (!_isClosed) _statusText.Text = msg; });

        try
        {
            _currentPlan = await MultiFormatRedactor.ScanInputsAsync(_inputPaths, opts, prog, _dlgCts.Token);
            if (_isClosed) return;
            foreach (BulkRedactionFileItem fi in _currentPlan.Files)
            {
                foreach (BulkRedactionMatch m in fi.Matches)
                    _matches.Add(m);
            }
            _reviewBtn.IsEnabled = _currentPlan.Files.Count > 0;
            _redactBtn.IsEnabled = _currentPlan.Files.Count > 0;
            int warnCnt = _currentPlan.Files.Count(f => f.Warning is not null);
            string warnSummary = warnCnt > 0 ? $" • {warnCnt} warning(s)" : "";
            _statusText.Text = $"Scanned {_currentPlan.Files.Count} file(s): {_matches.Count} match(es){warnSummary}. Click 'Review & Edit Full-Screen...' to verify.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                _statusText.Text = $"Scan failed: {ex.Message}";
                MessageBox.Show(this, $"Bulk scan failed: {ex.Message}", "Bulk Redactor", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            _isScanning = false;
            PdfOcrService.DefaultLanguageTag = prevBulkLang;
        }
    }

    private void OpenFullScreenReview()
    {
        if (_currentPlan is null || _currentPlan.Files.Count == 0) return;
        BulkRedactionMode mode = _rbPlaceholders.IsChecked == true
            ? BulkRedactionMode.ReversiblePlaceholders
            : BulkRedactionMode.Permanent;

        var reviewWin = new BulkRedactReviewWindow(_currentPlan, mode, _chkScrubNames.IsChecked == true) { Owner = this };
        reviewWin.ShowDialog();

        // Refresh checklist & status after full-screen review
        _matches.Clear();
        foreach (BulkRedactionFileItem fi in _currentPlan.Files)
            foreach (BulkRedactionMatch m in fi.Matches)
                _matches.Add(m);
        int revCount = _currentPlan.Files.Count(f => f.Reviewed);
        int totalBoxes = _currentPlan.Files.Sum(f => f.ActiveRedactionCount);
        _statusText.Text = $"Reviewed {revCount}/{_currentPlan.Files.Count} file(s) • {totalBoxes} active redaction(s) ready to export.";
    }

    private async Task RunExportAsync()
    {
        if (_currentPlan is null) return;
        var sfd = new SaveFileDialog
        {
            Title = "Save Redacted Archive",
            FileName = "ClientFiles_Redacted.zip",
            Filter = "ZIP Archive (*.zip)|*.zip"
        };
        if (sfd.ShowDialog(this) != true) return;

        BulkRedactionMode mode = _rbPlaceholders.IsChecked == true
            ? BulkRedactionMode.ReversiblePlaceholders
            : BulkRedactionMode.Permanent;

        _redactBtn.IsEnabled = false;
        var prog = new Progress<string>(msg => { if (!_isClosed) _statusText.Text = msg; });
        try
        {
            BulkRedactionResult res = await MultiFormatRedactor.ApplyRedactionsToZipAsync(_currentPlan, mode, sfd.FileName, restoreMapPath: null, prog, _dlgCts.Token, scrubFilenames: _chkScrubNames.IsChecked == true);
            if (_isClosed) return;
            int exclCount = res.ExcludedFiles?.Count ?? 0;
            string mapNote = res.RestoreMapPath is not null ? $"\n\nLocal Restore Map saved to:\n{res.RestoreMapPath}" : "";
            string warnNote = res.Warnings.Count > 0 ? $"\n\nExcluded / Warnings ({res.Warnings.Count}):\n• {string.Join("\n• ", res.Warnings.Take(15))}" : "";
            _statusText.Text = exclCount > 0
                ? $"Exported with {exclCount} excluded file(s)! Redacted {res.RedactedFiles}/{res.TotalFiles} ({res.TotalRedactions} items)."
                : $"Done! Redacted {res.RedactedFiles}/{res.TotalFiles} file(s) ({res.TotalRedactions} items).";
            MessageBox.Show(this,
                $"Saved archive to:\n{res.OutputZipPath}\n\nFiles redacted: {res.RedactedFiles} / {res.TotalFiles}\nFiles excluded (failed/unsupported/unverified): {exclCount}\nItems scrubbed: {res.TotalRedactions}{mapNote}{warnNote}",
                exclCount > 0 ? "Bulk Redaction Finished — Files Excluded" : "Bulk Redaction Complete",
                MessageBoxButton.OK,
                exclCount > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isClosed) MessageBox.Show(this, $"Export failed: {ex.Message}", "Bulk Redactor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (!_isClosed) _redactBtn.IsEnabled = true;
        }
    }

    private void RunRestore()
    {
        if (!File.Exists(_mapPathBox.Text) || !File.Exists(_scrubbedFileBox.Text))
        {
            MessageBox.Show(this, "Select both the local _RestoreMap.json and the scrubbed file/ZIP.", "Restore Placeholders", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string ext = Path.GetExtension(_scrubbedFileBox.Text);
        var sfd = new SaveFileDialog
        {
            Title = "Save Restored File",
            FileName = Path.GetFileNameWithoutExtension(_scrubbedFileBox.Text) + "_Restored" + ext,
            Filter = $"Same format (*{ext})|*{ext}|All Files (*.*)|*.*"
        };
        if (sfd.ShowDialog(this) != true) return;

        if (string.Equals(Path.GetFullPath(sfd.FileName), Path.GetFullPath(_mapPathBox.Text), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "Choose a different output file — cannot overwrite the _RestoreMap.json file itself.", "Restore Placeholders", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            int count = MultiFormatRedactor.RestorePlaceholders(_scrubbedFileBox.Text, _mapPathBox.Text, sfd.FileName);
            _restoreStatus.Text = $"Restored original client values in {count} file(s) -> {sfd.FileName}";
            MessageBox.Show(this, _restoreStatus.Text, "Restore Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Restore failed: {ex.Message}", "Restore Placeholders", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal static DataTemplate BuildBulkMatchCardTemplate(RoutedEventHandler? onCheckboxClick)
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetBinding(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding(nameof(BulkRedactionMatch.DisplayLine)));

        var c0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c0.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c2 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c2.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        grid.AppendChild(c0);
        grid.AppendChild(c1);
        grid.AppendChild(c2);

        var chk = new FrameworkElementFactory(typeof(CheckBox));
        chk.SetBinding(CheckBox.IsCheckedProperty, new System.Windows.Data.Binding(nameof(BulkRedactionMatch.Selected)) { Mode = System.Windows.Data.BindingMode.TwoWay });
        chk.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        chk.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 8, 0));
        chk.SetValue(Grid.ColumnProperty, 0);
        if (onCheckboxClick is not null)
            chk.AddHandler(CheckBox.ClickEvent, onCheckboxClick);
        grid.AppendChild(chk);

        var catPill = new FrameworkElementFactory(typeof(Border));
        catPill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        catPill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        catPill.SetValue(Border.PaddingProperty, new Thickness(6, 1.5, 6, 1.5));
        catPill.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        catPill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        catPill.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        catPill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        catPill.SetValue(Grid.ColumnProperty, 1);

        var catTxt = new FrameworkElementFactory(typeof(TextBlock));
        catTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BulkRedactionMatch.Category)));
        catTxt.SetValue(TextBlock.FontSizeProperty, 10.4);
        catTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        catTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazBetaFgBrush");
        catPill.AppendChild(catTxt);
        grid.AppendChild(catPill);

        var textStack = new FrameworkElementFactory(typeof(StackPanel));
        textStack.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        textStack.SetValue(Grid.ColumnProperty, 2);

        var valTxt = new FrameworkElementFactory(typeof(TextBlock));
        valTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BulkRedactionMatch.MatchedText)));
        valTxt.SetValue(TextBlock.FontSizeProperty, 12.0);
        valTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        textStack.AppendChild(valTxt);

        var locTxt = new FrameworkElementFactory(typeof(TextBlock));
        locTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BulkRedactionMatch.FileAndLoc)));
        locTxt.SetValue(TextBlock.FontSizeProperty, 10.6);
        locTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        locTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        textStack.AppendChild(locTxt);

        grid.AppendChild(textStack);
        return new DataTemplate { VisualTree = grid };
    }
}

// ===========================================================================
// Full-Screen Live Bulk Redaction Review & Edit Workspace
// (Dropdown Annexure Switcher + Embedded Native PdfViewControl + Image Box Editor + Live Office Preview)
// ===========================================================================
public sealed class BulkRedactReviewWindow : FluentWindow
{
    private readonly BulkRedactionPlan _plan;
    private readonly BulkRedactionMode _mode;
    private readonly bool _scrubFilenames;
    private int _currentIndex = -1;
    private bool _suppressDropdown;
    private readonly CancellationTokenSource _reviewCts = new();
    private bool _isClosed;

    private readonly ComboBox _fileDropdown;
    private readonly Button _prevBtn;
    private readonly Button _nextBtn;
    private readonly Button _saveNextBtn;
    private readonly Button _exportBtn;
    private readonly TextBlock _progressLabel;

    // PDF toolbar quick controls (shown only when viewing a PDF)
    private readonly StackPanel _pdfControlsPanel;
    private readonly PdfViewControl _pdfView;
    private PdfEngine? _activePdfEngine;

    // Image full-screen interactive redaction editor
    private readonly Grid _imageHost;
    private readonly Canvas _imageCanvas;
    private readonly Image _imageDisplay;
    private readonly TextBlock _imageHintText;
    private List<PdfRect> _activeImageRects = [];
    private int _selectedImageRectIndex = -1;
    private int _activeImgW, _activeImgH;
    private bool _imgDragging;
    private Point _imgDragStart;
    private Rectangle? _imgRubberBand;

    // Word / Excel / Text live redacted preview + side match editor
    private readonly Grid _officeHost;
    private readonly TextBox _officePreviewBox;
    private readonly ListBox _officeMatchList;
    private readonly TextBox _officeExtraTermBox;
    private readonly CheckBox _officeApplyAllChk;
    private readonly ObservableCollection<BulkRedactionMatch> _officeMatches = [];

    // Copy-through fallback
    private readonly Border _binaryHost;
    private readonly TextBlock _binaryInfoText;

    public BulkRedactReviewWindow(BulkRedactionPlan plan, BulkRedactionMode mode, bool scrubFilenames = true)
    {
        _plan = plan;
        _mode = mode;
        _scrubFilenames = scrubFilenames;

        Grid body = DialogChrome.CreateShell(this, "Full-Screen Redaction Review & Live Editor", 1360, 840, resizable: true);
        WindowState = WindowState.Maximized;

        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // --- TOP ANNEXURE SWITCHER & ACTION BAR ---
        var topBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 10)
        };
        topBorder.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        topBorder.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

        var topDock = new DockPanel { LastChildFill = true };

        // Right-side primary actions
        var rightActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _progressLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Opacity = 0.80, Margin = new Thickness(8, 0, 10, 0) };
        _saveNextBtn = new Button { Content = "Save & Next ▶", Padding = new Thickness(12, 5, 12, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) };
        _exportBtn = new Button { Content = "Export Clean ZIP...", Padding = new Thickness(14, 5, 14, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) };
        var doneBtn = new Button { Content = "Done", Padding = new Thickness(10, 5, 10, 5) };

        _saveNextBtn.Click += (_, _) => SaveAndAdvance();
        _exportBtn.Click += async (_, _) => await ExportFinalZipAsync();
        doneBtn.Click += (_, _) => { SaveCurrentFileEdits(); DialogResult = true; };

        rightActions.Children.Add(_progressLabel);
        rightActions.Children.Add(_saveNextBtn);
        rightActions.Children.Add(_exportBtn);
        rightActions.Children.Add(doneBtn);
        DockPanel.SetDock(rightActions, Dock.Right);

        // PDF zoom / box quick controls
        _pdfControlsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 6, 0) };
        var zoomOutBtn = new Button { Content = "−", Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 3, 0), ToolTip = "Zoom Out" };
        var fitWBtn = new Button { Content = "Fit Width", Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 3, 0) };
        var zoomInBtn = new Button { Content = "+", Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 6, 0), ToolTip = "Zoom In" };
        var drawBoxBtn = new Button { Content = "+ Draw Box", Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 6, 0), ToolTip = "Drag anywhere on the PDF to add a manual redaction box" };
        var pdfTermBox = new TextBox { Width = 140, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0), ToolTip = "Type any missed word/name and click 'Box Text' to redact all occurrences on this PDF" };
        var boxTermBtn = new Button { Content = "Box Text", Padding = new Thickness(8, 4, 8, 4) };
        boxTermBtn.Click += async (_, _) => await BoxTermOnActivePdfAsync(pdfTermBox);
        pdfTermBox.KeyDown += async (_, ke) => { if (ke.Key == Key.Enter) { ke.Handled = true; await BoxTermOnActivePdfAsync(pdfTermBox); } };
        _pdfControlsPanel.Children.Add(zoomOutBtn);
        _pdfControlsPanel.Children.Add(fitWBtn);
        _pdfControlsPanel.Children.Add(zoomInBtn);
        _pdfControlsPanel.Children.Add(drawBoxBtn);
        _pdfControlsPanel.Children.Add(pdfTermBox);
        _pdfControlsPanel.Children.Add(boxTermBtn);
        DockPanel.SetDock(_pdfControlsPanel, Dock.Right);

        // Left-side Prev / Annexure Dropdown / Next
        var navLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _prevBtn = new Button { Content = "◀ Prev", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0) };
        _nextBtn = new Button { Content = "Next ▶", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(6, 0, 0, 0) };
        _prevBtn.Click += (_, _) => SelectFile(_currentIndex - 1);
        _nextBtn.Click += (_, _) => SelectFile(_currentIndex + 1);
        DockPanel.SetDock(_prevBtn, Dock.Left);
        DockPanel.SetDock(_nextBtn, Dock.Right);

        var switcherDock = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        _fileDropdown = new ComboBox { MinWidth = 340, VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
        _fileDropdown.SelectionChanged += (_, _) =>
        {
            if (!_suppressDropdown && _fileDropdown.SelectedIndex >= 0 && _fileDropdown.SelectedIndex != _currentIndex)
                SelectFile(_fileDropdown.SelectedIndex);
        };
        switcherDock.Children.Add(_prevBtn);
        switcherDock.Children.Add(_nextBtn);
        switcherDock.Children.Add(_fileDropdown);

        topDock.Children.Add(rightActions);
        topDock.Children.Add(_pdfControlsPanel);
        topDock.Children.Add(switcherDock);
        topBorder.Child = topDock;
        Grid.SetRow(topBorder, 0);
        body.Children.Add(topBorder);

        // --- MAIN FULL-SCREEN VIEWPORT STACK ---
        var stageHost = new Grid();

        // 1. Embedded Native PdfViewControl (exact same full-screen viewer & interactive redaction boxes!)
        _pdfView = new PdfViewControl { Visibility = Visibility.Collapsed };
        zoomOutBtn.Click += (_, _) => _pdfView.SetZoom(_pdfView.Zoom / 1.15);
        fitWBtn.Click += (_, _) => _pdfView.FitWidth();
        zoomInBtn.Click += (_, _) => _pdfView.SetZoom(_pdfView.Zoom * 1.15);
        drawBoxBtn.Click += (_, _) => _pdfView.SetToolMode(PdfToolMode.Redact);
        _pdfView.ReviewRedactionsCommitted += regions =>
        {
            if (_currentIndex >= 0 && _currentIndex < _plan.Files.Count)
            {
                BulkRedactionFileItem cur = _plan.Files[_currentIndex];
                cur.EditedPdfRegions = [.. regions];
                cur.Reviewed = true;
                RefreshDropdownLabels();
            }
        };
        stageHost.Children.Add(_pdfView);

        // 2. Interactive Full-Screen Image Redaction Editor
        _imageHost = new Grid { Visibility = Visibility.Collapsed };
        _imageHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _imageHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var imgBar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var imgUndoBtn = new Button { Content = "Undo Last Box", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
        var imgClearBtn = new Button { Content = "Clear All Boxes", Padding = new Thickness(10, 4, 10, 4) };
        imgUndoBtn.Click += (_, _) => { if (_activeImageRects.Count > 0) { _activeImageRects.RemoveAt(_activeImageRects.Count - 1); RedrawImageBoxes(); } };
        imgClearBtn.Click += (_, _) => { _activeImageRects.Clear(); RedrawImageBoxes(); };
        DockPanel.SetDock(imgClearBtn, Dock.Right);
        DockPanel.SetDock(imgUndoBtn, Dock.Right);
        _imageHintText = new TextBlock { Text = "Drag anywhere on the image to draw a redaction box • Right-click any box to remove it", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.82 };
        imgBar.Children.Add(imgClearBtn);
        imgBar.Children.Add(imgUndoBtn);
        imgBar.Children.Add(_imageHintText);
        Grid.SetRow(imgBar, 0);
        _imageHost.Children.Add(imgBar);

        var imgScroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _imageCanvas = new Canvas { Cursor = Cursors.Cross, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _imageDisplay = new Image { Stretch = Stretch.None };
        _imageCanvas.Children.Add(_imageDisplay);
        _imageCanvas.MouseLeftButtonDown += ImageCanvas_MouseDown;
        _imageCanvas.MouseMove += ImageCanvas_MouseMove;
        _imageCanvas.MouseLeftButtonUp += ImageCanvas_MouseUp;
        PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Escape)
            {
                if (_pdfView.Visibility == Visibility.Visible && _pdfView.HandleEscape())
                {
                    ke.Handled = true;
                    return;
                }
                if (_imageHost.Visibility == Visibility.Visible && _selectedImageRectIndex >= 0)
                {
                    _selectedImageRectIndex = -1;
                    RedrawImageBoxes();
                    ke.Handled = true;
                    return;
                }
                return;
            }
            if (_imageHost.Visibility == Visibility.Visible && ke.Key is Key.Delete or Key.Back
                && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase
                && _selectedImageRectIndex >= 0 && _selectedImageRectIndex < _activeImageRects.Count)
            {
                ke.Handled = true;
                _activeImageRects.RemoveAt(_selectedImageRectIndex);
                _selectedImageRectIndex = -1;
                RedrawImageBoxes();
            }
        };
        imgScroll.Content = _imageCanvas;
        Grid.SetRow(imgScroll, 1);
        _imageHost.Children.Add(imgScroll);
        stageHost.Children.Add(_imageHost);

        // 3. Word / Excel / Text Live Redacted Preview + Side Match Editor
        _officeHost = new Grid { Visibility = Visibility.Collapsed };
        _officeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.2, GridUnitType.Star) });
        _officeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        _officeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        var leftOffice = new DockPanel();
        var prevTitle = new TextBlock { Text = "Live Redacted Document Preview (updates immediately as you toggle or add terms):", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(prevTitle, Dock.Top);
        _officePreviewBox = new TextBox
        {
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(12, 10, 12, 10)
        };
        leftOffice.Children.Add(prevTitle);
        leftOffice.Children.Add(_officePreviewBox);
        Grid.SetColumn(leftOffice, 0);
        _officeHost.Children.Add(leftOffice);

        var rightOffice = new Grid();
        rightOffice.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightOffice.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightOffice.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var rTitle = new TextBlock { Text = "Detected Matches in This File (uncheck false positives):", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        Grid.SetRow(rTitle, 0);
        rightOffice.Children.Add(rTitle);

        _officeMatchList = new ListBox
        {
            ItemsSource = _officeMatches,
            Margin = new Thickness(0, 0, 0, 10),
            Tag = "No PII matches detected in this file"
        };
        _officeMatchList.ItemTemplate = MultiFormatRedactDialog.BuildBulkMatchCardTemplate((_, _) => RefreshCurrentOfficePreview());
        Grid.SetRow(_officeMatchList, 1);
        rightOffice.Children.Add(_officeMatchList);

        var addBoxPanel = new StackPanel();
        addBoxPanel.Children.Add(new TextBlock { Text = "Spot a missed name / ID? Add term to redact:", FontWeight = FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        var addRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var addTermBtn = new Button { Content = "+ Redact", Padding = new Thickness(10, 5, 10, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(6, 0, 0, 0) };
        _officeExtraTermBox = new TextBox { VerticalContentAlignment = VerticalAlignment.Center };
        addTermBtn.Click += (_, _) => AddCustomTermFromOfficePanel();
        _officeExtraTermBox.KeyDown += (_, ke) => { if (ke.Key == Key.Enter) { ke.Handled = true; AddCustomTermFromOfficePanel(); } };
        DockPanel.SetDock(addTermBtn, Dock.Right);
        addRow.Children.Add(addTermBtn);
        addRow.Children.Add(_officeExtraTermBox);
        addBoxPanel.Children.Add(addRow);
        _officeApplyAllChk = new CheckBox { Content = "Also redact this term across all Word/Excel/Text files in ZIP", IsChecked = true, FontSize = 11.5 };
        addBoxPanel.Children.Add(_officeApplyAllChk);
        Grid.SetRow(addBoxPanel, 2);
        rightOffice.Children.Add(addBoxPanel);

        Grid.SetColumn(rightOffice, 2);
        _officeHost.Children.Add(rightOffice);
        stageHost.Children.Add(_officeHost);

        // 4. Copy-through binary info card
        _binaryHost = new Border { Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(10), Padding = new Thickness(28), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _binaryHost.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        _binaryInfoText = new TextBlock { FontSize = 14, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 480 };
        _binaryHost.Child = _binaryInfoText;
        stageHost.Children.Add(_binaryHost);

        Grid.SetRow(stageHost, 1);
        body.Children.Add(stageHost);

        Closed += (_, _) =>
        {
            _isClosed = true;
            _reviewCts.Cancel();
            _reviewCts.Dispose();
            SaveCurrentFileEdits();
            _pdfView.LoadDocument(null);
            _activePdfEngine?.Dispose();
            _activePdfEngine = null;
        };

        Loaded += (_, _) =>
        {
            RefreshDropdownLabels();
            if (_plan.Files.Count > 0) SelectFile(0);
        };
    }

    private void RefreshDropdownLabels()
    {
        _suppressDropdown = true;
        int keep = _currentIndex;
        _fileDropdown.Items.Clear();
        for (int i = 0; i < _plan.Files.Count; i++)
        {
            BulkRedactionFileItem f = _plan.Files[i];
            string mark = f.Reviewed ? "✓ " : "○ ";
            _fileDropdown.Items.Add($"{mark}[{i + 1}/{_plan.Files.Count}]  {f.RelativePath}   ({f.FileKind} • {f.ActiveRedactionCount} redaction{(f.ActiveRedactionCount == 1 ? "" : "s")})");
        }
        if (keep >= 0 && keep < _fileDropdown.Items.Count)
            _fileDropdown.SelectedIndex = keep;
        _suppressDropdown = false;

        int rev = _plan.Files.Count(f => f.Reviewed);
        _progressLabel.Text = $"Reviewed: {rev}/{_plan.Files.Count}";
        _prevBtn.IsEnabled = _currentIndex > 0;
        _nextBtn.IsEnabled = _currentIndex >= 0 && _currentIndex < _plan.Files.Count - 1;
        _saveNextBtn.Content = (_currentIndex >= _plan.Files.Count - 1) ? "Save & Mark Done ✓" : "Save & Next ▶";
    }

    private void SaveCurrentFileEdits()
    {
        if (_currentIndex < 0 || _currentIndex >= _plan.Files.Count) return;
        BulkRedactionFileItem item = _plan.Files[_currentIndex];
        if (item.FileKind == "PDF" && _activePdfEngine is not null)
        {
            item.EditedPdfRegions = _pdfView.GetPendingRedactionsSnapshot();
            item.Reviewed = true;
        }
        else if (item.FileKind == "Image")
        {
            item.EditedImageRegions = [.. _activeImageRects];
            item.Reviewed = true;
        }
        else
        {
            item.Reviewed = true;
        }
    }

    private void SaveAndAdvance()
    {
        SaveCurrentFileEdits();
        RefreshDropdownLabels();
        if (_currentIndex < _plan.Files.Count - 1)
            SelectFile(_currentIndex + 1);
    }

    private void SelectFile(int index)
    {
        if (index < 0 || index >= _plan.Files.Count) return;
        if (_currentIndex >= 0 && _currentIndex != index)
            SaveCurrentFileEdits();

        _currentIndex = index;
        BulkRedactionFileItem item = _plan.Files[index];
        Title = $"Review [{index + 1}/{_plan.Files.Count}] {item.RelativePath} — KoraKagaz";

        _pdfView.Visibility = Visibility.Collapsed;
        _pdfControlsPanel.Visibility = Visibility.Collapsed;
        _imageHost.Visibility = Visibility.Collapsed;
        _officeHost.Visibility = Visibility.Collapsed;
        _binaryHost.Visibility = Visibility.Collapsed;

        _pdfView.LoadDocument(null);
        _activePdfEngine?.Dispose();
        _activePdfEngine = null;

        try
        {
            if (item.FileKind == "PDF")
            {
                _activePdfEngine = PdfEngine.OpenBytes(item.SourceBytes, item.RelativePath, Path.GetFileName(item.RelativePath));
                _pdfView.Visibility = Visibility.Visible;
                _pdfControlsPanel.Visibility = Visibility.Visible;
                _pdfView.LoadDocument(_activePdfEngine);
                List<RedactionRegion> regions = item.GetEffectivePdfRegions();
                if (regions.Count > 0)
                    _pdfView.StagePendingRedactions(regions);
                else
                    _pdfView.SetToolMode(PdfToolMode.Redact);
            }
            else if (item.FileKind == "Image")
            {
                List<BitmapSource> frames = MultiFormatRedactor.LoadOrientedFramesFromBytes(item.SourceBytes);
                BitmapSource bmp = frames.Count > 0 ? frames[0] : MultiFormatRedactor.LoadBitmapFromBytes(item.SourceBytes);
                _activeImgW = bmp.PixelWidth;
                _activeImgH = bmp.PixelHeight;
                _imageDisplay.Source = bmp;
                _imageCanvas.Width = _activeImgW;
                _imageCanvas.Height = _activeImgH;
                _activeImageRects = item.GetEffectiveImageRegions();
            _selectedImageRectIndex = -1;
                RedrawImageBoxes();
                _imageHost.Visibility = Visibility.Visible;
            }
            else if (item.FileKind is "Word" or "Excel" or "Text")
            {
                _officeMatches.Clear();
                foreach (BulkRedactionMatch m in item.Matches)
                    _officeMatches.Add(m);
                _officeHost.Visibility = Visibility.Visible;
                RefreshCurrentOfficePreview();
            }
            else
            {
                _binaryInfoText.Text = $"{item.RelativePath}\n\nNon-document file ({item.SourceBytes.Length / 1024.0:0.0} KB) — copied unchanged into the redacted archive.";
                _binaryHost.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            _binaryInfoText.Text = $"Could not preview '{item.RelativePath}':\n{ex.Message}";
            _binaryHost.Visibility = Visibility.Visible;
        }

        RefreshDropdownLabels();
    }

    private void RefreshCurrentOfficePreview()
    {
        if (_currentIndex < 0 || _currentIndex >= _plan.Files.Count) return;
        BulkRedactionFileItem item = _plan.Files[_currentIndex];
        _officePreviewBox.Text = MultiFormatRedactor.BuildOfficeLivePreviewText(item, _mode);
        RefreshDropdownLabels();
    }

    private void AddCustomTermFromOfficePanel()
    {
        string term = _officeExtraTermBox.Text.Trim();
        if (term.Length < 2 || _currentIndex < 0 || _currentIndex >= _plan.Files.Count) return;

        bool applyAll = _officeApplyAllChk.IsChecked == true;
        IEnumerable<BulkRedactionFileItem> targets = applyAll
            ? _plan.Files.Where(f => f.FileKind is "Word" or "Excel" or "Text")
            : [_plan.Files[_currentIndex]];

        foreach (BulkRedactionFileItem f in targets)
        {
            if (!f.CustomExtraTerms.Contains(term, StringComparer.OrdinalIgnoreCase))
                f.CustomExtraTerms.Add(term);
        }

        BulkRedactionFileItem cur = _plan.Files[_currentIndex];
        if (!cur.Matches.Any(m => m.MatchedText.Equals(term, StringComparison.OrdinalIgnoreCase)))
        {
            var added = new BulkRedactionMatch { RelativePath = cur.RelativePath, FileKind = cur.FileKind, LocationLabel = "Manual", Category = "Custom", MatchedText = term };
            cur.Matches.Add(added);
            _officeMatches.Add(added);
        }
        _officeExtraTermBox.Text = string.Empty;
        RefreshCurrentOfficePreview();
    }

    // --- Interactive Image Redaction Canvas ---
    private void RedrawImageBoxes()
    {
        for (int i = _imageCanvas.Children.Count - 1; i >= 1; i--)
            _imageCanvas.Children.RemoveAt(i);

        for (int i = 0; i < _activeImageRects.Count; i++)
        {
            PdfRect r = _activeImageRects[i];
            double x = Math.Clamp(r.Left, 0, _activeImgW);
            double y = Math.Clamp(_activeImgH - r.Top, 0, _activeImgH);
            double w = Math.Max(4, Math.Min(_activeImgW - x, r.Right - r.Left));
            double h = Math.Max(4, Math.Min(_activeImgH - y, r.Top - r.Bottom));

            int idx = i;
            bool isSel = idx == _selectedImageRectIndex;
            var box = new Border
            {
                Width = w,
                Height = h,
                Background = new SolidColorBrush(Color.FromArgb(195, 15, 15, 15)),
                BorderBrush = new SolidColorBrush(isSel ? Color.FromRgb(250, 204, 21) : Color.FromRgb(239, 68, 68)),
                BorderThickness = new Thickness(isSel ? 2.4 : 1.6),
                Cursor = Cursors.Hand,
                ToolTip = "Click to select (press Del to remove) or right-click to delete"
            };
            box.MouseLeftButtonDown += (_, le) =>
            {
                le.Handled = true;
                _selectedImageRectIndex = idx;
                RedrawImageBoxes();
            };
            box.MouseRightButtonUp += (_, re) =>
            {
                re.Handled = true;
                if (idx >= 0 && idx < _activeImageRects.Count)
                {
                    _activeImageRects.RemoveAt(idx);
                    _selectedImageRectIndex = -1;
                    RedrawImageBoxes();
                }
            };
            Canvas.SetLeft(box, x);
            Canvas.SetTop(box, y);
            _imageCanvas.Children.Add(box);
        }
        _imageHintText.Text = $"{_activeImageRects.Count} redaction box(es) • Drag to draw new box • Click + Del or right-click any box to remove";
    }

    private void ImageCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _imgDragging = true;
        _imgDragStart = e.GetPosition(_imageCanvas);
        _imgRubberBand = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(239, 68, 68)),
            StrokeThickness = 1.6,
            Fill = new SolidColorBrush(Color.FromArgb(90, 239, 68, 68)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(_imgRubberBand, _imgDragStart.X);
        Canvas.SetTop(_imgRubberBand, _imgDragStart.Y);
        _imageCanvas.Children.Add(_imgRubberBand);
        _imageCanvas.CaptureMouse();
    }

    private void ImageCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_imgDragging || _imgRubberBand is null) return;
        Point cur = e.GetPosition(_imageCanvas);
        double x = Math.Max(0, Math.Min(_imgDragStart.X, cur.X));
        double y = Math.Max(0, Math.Min(_imgDragStart.Y, cur.Y));
        double w = Math.Min(_activeImgW - x, Math.Abs(cur.X - _imgDragStart.X));
        double h = Math.Min(_activeImgH - y, Math.Abs(cur.Y - _imgDragStart.Y));
        Canvas.SetLeft(_imgRubberBand, x);
        Canvas.SetTop(_imgRubberBand, y);
        _imgRubberBand.Width = Math.Max(1, w);
        _imgRubberBand.Height = Math.Max(1, h);
    }

    private void ImageCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_imgDragging) return;
        _imgDragging = false;
        if (_imageCanvas.IsMouseCaptured) _imageCanvas.ReleaseMouseCapture();
        if (_imgRubberBand is not null)
        {
            double x = Canvas.GetLeft(_imgRubberBand);
            double y = Canvas.GetTop(_imgRubberBand);
            double w = _imgRubberBand.Width;
            double h = _imgRubberBand.Height;
            _imageCanvas.Children.Remove(_imgRubberBand);
            _imgRubberBand = null;
            if (w >= 6 && h >= 6)
            {
                _activeImageRects.Add(new PdfRect(x, _activeImgH - y, x + w, _activeImgH - (y + h)));
                RedrawImageBoxes();
            }
        }
    }

    private async Task BoxTermOnActivePdfAsync(TextBox termBox)
    {
        string term = termBox.Text.Trim();
        if (term.Length < 2 || _activePdfEngine is null || _currentIndex < 0 || _currentIndex >= _plan.Files.Count) return;
        try
        {
            List<PiiCandidate> hits = await PdfRedaction.FindTermsInPdfAsync(_activePdfEngine, [("Custom", term)], autoOcrScannedPages: false, ct: _reviewCts.Token);
            if (_isClosed) return;
            var regs = hits.SelectMany(h => h.Rects.Select(r => new RedactionRegion(h.PageIndex, r, "Custom"))).ToList();
            if (regs.Count == 0)
            {
                MessageBox.Show(this, $"No text occurrences of \"{term}\" found on this PDF. Use '+ Draw Box' for scanned/handwritten areas.", "Box Text", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _pdfView.StagePendingRedactions(regs);
            _plan.Files[_currentIndex].EditedPdfRegions = _pdfView.GetPendingRedactionsSnapshot();
            termBox.Text = string.Empty;
            RefreshDropdownLabels();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isClosed) MessageBox.Show(this, $"Could not search PDF: {ex.Message}", "Box Text", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ExportFinalZipAsync()
    {
        SaveCurrentFileEdits();
        RefreshDropdownLabels();

        var sfd = new SaveFileDialog
        {
            Title = "Save Final Redacted Archive",
            FileName = "ClientFiles_Redacted.zip",
            Filter = "ZIP Archive (*.zip)|*.zip"
        };
        if (sfd.ShowDialog(this) != true) return;

        _exportBtn.IsEnabled = false;
        try
        {
            var prog = new Progress<string>(msg => { if (!_isClosed) _progressLabel.Text = msg; });
            BulkRedactionResult res = await MultiFormatRedactor.ApplyRedactionsToZipAsync(_plan, _mode, sfd.FileName, restoreMapPath: null, prog, ct: _reviewCts.Token, scrubFilenames: _scrubFilenames);
            if (_isClosed) return;
            int exclCount = res.ExcludedFiles?.Count ?? 0;
            string mapNote = res.RestoreMapPath is not null ? $"\n\nLocal Restore Map saved to:\n{res.RestoreMapPath}" : "";
            string warnNote = res.Warnings.Count > 0 ? $"\n\nExcluded / Warnings ({res.Warnings.Count}):\n• {string.Join("\n• ", res.Warnings.Take(15))}" : "";
            MessageBox.Show(this,
                $"Exported archive to:\n{res.OutputZipPath}\n\nFiles redacted: {res.RedactedFiles} / {res.TotalFiles}\nFiles excluded: {exclCount}\nTotal redactions applied: {res.TotalRedactions}{mapNote}{warnNote}",
                exclCount > 0 ? "Redacted ZIP Exported — Files Excluded" : "Redacted ZIP Exported",
                MessageBoxButton.OK,
                exclCount > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            DialogResult = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_isClosed) MessageBox.Show(this, $"Export failed: {ex.Message}", "Export Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (!_isClosed) _exportBtn.IsEnabled = true;
        }
    }
}
