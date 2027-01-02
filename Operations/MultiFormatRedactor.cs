using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DocumentFormat.OpenXml.Packaging;
using Path = System.IO.Path;
using S = DocumentFormat.OpenXml.Spreadsheet;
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
    public List<BulkRedactionMatch> Matches { get; } = [];
    public List<RedactionRegion>? EditedPdfRegions { get; set; }
    /// <summary>The boxes of each page of a picture file (a scan as TIFF has several) that somebody looked at, as they left them.</summary>
    public Dictionary<int, List<PdfRect>> EditedImageRegions { get; } = [];
    public List<string> CustomExtraTerms { get; } = [];
    public bool Reviewed { get; set; }
    public string? Warning { get; set; }
    public List<int> FailedOcrPages { get; } = [];
    /// <summary>Pictures and files laid into this document, by their place in it. Their finds stand in <see cref="Matches"/> too.</summary>
    internal List<(string Entry, BulkRedactionFileItem Item)> Inside { get; } = [];
    /// <summary>A PDF with digital signatures. Its clean copy has none.</summary>
    internal bool Signed { get; set; }
    /// <summary>What was read in a picture, so that a name found in another file can be looked for in it.</summary>
    internal List<(PdfPageSize Size, OcrPageResult Read)> Pages { get; } = [];

    public int ActiveRedactionCount => FileKind switch
    {
        "PDF" when EditedPdfRegions is not null => EditedPdfRegions.Count,
        "Image" => EditedImageRegions.Values.Sum(r => r.Count) + Matches.Count(m => m.Selected && !EditedImageRegions.ContainsKey(m.PageIndex)),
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

    public List<PdfRect> GetEffectiveImageRegions(int page) => EditedImageRegions.TryGetValue(page, out List<PdfRect>? edited) ? [.. edited]
        : [.. Matches.Where(m => m.Selected && m.PageIndex == page).SelectMany(m => m.PdfRects)];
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
    List<string>? ExcludedFiles = null)
{
    /// <summary>What was left out or changed beyond the redaction, for the window that says it is done. Empty when there is nothing to say.</summary>
    internal string Remarks => Warnings.Count == 0 ? "" : $"\n\nPlease note:\n• {string.Join("\n• ", Warnings.Take(15))}{(Warnings.Count > 15 ? $"\n• and {Warnings.Count - 15} more" : "")}";
    internal string Headline => ExcludedFiles is { Count: > 0 } ? "Bulk Redaction Finished — Files Excluded" : "Bulk Redaction Complete";
    internal System.Windows.MessageBoxImage Icon => ExcludedFiles is { Count: > 0 } ? System.Windows.MessageBoxImage.Warning : System.Windows.MessageBoxImage.Information;
}

public static partial class MultiFormatRedactor
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".webp", ".gif" };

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
                await ScanItemAsync(item, options, depth: 0, ct).ConfigureAwait(false);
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

    private static async Task ScanItemAsync(BulkRedactionFileItem item, PiiScanOptions options, int depth, CancellationToken ct)
    {
        switch (item.FileKind)
        {
            case "PDF":
                await ScanPdfItemAsync(item, options, ct).ConfigureAwait(false);
                break;
            case "Word":
                ScanDocxItem(item, options);
                await ScanInsideAsync(item, options, depth, ct).ConfigureAwait(false);
                break;
            case "Excel":
                ScanXlsxItem(item, options);
                await ScanInsideAsync(item, options, depth, ct).ConfigureAwait(false);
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

    private static async Task ScanPdfItemAsync(BulkRedactionFileItem item, PiiScanOptions options, CancellationToken ct)
    {
        using var eng = PdfEngine.OpenBytes(item.SourceBytes, item.RelativePath, Path.GetFileName(item.RelativePath));
        item.Signed = eng.SignatureCount > 0;
        (List<PiiCandidate> hits, _) = await PdfRedaction.ScanForPiiAsync(eng, options, progress: null, ct, failedOcrPages: item.FailedOcrPages).ConfigureAwait(false);
        if (item.FailedOcrPages.Count > 0)
            item.Warning = $"OCR failed on page {string.Join(", ", item.FailedOcrPages)} — unverified scan";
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
                string deleted = string.Concat(p.Descendants<W.DeletedText>().Select(t => t.Text)), codes = string.Concat(p.Descendants<W.FieldCode>().Select(t => t.Text));
                string txt = $"{string.Concat(p.Descendants<W.Text>().Select(t => t.Text))}\n{deleted}\n{codes}";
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
                    {
                        rawVal = c.InlineString.InnerText;
                        Collect(rawVal, cellRef);
                    }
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
                Collect(WithoutLayoutSigns(hf.OddHeader?.Text ?? ""), "Header");
                Collect(WithoutLayoutSigns(hf.OddFooter?.Text ?? ""), "Footer");
                Collect(WithoutLayoutSigns(hf.EvenHeader?.Text ?? ""), "Header");
                Collect(WithoutLayoutSigns(hf.EvenFooter?.Text ?? ""), "Footer");
                Collect(WithoutLayoutSigns(hf.FirstHeader?.Text ?? ""), "Header");
                Collect(WithoutLayoutSigns(hf.FirstFooter?.Text ?? ""), "Footer");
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
            BitmapSource cur = ImagePdfService.Upright(frame);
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
                    item.Pages.Add((sz, ocr));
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
        var unsigned = new List<string>();
        var flat = new List<string>();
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

                    // Looking at it helps with a page or a picture. What lies inside a Word or Excel file no preview shows
                    bool lookedAt = item.Reviewed && item.FileKind is ("PDF" or "Image");
                    if (!string.IsNullOrEmpty(item.Warning) && !lookedAt)
                    {
                        excludedFiles.Add(item.RelativePath);
                        warnings.Add($"EXCLUDED ({item.Warning}): {item.RelativePath}");
                        continue;
                    }

                    int effectiveCount = item.ActiveRedactionCount;
                    byte[] outBytes = item.SourceBytes;
                    string effectiveRelPath = item.RelativePath;
                    bool fileFailed = false;

                    {
                        try
                        {
                            List<RedactionRegion>? pdfRegs = item.FileKind == "PDF" && effectiveCount > 0 ? item.GetEffectivePdfRegions() : null;
                            // Found in one file, looked for in all; except what the user ticked off here
                            HashSet<string> left = item.Matches.Where(m => !m.Selected).Select(m => m.MatchedText).ToHashSet(StringComparer.OrdinalIgnoreCase);
                            List<string> known = item.FileKind != "PDF" ? [] : [.. selected.Concat(plan.Files.SelectMany(f => f.Matches.Where(m => m.Selected))).Where(m => m.Category != "QR Code").Select(m => m.MatchedText)
                                .Concat(plan.Files.SelectMany(f => f.CustomExtraTerms)).Select(t => t.Trim()).Where(t => t.Length >= 4 && !left.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase)];
                            (outBytes, effectiveRelPath) = await Task.Run(() => (RedactItem(item, selected, known, ResolveReplacement, ct, out string name), name), ct).ConfigureAwait(false);

                            if (item.FileKind == "PDF" && (pdfRegs is { Count: > 0 } || known.Count > 0))
                            {
                                List<string> burnedTerms = [.. selected.Where(m => m.Category != "QR Code").Select(m => m.MatchedText), .. known];
                                try
                                {
                                    using var srcEng = PdfEngine.OpenBytes(item.SourceBytes, "bulk_src.pdf", "bulk_src.pdf");
                                    if (pdfRegs is not null) burnedTerms.AddRange(PdfRedaction.ExtractTextUnderRegions(srcEng, pdfRegs));
                                }
                                catch (Exception ex) { AppLogger.Warn("BulkRedact", "Manual region leak term extraction skipped", ex.Message); LeftOut.Say("The text under the redaction boxes could not be read. It was removed there, but not looked for in the rest of the PDF."); }
                                List<string> pdfLeaks = await Task.Run(() => PdfRedaction.VerifyRedactedPdfLeaks(outBytes, null, burnedTerms), ct).ConfigureAwait(false);
                                if (pdfLeaks.Count > 0)
                                    throw new InvalidOperationException($"Post-redaction PDF leak verification failed ({Words.N(pdfLeaks.Count, "term")} still extractable)");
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
                    if (item.Signed) unsigned.Add(item.RelativePath);
                    if (item.FileKind == "Excel" && HasPivots(item.SourceBytes)) flat.Add(item.RelativePath);
                    if (!string.IsNullOrEmpty(item.Warning)) warnings.Add($"In the archive because you looked at it ({item.Warning}): {item.RelativePath}");
                }
            }
            if (flat.Count > 0)
                warnings.Add($"Pivot tables became plain tables, because they keep a hidden copy of their data: {string.Join(", ", flat.Take(5))}{(flat.Count > 5 ? $" and {flat.Count - 5} more" : "")}");
            if (unsigned.Count > 0)
                warnings.Add($"Clean copies are changed files, so digital signatures were taken out of {Words.N(unsigned.Count, "file")}: {string.Join(", ", unsigned.Take(5))}{(unsigned.Count > 5 ? $" and {unsigned.Count - 5} more" : "")}");

            SafeFile.CommitTempFile(tmpZip, outputZipPath);
        }
        finally
        {
            SafeFile.TryDelete(tmpZip, "Redact");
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

    /// <summary>The clean copy of one file. What the file says about itself (who made it, where a photo was taken) goes too, also when nothing was found in it.</summary>
    /// <param name="known">For a PDF: what is blacked out in any file of the plan. It may stand in a comment here.</param>
    private static byte[] RedactItem(BulkRedactionFileItem item, List<BulkRedactionMatch> selected, List<string> known, Func<string, string, string> resolver, CancellationToken ct, out string name)
    {
        name = item.RelativePath;
        switch (item.FileKind)
        {
            case "PDF":
                List<RedactionRegion> regions = item.GetEffectivePdfRegions();
                return regions.Count > 0 || known.Count > 0 ? RedactPdfRegions(item.SourceBytes, regions, known, ct) : PdfOperations.SanitizeDocument(item.SourceBytes, null);
            case "Word" or "Excel":
                Dictionary<string, byte[]> parts = CleanInside(item, selected, resolver, ct);
                byte[] clean = item.FileKind == "Word" ? RedactDocxBytes(item.SourceBytes, selected, resolver) : RedactXlsxBytes(item.SourceBytes, selected, resolver);
                var pairs = BuildReplacementPairs(selected, resolver);
                clean = ReplaceInside(clean, pairs, parts, restoring: false, out _);
                VerifyOpenXmlPackageNoLeaks(clean, pairs, item.FileKind == "Word" ? "Word (.docx)" : "Excel (.xlsx)");
                return clean;
            case "Image" when item.ActiveRedactionCount > 0 || Path.GetExtension(item.RelativePath).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png"):
                return RedactImageRegionsMultiFrame(item.SourceBytes, Path.GetExtension(item.RelativePath), item, out name);
            case "Image":
                return WithoutPhotoDetails(item.SourceBytes);
            case "Text" when selected.Count > 0:
                return RedactTextBytes(item.SourceBytes, selected, resolver);
            default:
                return item.SourceBytes;
        }
    }

    private static byte[] RedactPdfRegions(byte[] pdfBytes, List<RedactionRegion> regions, List<string> known, CancellationToken ct = default)
    {
        byte[] burned = PdfRedaction.ApplyPermanentRedactions(pdfBytes, password: null, regions, ct: ct, terms: known);
        return PdfOperations.SanitizeDocument(burned, null, stripMetadata: true, removeBookmarks: true, flattenAnnotations: false);
    }

    private static byte[] RedactImageRegionsMultiFrame(byte[] imgBytes, string ext, BulkRedactionFileItem item, out string outRelPath)
    {
        outRelPath = item.RelativePath;
        List<BitmapSource> frames = LoadOrientedFramesFromBytes(imgBytes);
        var outFrames = new List<BitmapSource>(frames.Count);
        for (int fi = 0; fi < frames.Count; fi++)
        {
            BitmapSource bgra = frames[fi];
            int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
            byte[] pixels = new byte[stride * h];
            bgra.CopyPixels(pixels, stride, 0);

            if (item.GetEffectiveImageRegions(fi) is { Count: > 0 } rects)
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
            var outBmp = BitmapSource.Create(w, h, bgra.DpiX, bgra.DpiY, PixelFormats.Bgra32, null, pixels, stride);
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
        else if (lowExt == ".gif")
            enc = new GifBitmapEncoder();
        else
        {
            enc = new PngBitmapEncoder();
            if (lowExt == ".webp")
                outRelPath = Path.ChangeExtension(item.RelativePath, ".png");
        }

        if (outFrames.Count == 0)
            throw new InvalidDataException("Image contains no decodable frames.");
        if (enc is TiffBitmapEncoder or GifBitmapEncoder)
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
            if (!TextParts.Contains(eExt)) continue;
            string lowFull = e.FullName.Replace('\\', '/').ToLowerInvariant();
            if (lowFull == "[content_types].xml" || lowFull.Contains("/theme/")
                || lowFull.EndsWith("/styles.xml", StringComparison.Ordinal) || lowFull.EndsWith("/fonttable.xml", StringComparison.Ordinal)
                || lowFull.EndsWith("/numbering.xml", StringComparison.Ordinal) || lowFull.EndsWith("/settings.xml", StringComparison.Ordinal)
                || lowFull.EndsWith("/websettings.xml", StringComparison.Ordinal) || lowFull.EndsWith("/calcchain.xml", StringComparison.Ordinal))
                continue;
            using Stream es = e.Open();
            byte[] partBytes = ReadEntryCapped(es, ref acc, 128L * 1024 * 1024);
            if (StillThere(partBytes, terms)) leaks.Add($"{e.FullName} still contains redacted value");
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
        return ms.ToArray();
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
            if (wb?.Workbook is not null) WithoutPivots(wb);
            if (wb is not null && pairs.Count > 0)
            {
                if (wb.Workbook?.Sheets is not null)
                {
                    bool wbDirty = false;
                    // Names that stay are taken from the start: Excel calls a workbook with the same name twice damaged
                    var usedSheetNames = new HashSet<string>(wb.Workbook.Sheets.Elements<S.Sheet>().Select(s => s.Name?.Value ?? "").Where(n => ApplyPairs(n, pairs) == n), StringComparer.OrdinalIgnoreCase);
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
        return ms.ToArray();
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
                SafeFile.CommitTempFile(tmpOut, outputPath);
                return count;
            }
            finally
            {
                SafeFile.TryDelete(tmpOut, "Redact");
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
            byte[] back = RestoreInside(bytes, pairs, out bool any);
            if (any) filesTouched++;
            return back;
        }
        if (low == ".xlsx")
        {
            using var ms = new MemoryStream();
            ms.Write(bytes, 0, bytes.Length);
            ms.Position = 0;
            bool touched = false;
            using (var doc = SpreadsheetDocument.Open(ms, true))
            {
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
                            var usedNames = new HashSet<string>(wb.Workbook.Sheets.Elements<S.Sheet>().Select(s => s.Name?.Value ?? "").Where(n => ApplyPairs(ApplyPairs(n, pairs), sheetPairs) == n), StringComparer.OrdinalIgnoreCase);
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
            }
            byte[] back = RestoreInside(ms.ToArray(), pairs, out bool more);
            if (touched || more) filesTouched++;
            return back;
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
            pkg.PackageProperties.Creator = string.Empty;
            pkg.PackageProperties.LastModifiedBy = string.Empty;
            pkg.PackageProperties.Title = string.Empty;
            pkg.PackageProperties.Subject = string.Empty;
            pkg.PackageProperties.Description = string.Empty;
            pkg.PackageProperties.Keywords = string.Empty;
            pkg.PackageProperties.Category = string.Empty;
            pkg.PackageProperties.ContentStatus = string.Empty;
            // The company, the manager, and the names of the sheets once more
            if (pkg is WordprocessingDocument { ExtendedFilePropertiesPart: { } w }) pkg.DeletePart(w);
            if (pkg is SpreadsheetDocument { ExtendedFilePropertiesPart: { } x }) pkg.DeletePart(x);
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
                catch (Exception ex)
                {
                    AppLogger.Warn("BulkRedact", $"'{item.RelativePath}' could not be searched for what other files contain", ex.Message);
                    item.Warning ??= NotSearched;
                }
            }
            foreach (BulkRedactionFileItem picture in Pictures(item))
            {
                // Where the spelling of the picture's reading differs a little, the search of its own finds it
                var here = new HashSet<string>(picture.Matches.Select(m => m.MatchedText.Trim()), StringComparer.OrdinalIgnoreCase);
                List<(string Category, string Term)> missing = [.. termList.Where(t => !here.Contains(t.Term))];
                var wanted = new PiiScanOptions(false, false, false, false, false, false, false, [.. missing.Select(t => t.Term)], Tan: false, BankPassport: false, ClientNamesAddresses: false, RedactQrCodes: false);
                for (int f = 0; missing.Count > 0 && f < picture.Pages.Count; f++)
                    foreach (PiiCandidate c in PdfRedaction.ScanOcrPageResult(f, picture.Pages[f].Size, picture.Pages[f].Read, wanted))
                    {
                        var m = new BulkRedactionMatch
                        {
                            Selected = true, RelativePath = picture.RelativePath, FileKind = "Image", LocationLabel = "Picture (Cross-File)", PageIndex = f, PdfRects = c.Rects, MatchedText = c.MatchedText,
                            Category = missing.FirstOrDefault(t => t.Term.Equals(c.MatchedText, StringComparison.OrdinalIgnoreCase)).Category ?? "Keyword"
                        };
                        picture.Matches.Add(m);
                        if (!ReferenceEquals(picture, item)) item.Matches.Add(m);
                    }
            }
            if (item.FileKind is "Word" or "Excel" or "Text")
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

    private static IEnumerable<BulkRedactionFileItem> Pictures(BulkRedactionFileItem item) =>
        item.FileKind == "Image" ? [item] : item.Inside.SelectMany(i => Pictures(i.Item));

    private const string NotSearched = "could not be searched for what the other files contain";

    private static string ExtractRawSearchableText(BulkRedactionFileItem item)
    {
        try
        {
            if (item.FileKind == "Text") return DecodeTextDetectEncoding(item.SourceBytes, out _);
            string others = string.Join("\n", OtherWords(item.SourceBytes).Select(o => o.Text).Concat(item.Inside.Where(i => i.Item.FileKind is "Word" or "Excel" or "Text").Select(i => ExtractRawSearchableText(i.Item))));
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
                return sb.AppendLine(others).ToString();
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
                return sb.AppendLine(others).ToString();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("BulkRedact", $"'{item.RelativePath}' could not be searched for what other files contain", ex.Message);
            item.Warning ??= NotSearched;
        }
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

    internal static BitmapSource LoadBitmapFromBytes(byte[] bytes) => ImagePdfService.Upright(bytes);
}
