using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DW = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using Xdr = DocumentFormat.OpenXml.Drawing.Spreadsheet;
using Ss = DocumentFormat.OpenXml.Spreadsheet;
using Wp = DocumentFormat.OpenXml.Wordprocessing;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

public enum OfficePdfOrientation { Auto, PortraitA4, LandscapeA4 }

/// <summary>100% offline converter turning Word (.docx), Excel (.xlsx), Markdown (.md), HTML (.html), CSV & TXT into clean vector PDFs.</summary>
public static partial class OfficeToPdfService
{
    public static readonly string[] SupportedExtensions = [".docx", ".xlsx", ".pptx", ".md", ".html", ".htm", ".txt", ".csv"];

    // PDFsharp refuses a resolver once it has drawn any text, so it is set when the program loads.
    [ModuleInitializer]
    internal static void RegisterFontFallback() => GlobalFontSettings.FallbackFontResolver = new NirmalaFontResolver();

    /// <summary>Converts file after file into a folder. One that cannot be converted is named with its reason and does not stop the others.</summary>
    internal static async Task<List<BatchItemResult>> ConvertFilesAsync(IReadOnlyList<string> files, string outDir, OfficePdfOrientation orient, Action<string, double?> report, CancellationToken ct)
    {
        var results = new List<BatchItemResult>();
        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string src = files[i];
            report($"Converting ({i + 1}/{files.Count}): {Path.GetFileName(src)}...", i * 100.0 / files.Count);
            try
            {
                using LeftOut.Listener missing = LeftOut.Listen();
                string dst = await Task.Run(() =>
                {
                    byte[] pdf = ConvertFileToPdf(src, orient);
                    ct.ThrowIfCancellationRequested();
                    string free = SafeFile.FreePath(outDir, Path.GetFileNameWithoutExtension(src) + ".pdf"); // "a.docx" and "a.xlsx" both want "a.pdf"
                    PdfOperations.SaveAtomic(free, pdf);
                    return free;
                }, ct);
                results.Add(new BatchItemResult(src, dst, true, "converted") { Missing = missing.Said });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.Error("Convert", $"Could not convert '{Path.GetFileName(src)}'", ex);
                results.Add(new BatchItemResult(src, null, false, ex.Plain()));
            }
        }
        return results;
    }

    public static byte[] ConvertFileToPdf(string inputPath, OfficePdfOrientation orientation = OfficePdfOrientation.Auto, bool preferLocalEdgeForHtml = true)
    {
        if (!File.Exists(inputPath))
            throw new FileNotFoundException("Input file not found.", inputPath);

        string ext = Path.GetExtension(inputPath).ToLowerInvariant();
        string title = Path.GetFileNameWithoutExtension(inputPath);
        try
        {
            return ext switch
            {
                ".docx" => ConvertWordToPdf(File.ReadAllBytes(inputPath), title, orientation),
                ".xlsx" => ConvertExcelToPdf(File.ReadAllBytes(inputPath), title, orientation),
                ".pptx" => ConvertPowerPointToPdf(File.ReadAllBytes(inputPath), title, orientation),
                ".md" => ConvertMarkdownToPdf(MultiFormatRedactor.DecodeTextDetectEncoding(File.ReadAllBytes(inputPath), out _), title, orientation),
                ".csv" => ConvertCsvToPdf(MultiFormatRedactor.DecodeTextDetectEncoding(File.ReadAllBytes(inputPath), out _), title, orientation),
                ".txt" => ConvertPlainTextToPdf(MultiFormatRedactor.DecodeTextDetectEncoding(File.ReadAllBytes(inputPath), out _), title, orientation),
                ".html" or ".htm" => ConvertHtmlFileToPdf(inputPath, title, orientation, preferLocalEdgeForHtml),
                _ => throw new NotSupportedException($"Unsupported format '{ext}'. Supported: {string.Join(", ", SupportedExtensions)}")
            };
        }
        catch (Exception ex) when (ext is ".docx" or ".xlsx" or ".pptx"
            && ex is FileFormatException or InvalidDataException or OpenXmlPackageException or System.Xml.XmlException)
        {
            throw new InvalidDataException($"'{Path.GetFileName(inputPath)}' could not be read. The file is empty, damaged, password-protected or not a real {ext} file.", ex);
        }
    }

    public static byte[] ConvertExcelToPdf(byte[] xlsxBytes, string title, OfficePdfOrientation orientation = OfficePdfOrientation.Auto)
    {
        var sw = Stopwatch.StartNew();
        using var inMs = new MemoryStream(xlsxBytes, writable: false);
        using SpreadsheetDocument xlDoc = SpreadsheetDocument.Open(inMs, false);
        WorkbookPart? wbPart = xlDoc.WorkbookPart;
        var sst = wbPart?.SharedStringTablePart?.SharedStringTable;

        using var pdf = CreatePdfDoc(title);
        if (wbPart?.Workbook?.Sheets is not null)
        {
            Dictionary<uint, string> numberFormats = BuildExcelStyleFormats(wbPart.WorkbookStylesPart?.Stylesheet);
            int sheetIndex = -1;
            bool date1904 = wbPart.Workbook.WorkbookProperties?.Date1904?.Value == true;
            var furniture = new ExcelHeadersFooters(title);
            var art = new OfficeArt(wbPart.ThemePart);
            foreach (Ss.Sheet sheet in wbPart.Workbook.Sheets.Elements<Ss.Sheet>())
            {
                sheetIndex++;
                if (sheet.State?.Value == Ss.SheetStateValues.Hidden || sheet.State?.Value == Ss.SheetStateValues.VeryHidden)
                    continue;

                string? relId = sheet.Id?.Value;
                if (string.IsNullOrEmpty(relId)) continue;
                if (!wbPart.TryGetPartById(relId, out OpenXmlPart? part) || part is not WorksheetPart wsPart) continue;
                Ss.SheetData? sheetData = wsPart.Worksheet?.GetFirstChild<Ss.SheetData>();
                if (sheetData is null) continue;

                var hiddenCols = new HashSet<int>();
                if (wsPart.Worksheet is not null)
                {
                    foreach (Ss.Columns colsEl in wsPart.Worksheet.Elements<Ss.Columns>())
                    {
                        foreach (Ss.Column col in colsEl.Elements<Ss.Column>())
                        {
                            if (col.Hidden?.Value == true && col.Min is not null && col.Max is not null)
                            {
                                uint cMin = col.Min.Value;
                                uint cMax = Math.Min(col.Max.Value, cMin + 2000);
                                for (uint ci = cMin; ci <= cMax; ci++)
                                    hiddenCols.Add((int)(ci - 1));
                            }
                        }
                    }
                }

                // Print area and print titles are workbook names local to the sheet.
                List<CellArea> printArea = ReadExcelDefinedAreas(wbPart.Workbook, "_xlnm.Print_Area", sheetIndex);
                CellArea? titleRows = ReadExcelDefinedAreas(wbPart.Workbook, "_xlnm.Print_Titles", sheetIndex)
                    .Where(a => a.FirstCol == 0 && a.LastCol == int.MaxValue).Select(a => (CellArea?)a).FirstOrDefault();
                bool IsTitleRow(uint row) => titleRows is { } t && row >= t.FirstRow && row <= t.LastRow;

                var visibleColumns = new Dictionary<int, int>();
                bool IsColumnPrinted(int col) => !hiddenCols.Contains(col) && (printArea.Count == 0 || printArea.Any(a => col >= a.FirstCol && col <= a.LastCol));
                int PrintedBefore(int col)
                {
                    if (col <= 0) return 0;
                    if (!visibleColumns.TryGetValue(col, out int n))
                        visibleColumns[col] = n = Enumerable.Range(0, col).Count(IsColumnPrinted);
                    return n;
                }

                var mergedRowSpans = ParseExcelMergedHorizontalSpans(wsPart.Worksheet);

                // Pre-index numeric cell values so formulas with uncached <v> (SUM/AVERAGE/MIN/MAX/COUNT/arithmetic) evaluate cleanly
                var numericGrid = new Dictionary<(int Col, int Row), double>();
                foreach (Ss.Row r in sheetData.Elements<Ss.Row>())
                {
                    int rNum = (int)(r.RowIndex?.Value ?? 0);
                    foreach (Ss.Cell c in r.Elements<Ss.Cell>())
                    {
                        int cIdx = ParseExcelColIndex(c.CellReference?.Value);
                        if (cIdx < 0 || rNum <= 0) continue;
                        if (c.DataType is null || c.DataType.Value == Ss.CellValues.Number)
                        {
                            string? rawV = c.CellValue?.Text;
                            if (!string.IsNullOrWhiteSpace(rawV) && double.TryParse(rawV, NumberStyles.Any, CultureInfo.InvariantCulture, out double dv))
                                numericGrid[(cIdx, rNum)] = dv;
                        }
                    }
                }

                var rawRows = new List<(uint RowIndex, List<string> Vals)>();
                int maxCols = 0;
                foreach (Ss.Row r in sheetData.Elements<Ss.Row>())
                {
                    if (r.Hidden?.Value == true) continue;

                    int rNum = (int)(r.RowIndex?.Value ?? (uint)(rawRows.Count + 1));
                    var rowVals = new List<string>();
                    bool isTitle = IsTitleRow((uint)rNum);
                    if (!isTitle && printArea.Count > 0 && !printArea.Any(a => rNum >= a.FirstRow && rNum <= a.LastRow)) continue;
                    foreach (Ss.Cell c in r.Elements<Ss.Cell>())
                    {
                        int colIdx = ParseExcelColIndex(c.CellReference?.Value);
                        if (colIdx >= 0 && !IsColumnPrinted(colIdx))
                            continue;
                        if (colIdx >= 0)
                        {
                            int targetVis = PrintedBefore(colIdx);
                            while (rowVals.Count < targetVis) rowVals.Add(string.Empty);
                        }
                        string? format = c.StyleIndex?.Value is uint style && numberFormats.TryGetValue(style, out string? code) ? code : null;
                        string cellTxt = ReadExcelCellText(c, sst, format, date1904);
                        if (string.IsNullOrWhiteSpace(cellTxt) && !string.IsNullOrWhiteSpace(c.CellFormula?.Text)
                            && TryEvaluateSimpleExcelFormula(c.CellFormula.Text, numericGrid, out double evalVal))
                        {
                            if (colIdx >= 0) numericGrid[(colIdx, rNum)] = evalVal;
                            cellTxt = (format is null ? null : FormatExcelNumber(evalVal, format, date1904))
                                ?? Math.Round(evalVal, 6).ToString("0.######", CultureInfo.InvariantCulture);
                        }
                        rowVals.Add(cellTxt);
                    }
                    while (rowVals.Count > 0 && string.IsNullOrWhiteSpace(rowVals[^1]))
                        rowVals.RemoveAt(rowVals.Count - 1);
                    if (rowVals.Count > 0)
                    {
                        maxCols = Math.Max(maxCols, rowVals.Count);
                        rawRows.Add((r.RowIndex?.Value ?? (uint)(rawRows.Count + 1), rowVals));
                    }
                }
                List<(Graphic What, uint Row)> pictures = ExcelPictures(wsPart, printArea, art, range => ExcelRange(wbPart, range, wbPart.SharedStringTablePart));
                if (rawRows.Count == 0 && pictures.Count == 0) continue;
                uint firstRow = rawRows.Count > 0 ? rawRows[0].RowIndex : 1;

                // Auto follows the sheet's page setup; a workbook without any keeps the guess from the column count.
                Ss.PageSetup? setup = wsPart.Worksheet?.GetFirstChild<Ss.PageSetup>();
                bool fitToPage = wsPart.Worksheet?.GetFirstChild<Ss.SheetProperties>()?.GetFirstChild<Ss.PageSetupProperties>()?.FitToPage?.Value == true;
                using var writer = new VectorFlowWriter(pdf, ExcelPageLayout(setup, wsPart.Worksheet?.GetFirstChild<Ss.PageMargins>(), fitToPage, orientation, maxCols));
                string sheetName = sheet.Name?.Value ?? "Sheet";
                furniture.StartSheet(wsPart.Worksheet?.GetFirstChild<Ss.HeaderFooter>(), setup, sheetName);
                writer.PageStarting = furniture.Reserve;
                // The manual print scale; "fit to page" overrules it.
                double scale = !fitToPage && setup?.Scale?.Value is uint percent ? Math.Clamp(percent, 10u, 400u) / 100.0 : 1.0;
                writer.DrawWrappedParagraph(sheetName, 13.5 * scale, bold: true, isHeading: true);

                foreach (var (what, _) in pictures.Where(p => p.Row <= firstRow)) writer.DrawGraphic(what);

                var tableRows = new List<List<string>>();
                var banners = new List<(string Text, bool Repeats)>();
                void DrawBanner(string banner) => writer.DrawWrappedParagraph(banner, 11.2 * scale, bold: true, isHeading: false, alignment: "Center");
                int startRow = 0;
                while (startRow < rawRows.Count && startRow < 3)
                {
                    var (rIdx, vals) = rawRows[startRow];
                    int nonEmpty = vals.Count(v => !string.IsNullOrWhiteSpace(v));
                    bool isMergedBanner = nonEmpty == 1 && mergedRowSpans.TryGetValue(rIdx, out int spanCols) && spanCols >= Math.Max(2, maxCols - 1);
                    if (isMergedBanner)
                    {
                        string banner = vals.First(v => !string.IsNullOrWhiteSpace(v)).Trim();
                        banners.Add((banner, IsTitleRow(rIdx)));
                        DrawBanner(banner);
                        startRow++;
                    }
                    else break;
                }

                var repeatRows = new List<int>();
                for (int ri = startRow; ri < rawRows.Count; ri++)
                {
                    var rv = rawRows[ri].Vals;
                    while (rv.Count < maxCols) rv.Add(string.Empty);
                    if (IsTitleRow(rawRows[ri].RowIndex)) repeatRows.Add(tableRows.Count);
                    tableRows.Add(rv);
                }

                if (tableRows.Count > 0)
                {
                    // "Fit to N pages tall" shrinks the sheet; 0 means as many pages as it needs. The width always fits one page.
                    int fitPages = fitToPage ? (int)(setup?.FitToHeight?.Value ?? 1) : 0;
                    writer.DrawTable(tableRows, firstRowHeader: true, rightAlignNumbers: true, repeatRows, fitPages,
                        () => { foreach (var (banner, repeats) in banners) if (repeats) DrawBanner(banner); }, scale);
                }
                foreach (var (what, _) in pictures.Where(p => p.Row > firstRow)) writer.DrawGraphic(what);
                writer.EnsureAtLeastOnePage();
            }
            furniture.Draw(pdf);
        }

        if (pdf.PageCount == 0)
        {
            using var emptyW = new VectorFlowWriter(pdf, PageLayout.A4(landscape: false));
            emptyW.DrawWrappedParagraph("(Empty workbook)", 10.5, bold: false);
            emptyW.EnsureAtLeastOnePage();
        }

        int pageCount = pdf.PageCount;
        byte[] result = SavePdfBytes(pdf);
        AppLogger.Action("Convert", $"Excel (.xlsx) -> PDF ({pageCount} pg, {result.Length / 1024} KB) in {sw.ElapsedMilliseconds}ms");
        return result;
    }

    /// <summary>Converts PowerPoint (.pptx) decks to crisp native vector PDF pages preserving slide dimensions, fills, text styles, tables &amp; embedded images.</summary>
    public static byte[] ConvertPowerPointToPdf(byte[] pptxBytes, string title, OfficePdfOrientation orientation = OfficePdfOrientation.Auto)
    {
        var sw = Stopwatch.StartNew();
        using var inMs = new MemoryStream(pptxBytes, writable: false);
        using PresentationDocument presDoc = PresentationDocument.Open(inMs, false);
        PresentationPart? presPart = presDoc.PresentationPart;
        P.Presentation? pres = presPart?.Presentation;

        double slideWPt = (pres?.SlideSize?.Cx?.Value ?? 12192000) / 12700.0;
        double slideHPt = (pres?.SlideSize?.Cy?.Value ?? 6858000) / 12700.0;
        if (slideWPt < 72 || slideHPt < 72) { slideWPt = 960.0; slideHPt = 540.0; }

        double pageWPt = orientation == OfficePdfOrientation.PortraitA4 ? 595.28
            : orientation == OfficePdfOrientation.LandscapeA4 ? 841.89
            : slideWPt;
        double pageHPt = orientation == OfficePdfOrientation.PortraitA4 ? 841.89
            : orientation == OfficePdfOrientation.LandscapeA4 ? 595.28
            : slideHPt;

        double scale = Math.Min(pageWPt / slideWPt, pageHPt / slideHPt);
        double offX = (pageWPt - slideWPt * scale) * 0.5;
        double offY = (pageHPt - slideHPt * scale) * 0.5;

        using var pdf = CreatePdfDoc(title);
        var slideIds = pres?.SlideIdList?.Elements<P.SlideId>().ToList() ?? [];
        var looks = new Dictionary<SlideMasterPart, SlideLook>();

        foreach (P.SlideId sId in slideIds)
        {
            string? rId = sId.RelationshipId?.Value;
            if (string.IsNullOrEmpty(rId) || presPart is null) continue;
            if (presPart.GetPartById(rId) is not SlidePart slidePart) continue;
            P.Slide? slide = slidePart.Slide;
            // A hidden slide is left out, as hidden sheets are.
            if (slide is null || slide.Show?.Value == false) continue;

            PdfPage page = pdf.AddPage();
            page.Width = XUnit.FromPoint(pageWPt);
            page.Height = XUnit.FromPoint(pageHPt);

            using XGraphics gfx = XGraphics.FromPdfPage(page);
            gfx.DrawRectangle(XBrushes.White, 0, 0, pageWPt, pageHPt);

            P.ShapeTree? tree = slide.CommonSlideData?.ShapeTree;
            if (tree is null) continue;
            SlideLayoutPart? layout = slidePart.SlideLayoutPart;
            SlideMasterPart? master = layout?.SlideMasterPart;
            if (master is null || !looks.TryGetValue(master, out SlideLook? look))
            {
                look = new SlideLook(new OfficeArt(master?.ThemePart ?? presPart.ThemePart, master?.SlideMaster?.ColorMap is { } map ? XElement.Parse(map.OuterXml) : null), master, presPart);
                if (master is not null) looks[master] = look;
            }
            var whole = new XRect(offX, offY, slideWPt * scale, slideHPt * scale);
            gfx.IntersectClip(whole);
            foreach ((OpenXmlPart? Part, P.CommonSlideData? Data) from in new (OpenXmlPart?, P.CommonSlideData?)[] { (slidePart, slide.CommonSlideData), (layout, layout?.SlideLayout?.CommonSlideData), (master, master?.SlideMaster?.CommonSlideData) })
                if (from.Part is { } owner && from.Data?.Background is { } ground && DrawBackground(gfx, owner, ground, look.Art, whole)) break;
            // What the layout and the master carry, such as a logo or a coloured bar, lies below the slide's own
            if (slide.ShowMasterShapes?.Value != false)
            {
                if (layout?.SlideLayout?.ShowMasterShapes?.Value != false && master?.SlideMaster?.CommonSlideData?.ShapeTree is { } common) DrawPptxTree(gfx, master, common, look with { Below = true }, offX, offY, scale);
                if (layout?.SlideLayout?.CommonSlideData?.ShapeTree is { } shared) DrawPptxTree(gfx, layout, shared, look with { Below = true }, offX, offY, scale);
            }
            DrawPptxTree(gfx, slidePart, tree, look, offX, offY, scale);
        }

        if (pdf.PageCount == 0)
        {
            PdfPage blank = pdf.AddPage();
            blank.Width = XUnit.FromPoint(pageWPt);
            blank.Height = XUnit.FromPoint(pageHPt);
        }

        int slideCount = pdf.PageCount;
        byte[] outBytes = SavePdfBytes(pdf);
        AppLogger.Action("Convert", $"PowerPoint (.pptx) -> PDF ({slideCount} slide(s), {outBytes.Length / 1024} KB) in {sw.ElapsedMilliseconds}ms");
        return outBytes;
    }

    /// <summary>The PDF writer reads PNG, JPEG, BMP and the like. Everything else Windows can read is turned into PNG first: WebP, icons, and the drawings (WMF, EMF) of older Office files.</summary>
    private static XImage OpenPicture(MemoryStream picture)
    {
        try { return XImage.FromStream(picture); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppLogger.Info("Convert", "A picture is converted before it is drawn: " + ex.Message); }
        picture.Position = 0;
        BitmapSource seen;
        try { seen = BitmapFrame.Create(picture, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad); }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            // Not a picture of points: read it as a drawing (WMF, EMF). If it is none of these either, that read throws and the caller says so.
            picture.Position = 0;
            using var drawing = new System.Drawing.Imaging.Metafile(picture);
            double k = Math.Min(3000.0 / Math.Max(drawing.Width, drawing.Height), Math.Max(1.0, 300.0 / Math.Max(72f, drawing.HorizontalResolution)));
            using var bmp = new System.Drawing.Bitmap(Math.Max(1, (int)(drawing.Width * k)), Math.Max(1, (int)(drawing.Height * k)));
            using (var g = System.Drawing.Graphics.FromImage(bmp)) { g.Clear(System.Drawing.Color.White); g.DrawImage(drawing, 0, 0, bmp.Width, bmp.Height); }
            var made = new MemoryStream();
            bmp.Save(made, System.Drawing.Imaging.ImageFormat.Png);
            made.Position = 0;
            return XImage.FromStream(made);
        }
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(seen) } };
        var ready = new MemoryStream();
        png.Save(ready);
        ready.Position = 0;
        return XImage.FromStream(ready);
    }

    /// <summary>The pictures of a sheet with their size and the row they begin in. Columns have other widths in the PDF, so a picture stands above or below the cells.</summary>
    private static List<(Graphic What, uint Row)> ExcelPictures(WorksheetPart sheet, List<CellArea> printArea, OfficeArt art, Func<string, List<string?>> cells)
    {
        var found = new List<(Graphic, uint)>();
        if (sheet.DrawingsPart is not { WorksheetDrawing: { } drawing } part) return found;
        foreach (OpenXmlElement item in drawing.Descendants().Where(d => d is Xdr.Picture or Xdr.GraphicFrame or Xdr.Shape))
        {
            OpenXmlElement? anchor = item.Ancestors().FirstOrDefault(a => a.Parent == drawing);
            Xdr.FromMarker? from = anchor?.GetFirstChild<Xdr.FromMarker>();
            uint row = uint.TryParse(from?.RowId?.Text, out uint r) ? r + 1 : 1;
            int col = int.TryParse(from?.ColumnId?.Text, out int c) ? c : 0;
            if (from is not null && printArea.Count > 0 && !printArea.Any(a => row >= a.FirstRow && row <= a.LastRow && col >= a.FirstCol && col <= a.LastCol)) continue;
            if (item is Xdr.Picture pic)
            {
                if (pic.BlipFill?.Blip?.Embed?.Value is not { Length: > 0 } id || !part.TryGetPartById(id, out OpenXmlPart? at) || at is not ImagePart image) { LeftOut.Say(NoPicture); continue; }
                using var ms = new MemoryStream();
                using (Stream s = image.GetStream(FileMode.Open, FileAccess.Read)) s.CopyTo(ms);
                DW.Extents? size = pic.ShapeProperties?.Transform2D?.Extents;
                found.Add((new Graphic(ms.ToArray(), new XSize(Math.Max(8.0, (size?.Cx?.Value ?? 1_800_000L) / 12700.0), Math.Max(8.0, (size?.Cy?.Value ?? 900_000L) / 12700.0))), row));
                continue;
            }
            XSize shown = ExcelSpan(sheet, anchor);
            if (item is Xdr.Shape)
            {
                // A shape without words is decoration: cells have other places here, so it would point at nothing
                if (string.IsNullOrWhiteSpace(item.InnerText)) continue;
                XElement shape = XElement.Parse(item.OuterXml);
                if (shape.Child("spPr")?.Child("xfrm") is { } own && OfficeArt.Frame(own) is { Width: > 1, Height: > 1 } f) shown = f.Size;
                found.Add((new Graphic(null, shown, (g, box, k) => art.Shape(g, shape, _ => box, k, new XElement("xfrm"))), row));
            }
            else if (Framed(part, item, art, cells) is { } framed) found.Add((framed with { Shown = shown }, row));
        }
        return found;
    }

    /// <summary>The size of what is fixed to cells, from the widths and heights of those.</summary>
    private static XSize ExcelSpan(WorksheetPart sheet, OpenXmlElement? anchor)
    {
        if (anchor?.GetFirstChild<Xdr.Extent>() is { } ext) return new XSize(Math.Max(8, (ext.Cx?.Value ?? 0) / 12700.0), Math.Max(8, (ext.Cy?.Value ?? 0) / 12700.0));
        if (anchor?.GetFirstChild<Xdr.FromMarker>() is not { } from || anchor.GetFirstChild<Xdr.ToMarker>() is not { } to) return new XSize(360, 216);
        static double N(OpenXmlLeafTextElement? e) => double.TryParse(e?.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : 0;
        Ss.SheetFormatProperties? usual = sheet.Worksheet?.GetFirstChild<Ss.SheetFormatProperties>();
        List<Ss.Column> cols = [.. sheet.Worksheet?.Descendants<Ss.Column>() ?? []];
        double Wide(int i) => cols.FirstOrDefault(k => k.Min?.Value <= i + 1 && k.Max?.Value >= i + 1) is { } k ? k.Hidden?.Value == true ? 0 : ((k.Width?.Value ?? 8.43) * 7 + 5) * 0.75 : usual?.DefaultColumnWidth?.Value is { } d ? (d * 7 + 5) * 0.75 : 48;
        Dictionary<uint, double> rows = [];
        foreach (Ss.Row r in sheet.Worksheet?.Descendants<Ss.Row>() ?? []) if (r.RowIndex?.Value is { } n) rows[n] = r.Hidden?.Value == true ? 0 : r.Height?.Value ?? usual?.DefaultRowHeight?.Value ?? 15;
        int c1 = (int)N(from.ColumnId), c2 = (int)Math.Min(N(to.ColumnId), N(from.ColumnId) + 200), r1 = (int)N(from.RowId), r2 = (int)Math.Min(N(to.RowId), N(from.RowId) + 500);
        double w = Enumerable.Range(c1, Math.Max(0, c2 - c1)).Sum(Wide) + (N(to.ColumnOffset) - N(from.ColumnOffset)) / 12700, h = Enumerable.Range(r1, Math.Max(0, r2 - r1)).Sum(i => rows.GetValueOrDefault((uint)i + 1, usual?.DefaultRowHeight?.Value ?? 15)) + (N(to.RowOffset) - N(from.RowOffset)) / 12700;
        return new XSize(Math.Max(24, w), Math.Max(18, h));
    }

    /// <summary>The cells of a range such as 'Sheet 1'!$B$2:$B$9, for charts of programs that do not keep the numbers with the chart.</summary>
    private static List<string?> ExcelRange(WorkbookPart book, string range, SharedStringTablePart? texts)
    {
        var found = new List<string?>();
        int bang = range.LastIndexOf('!');
        if (bang < 0 || range.Contains(',')) return found;
        string name = range[..bang].Trim('\'').Replace("''", "'"); string[] ends = range[(bang + 1)..].Replace("$", "").Split(':');
        if (book.Workbook?.Descendants<Ss.Sheet>().FirstOrDefault(s => string.Equals(s.Name?.Value, name, StringComparison.OrdinalIgnoreCase))?.Id?.Value is not { } id || !book.TryGetPartById(id, out OpenXmlPart? p) || p is not WorksheetPart { Worksheet: { } ws }) return found;
        static int RowOf(string cell) => int.TryParse(new string([.. cell.Where(char.IsAsciiDigit)]), out int r) ? r : 0;
        (int c1, int r1, int c2, int r2) = (ParseExcelColIndex(ends[0]), RowOf(ends[0]), ParseExcelColIndex(ends[^1]), RowOf(ends[^1]));
        if (c1 < 0 || c2 < c1 || r1 < 1 || r2 < r1 || (long)(c2 - c1 + 1) * (r2 - r1 + 1) > 20000) return found;
        var held = new Dictionary<(int, int), string?>();
        foreach (Ss.Cell c in ws.Descendants<Ss.Cell>())
            if (c.CellReference?.Value is { } at && RowOf(at) is var r && r >= r1 && r <= r2 && ParseExcelColIndex(at) is var k && k >= c1 && k <= c2)
                held[(r, k)] = c.DataType?.Value == Ss.CellValues.SharedString && int.TryParse(c.CellValue?.Text, out int i) ? texts?.SharedStringTable?.Elements<Ss.SharedStringItem>().ElementAtOrDefault(i)?.InnerText : c.DataType?.Value == Ss.CellValues.InlineString ? c.InlineString?.InnerText : c.CellValue?.Text;
        for (int r = r1; r <= r2; r++) for (int k = c1; k <= c2; k++) found.Add(held.GetValueOrDefault((r, k)));
        return found;
    }

    /// <summary>Something that stands in the text or beside the cells: a picture, or a chart, diagram or shape that is drawn.</summary>
    private sealed record Graphic(byte[]? Data, XSize? Shown, Action<XGraphics, XRect, double>? Draw = null);

    /// <summary>The chart or diagram in a frame. Null, and said, when there is none that can be drawn.</summary>
    private static Graphic? Framed(OpenXmlPart owner, OpenXmlElement holder, OfficeArt art, Func<string, List<string?>>? cells = null)
    {
        try
        {
            XElement frame = XElement.Parse(holder.OuterXml);
            if (frame.Descendants().FirstOrDefault(e => e.Name.LocalName == "chart") is { } link && OfficeArt.RelationId(link, "id") is { } id && owner.TryGetPartById(id, out OpenXmlPart? part) && part is ChartPart
                && OfficeChart.Read(art, OfficeArt.Xml(part), cells) is { } chart) return new Graphic(null, null, chart.Draw);
            if (frame.Descendants().FirstOrDefault(e => e.Name.LocalName == "relIds") is { } ids && OfficeArt.DiagramDrawing(owner, OfficeArt.RelationId(ids, "dm")) is { } drawing)
                return new Graphic(null, null, (g, box, k) => { if (!art.Diagram(g, drawing, box, k)) LeftOut.Say(NoChart); });
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or FormatException or OverflowException or InvalidOperationException or ArgumentException) { AppLogger.Warn("Convert", "A chart or diagram could not be read", ex.Message); }
        LeftOut.Say(NoChart);
        return null;
    }

    internal static List<string> Wrap(XGraphics g, string text, XFont font, double width) => VectorFlowWriter.WrapLines(g, text, font, width);

    private const string NoPicture = "A picture is in a format that cannot be read. It is not in the PDF.";
    private const string NoChart = "A chart or diagram is of a kind that cannot be drawn. It is not in the PDF. To keep it, use Save as PDF in the Office program itself.";

    /// <summary>What the slides of one master share. <paramref name="Below"/>: only what is not a place for the slide's own text.</summary>
    private sealed record SlideLook(OfficeArt Art, SlideMasterPart? Master, PresentationPart Deck, bool Below = false)
    {
        private readonly XElement? _texts = Master?.SlideMaster?.TextStyles is { } t ? XElement.Parse(t.OuterXml) : null, _usual = Deck.Presentation?.DefaultTextStyle is { } d ? XElement.Parse(d.OuterXml) : null;

        /// <summary>The lists of text styles that apply to a place, the nearest first, and how its text lies.</summary>
        public (List<XElement> Styles, XElement? Body) Of(SlidePart? slide, P.Shape shape)
        {
            var styles = new List<XElement>();
            XElement? body = null;
            P.PlaceholderShape? ph = Placeholder(shape);
            string kind = ph?.Type?.InnerText ?? "obj";
            if (ph is not null)
                foreach (P.Shape? above in new[] { InheritedShape(slide, shape, 0), InheritedShape(slide, shape, 1) })
                    if (above?.TextBody is { } words)
                    {
                        if (words.ListStyle is { HasChildren: true } list) styles.Add(XElement.Parse(list.OuterXml));
                        if (words.BodyProperties is not { } lies) continue;
                        XElement these = XElement.Parse(lies.OuterXml);
                        if (body is null) body = these;
                        else foreach (XAttribute a in these.Attributes()) if (body.Attribute(a.Name) is null) body.Add(a);
                    }
            string set = ph is null || kind is "dt" or "ftr" or "sldNum" ? "otherStyle" : kind is "title" or "ctrTitle" ? "titleStyle" : "bodyStyle";
            if (ph is not null && _texts?.Child(set) is { } fromMaster) styles.Add(fromMaster);
            if (_usual is not null) styles.Add(_usual);
            return (styles, body);
        }
    }

    private static P.PlaceholderShape? Placeholder(P.Shape shp) => shp.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.GetFirstChild<P.PlaceholderShape>();

    private static bool DrawBackground(XGraphics gfx, OpenXmlPart owner, P.Background ground, OfficeArt art, XRect whole)
    {
        XElement e = XElement.Parse(ground.OuterXml);
        if (e.Child("bgPr") is { } own)
        {
            if (own.Child("blipFill") is { } picture) { DrawBlip(gfx, owner, picture, whole); return true; }
            if (art.Fill(own, null, whole) is { } fill) gfx.DrawRectangle(fill.Brush, whole);
            return true;
        }
        if (art.Colour(e.Child("bgRef"), null) is not { } colour) return false;
        gfx.DrawRectangle(new XSolidBrush(colour), whole);
        return true;
    }

    /// <summary>Puts a picture into a box, only the part of it that is shown.</summary>
    private static void DrawBlip(XGraphics gfx, OpenXmlPart owner, XElement fill, XRect box)
    {
        try
        {
            if (OfficeArt.RelationId(fill.Child("blip"), "embed") is not { Length: > 0 } id || !owner.TryGetPartById(id, out OpenXmlPart? part) || part is not ImagePart image) return;
            using var ms = new MemoryStream();
            using (Stream s = image.GetStream(FileMode.Open, FileAccess.Read)) s.CopyTo(ms);
            ms.Position = 0;
            using XImage ximg = OpenPicture(ms);
            XElement? cut = fill.Child("srcRect") ?? fill.Child("stretch")?.Child("fillRect");
            double l = OfficeArt.Num(cut, "l", 0) / 100000, t = OfficeArt.Num(cut, "t", 0) / 100000, w = 1 - l - OfficeArt.Num(cut, "r", 0) / 100000, h = 1 - t - OfficeArt.Num(cut, "b", 0) / 100000;
            if (fill.Child("srcRect") is null or { HasAttributes: false } || w <= 0.01 || h <= 0.01) { gfx.DrawImage(ximg, box); return; }
            XGraphicsState before = gfx.Save();
            gfx.IntersectClip(box);
            gfx.DrawImage(ximg, box.X - l / w * box.Width, box.Y - t / h * box.Height, box.Width / w, box.Height / h);
            gfx.Restore(before);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Convert", "PPTX image render skipped", ex.Message);
            LeftOut.Say(NoPicture);
        }
    }

    private static void DrawPptxTree(XGraphics gfx, OpenXmlPart owner, OpenXmlCompositeElement tree, SlideLook look, double offX, double offY, double scale)
    {
        XRect Place(XRect r) => new(offX + r.X * scale, offY + r.Y * scale, r.Width * scale, r.Height * scale);
        foreach (OpenXmlElement elem in tree.ChildElements)
        {
            // A newer kind of drawing with an older one beside it for programs that do not know it
            if (elem is AlternateContent either)
            {
                if ((OpenXmlCompositeElement?)either.GetFirstChild<AlternateContentFallback>() is { HasChildren: true } old) DrawPptxTree(gfx, owner, old, look, offX, offY, scale);
                continue;
            }
            // What is switched off in the selection pane is not seen on the slide either
            if (elem.Descendants<P.NonVisualDrawingProperties>().FirstOrDefault()?.Hidden?.Value == true) continue;
            if (elem is P.Picture pic)
            {
                if (look.Below && pic.NonVisualPictureProperties?.ApplicationNonVisualDrawingProperties?.GetFirstChild<P.PlaceholderShape>() is not null) continue;
                XElement xml = XElement.Parse(pic.OuterXml);
                // The picture is the fill of its frame, so a round frame cuts it round
                XElement props = new(xml.Child("spPr") ?? new XElement("spPr"));
                if (props.Child("xfrm") is null) continue;
                props.Add(new XElement("blipFill", xml.Child("blipFill")?.Nodes()));
                look.Art.Shape(gfx, new XElement("pic", props), Place, scale, picture: (_, box) => { if (xml.Child("blipFill") is { } fill) DrawBlip(gfx, owner, fill, box); });
            }
            else if (elem is P.GraphicFrame gf)
                DrawPptxGraphicFrame(gfx, owner, gf, look, offX, offY, scale);
            else if (elem is P.ConnectionShape)
                look.Art.Shape(gfx, XElement.Parse(elem.OuterXml), Place, scale);
            else if (elem is P.Shape shp)
            {
                if (look.Below && Placeholder(shp) is not null) continue;
                var slide = owner as SlidePart;
                (List<XElement> styles, XElement? body) = look.Of(slide, shp);
                DW.Transform2D? inherited = shp.ShapeProperties?.Transform2D ?? InheritedShape(slide, shp, 0)?.ShapeProperties?.Transform2D ?? InheritedShape(slide, shp, 1)?.ShapeProperties?.Transform2D;
                XElement placed = inherited is not null ? XElement.Parse(inherited.OuterXml) : new XElement("xfrm", new XElement("off", new XAttribute("x", 457200), new XAttribute("y", 457200)), new XElement("ext", new XAttribute("cx", 7315200), new XAttribute("cy", 609600)));
                look.Art.Shape(gfx, XElement.Parse(shp.OuterXml), Place, scale, placed, styles, body, (fill, box) => DrawBlip(gfx, owner, fill, box));
            }
            else if (elem is P.GroupShape group)
            {
                // Children are placed in the group's own coordinates (chOff/chExt), mapped onto its frame (off/ext).
                DW.TransformGroup? g = group.GroupShapeProperties?.TransformGroup;
                double k = g?.Extents?.Cx?.Value is long ext && g.ChildExtents?.Cx?.Value is long chExt && ext > 0 && chExt > 0 ? (double)ext / chExt : 1.0;
                double dx = ((g?.Offset?.X?.Value ?? 0L) - (g?.ChildOffset?.X?.Value ?? 0L) * k) / 12700.0 * scale;
                double dy = ((g?.Offset?.Y?.Value ?? 0L) - (g?.ChildOffset?.Y?.Value ?? 0L) * k) / 12700.0 * scale;
                DrawPptxTree(gfx, owner, group, look, offX + dx, offY + dy, scale * k);
            }
        }
    }

    /// <summary>The same place on the layout (0) or on the master (1): a title or body usually takes its position and its look from there.</summary>
    private static P.Shape? InheritedShape(SlidePart? slidePart, P.Shape shp, int level)
    {
        P.PlaceholderShape? ph = Placeholder(shp);
        if (ph is null || slidePart is null) return null;
        P.PlaceholderValues type = ph.Type?.Value ?? P.PlaceholderValues.Body;
        bool title = type == P.PlaceholderValues.Title || type == P.PlaceholderValues.CenteredTitle;

        P.Shape? Find(P.CommonSlideData? data, bool byIndex) => data?.ShapeTree?.Elements<P.Shape>().FirstOrDefault(s =>
        {
            P.PlaceholderShape? other = Placeholder(s);
            if (other is null) return false;
            P.PlaceholderValues its = other.Type?.Value ?? P.PlaceholderValues.Body;
            return byIndex ? ph.Index is not null && other.Index?.Value == ph.Index.Value : its == type || title && (its == P.PlaceholderValues.Title || its == P.PlaceholderValues.CenteredTitle) || level == 1 && type == P.PlaceholderValues.SubTitle && its == P.PlaceholderValues.Body;
        });

        if (level == 1) return Find(slidePart.SlideLayoutPart?.SlideMasterPart?.SlideMaster?.CommonSlideData, byIndex: false);
        P.CommonSlideData? layout = slidePart.SlideLayoutPart?.SlideLayout?.CommonSlideData;
        return Find(layout, byIndex: true) ?? Find(layout, byIndex: false);
    }

    private static void DrawPptxGraphicFrame(XGraphics gfx, OpenXmlPart owner, P.GraphicFrame gf, SlideLook look, double offX, double offY, double scale)
    {
        DW.Table? tbl = gf.Graphic?.GraphicData?.GetFirstChild<DW.Table>();
        P.Transform? xfrm = gf.Transform;
        if (tbl is null)
        {
            if (Framed(owner, gf, look.Art) is { Draw: { } draw })
                draw(gfx, new XRect(offX + (xfrm?.Offset?.X?.Value ?? 0L) / 12700.0 * scale, offY + (xfrm?.Offset?.Y?.Value ?? 0L) / 12700.0 * scale, Math.Max(24, (xfrm?.Extents?.Cx?.Value ?? 0L) / 12700.0 * scale), Math.Max(24, (xfrm?.Extents?.Cy?.Value ?? 0L) / 12700.0 * scale)), scale);
            return;
        }
        if (xfrm?.Offset is null || xfrm.Extents is null) return;

        double tx = offX + (xfrm.Offset.X?.Value ?? 0L) / 12700.0 * scale;
        double ty = offY + (xfrm.Offset.Y?.Value ?? 0L) / 12700.0 * scale;
        double tw = Math.Max(24.0, (xfrm.Extents.Cx?.Value ?? 0L) / 12700.0 * scale);

        double[] colWs = tbl.TableGrid?.Elements<DW.GridColumn>().Select(c => Math.Max(12.0, (c.Width?.Value ?? 914400L) / 12700.0 * scale)).ToArray() ?? [];
        var rows = tbl.Elements<DW.TableRow>().ToList();
        if (rows.Count == 0) return;
        if (colWs.Length == 0)
        {
            int cc = Math.Max(1, rows[0].Elements<DW.TableCell>().Count());
            colWs = Enumerable.Repeat(tw / cc, cc).ToArray();
        }
        double colSum = Math.Max(1.0, colWs.Sum());
        double wScale = tw / colSum;
        for (int i = 0; i < colWs.Length; i++) colWs[i] *= wScale;

        double[] colXs = new double[colWs.Length + 1];
        colXs[0] = tx;
        for (int i = 0; i < colWs.Length; i++) colXs[i + 1] = colXs[i] + colWs[i];

        double curY = ty;
        var borderPen = new XPen(XColor.FromArgb(148, 163, 184), Math.Max(0.4, 0.6 * scale));

        for (int r = 0; r < rows.Count; r++)
        {
            double rowH = Math.Max(14.0, (rows[r].Height?.Value ?? 254000L) / 12700.0 * scale);
            var cells = rows[r].Elements<DW.TableCell>().ToList();
            var drawn = new List<(string Text, XFont Font, XBrush Brush, double X, double Width, double Pt, List<string> Lines, XColor? Fill)>();
            for (int c = 0; c < Math.Min(cells.Count, colWs.Length); c++)
            {
                DW.TableCell cell = cells[c];
                if (cell.HorizontalMerge?.Value == true || cell.VerticalMerge?.Value == true) continue;
                int spanC = Math.Clamp(cell.GridSpan?.Value ?? 1, 1, colWs.Length - c);
                double cx = colXs[c];
                double cw = colXs[c + spanC] - colXs[c];

                bool darkBg = false;
                XColor? fill = null;
                if (cell.TableCellProperties?.GetFirstChild<DW.SolidFill>()?.RgbColorModelHex?.Val?.Value is string cHex && TryParseHexColor(cHex, out XColor cCol))
                {
                    fill = cCol;
                    darkBg = (cCol.R * 299 + cCol.G * 587 + cCol.B * 114) / 1000 < 130;
                }

                string cellText = string.Join("\n", cell.TextBody?.Elements<DW.Paragraph>().Select(p => p.InnerText) ?? []).Trim();
                DW.Run? firstRun = cell.TextBody?.Descendants<DW.Run>().FirstOrDefault();
                double pt = Math.Clamp(((firstRun?.RunProperties?.FontSize?.Value ?? 1000) / 100.0) * scale, 6.0, 24.0);
                bool bold = firstRun?.RunProperties?.Bold?.Value == true || r == 0;
                XColor fg = darkBg ? XColors.White : XColor.FromArgb(20, 24, 32);
                if (firstRun?.RunProperties?.GetFirstChild<DW.SolidFill>()?.RgbColorModelHex?.Val?.Value is string fHex && TryParseHexColor(fHex, out XColor fc))
                    fg = fc;

                var f = new XFont(PdfOperations.ContainsIndic(cellText) ? "Nirmala UI" : "Segoe UI", pt, bold ? XFontStyleEx.Bold : XFontStyleEx.Regular);
                List<string> lines = cellText.Length == 0 ? [] : VectorFlowWriter.WrapLines(gfx, cellText, f, Math.Max(8.0, cw - 6.0));
                if (lines.Count > 1) rowH = Math.Max(rowH, lines.Count * pt * 1.22 + pt * 0.5);
                drawn.Add((cellText, f, new XSolidBrush(fg), cx, cw, pt, lines, fill));
            }
            foreach (var cell in drawn)
            {
                if (cell.Fill is XColor bg) gfx.DrawRectangle(new XSolidBrush(bg), cell.X, curY, cell.Width, rowH);
                gfx.DrawRectangle(borderPen, cell.X, curY, cell.Width, rowH);
                // A single line sits in the middle of the row; longer text starts at the top.
                double textY = curY + (cell.Lines.Count > 1 ? cell.Pt * 0.95 : Math.Max(cell.Pt * 0.9, (rowH - cell.Pt) * 0.5 + cell.Pt * 0.78));
                foreach (string wl in cell.Lines)
                {
                    gfx.DrawText(wl, cell.Font, cell.Brush, new XPoint(cell.X + 3.0, textY));
                    textY += cell.Pt * 1.22;
                }
            }
            curY += rowH;
        }
    }

    private static bool TryParseHexColor(string? hex, out XColor color)
    {
        color = XColors.Black;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string h = hex.Trim().TrimStart('#');
        if (h.Length != 6) return false;
        if (byte.TryParse(h[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(h[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(h[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            color = XColor.FromArgb(r, g, b);
            return true;
        }
        return false;
    }

    public static byte[] ConvertMarkdownToPdf(string markdown, string title, OfficePdfOrientation orientation = OfficePdfOrientation.Auto)
    {
        using var pdf = CreatePdfDoc(title);
        using var writer = new VectorFlowWriter(pdf, PageLayout.A4(orientation == OfficePdfOrientation.LandscapeA4));
        string[] lines = (markdown ?? string.Empty).Replace("\r\n", "\n").Split('\n');

        int i = 0;
        bool inCode = false;
        while (i < lines.Length)
        {
            string raw = lines[i];
            string trimmed = raw.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                writer.AddVerticalGap(4);
                i++;
                continue;
            }
            if (inCode)
            {
                writer.DrawWrappedParagraph(raw, 9.2, bold: false, monospace: true);
                i++;
                continue;
            }
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                writer.AddVerticalGap(6);
                i++;
                continue;
            }
            if (Regex.IsMatch(trimmed, @"^([-*_])\1{2,}$"))
            {
                writer.AddVerticalGap(8);
                i++;
                continue;
            }
            if (trimmed.StartsWith('|') && trimmed.EndsWith('|'))
            {
                var tableRows = new List<List<string>>();
                int headerEnd = i + 1;
                while (i < lines.Length && lines[i].Trim().StartsWith('|'))
                {
                    string rowLine = lines[i].Trim().Trim('|');
                    i++;
                    // Only the line under the header is a separator; a later row of dashes is data ("nil").
                    if (i - 1 == headerEnd && rowLine.Contains('-') && Regex.IsMatch(rowLine, @"^[\s\|\-:]+$")) continue;
                    tableRows.Add(rowLine.Split('|').Select(s => StripMarkdownInline(s.Trim())).ToList());
                }
                if (tableRows.Count > 0)
                    writer.DrawTable(tableRows, firstRowHeader: true, rightAlignNumbers: true);
                continue;
            }

            Match hm = Regex.Match(trimmed, @"^(#{1,4})\s+(.+)$");
            if (hm.Success)
            {
                int lvl = hm.Groups[1].Length;
                double sz = lvl == 1 ? 18.0 : lvl == 2 ? 14.5 : lvl == 3 ? 12.0 : 11.0;
                writer.DrawStyledRunsParagraph(ParseMarkdownInlineRuns(hm.Groups[2].Value, forceBold: true), sz, isHeading: true);
                i++;
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                writer.DrawStyledRunsParagraph(ParseMarkdownInlineRuns("│ " + trimmed[2..].Trim(), forceItalic: true), 10.2, isHeading: false);
                i++;
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal) || trimmed.StartsWith("+ ", StringComparison.Ordinal))
            {
                writer.DrawStyledRunsParagraph(ParseMarkdownInlineRuns("• " + trimmed[2..].Trim()), 10.5, isHeading: false);
                i++;
                continue;
            }

            writer.DrawStyledRunsParagraph(ParseMarkdownInlineRuns(trimmed), 10.5, isHeading: false);
            i++;
        }

        writer.EnsureAtLeastOnePage();
        return SavePdfBytes(pdf);
    }

    internal static List<InlineStyledRun> ParseMarkdownInlineRuns(string line, bool forceBold = false, bool forceItalic = false)
    {
        string cleaned = Regex.Replace(line ?? string.Empty, @"\[([^\]]+)\]\([^)]+\)", "$1");
        var runs = new List<InlineStyledRun>();
        var rx = new Regex(@"(\*\*\*(.+?)\*\*\*|\*\*(.+?)\*\*|(?<!\w)__(.+?)__(?!\w)|\*(.+?)\*|(?<!\w)_([^_\s][^_]*?)_(?!\w)|`([^`]+)`)", RegexOptions.CultureInvariant);
        int pos = 0;
        foreach (Match m in rx.Matches(cleaned))
        {
            if (m.Index > pos)
                runs.Add(new InlineStyledRun(cleaned[pos..m.Index], forceBold, forceItalic));
            if (m.Groups[2].Success)
                runs.Add(new InlineStyledRun(m.Groups[2].Value, true, true));
            else if (m.Groups[3].Success)
                runs.Add(new InlineStyledRun(m.Groups[3].Value, true, forceItalic));
            else if (m.Groups[4].Success)
                runs.Add(new InlineStyledRun(m.Groups[4].Value, true, forceItalic));
            else if (m.Groups[5].Success)
                runs.Add(new InlineStyledRun(m.Groups[5].Value, forceBold, true));
            else if (m.Groups[6].Success)
                runs.Add(new InlineStyledRun(m.Groups[6].Value, forceBold, true));
            else if (m.Groups[7].Success)
                runs.Add(new InlineStyledRun(m.Groups[7].Value, forceBold, forceItalic));
            pos = m.Index + m.Length;
        }
        if (pos < cleaned.Length)
            runs.Add(new InlineStyledRun(cleaned[pos..], forceBold, forceItalic));
        return runs;
    }

    public static byte[] ConvertCsvToPdf(string csvText, string title, OfficePdfOrientation orientation = OfficePdfOrientation.Auto)
    {
        List<List<string>> rows = ParseCsvRows(csvText ?? string.Empty);
        int maxCols = rows.Count > 0 ? rows.Max(r => r.Count) : 0;
        foreach (var r in rows)
            while (r.Count < maxCols) r.Add(string.Empty);

        using var pdf = CreatePdfDoc(title);
        bool landscape = orientation == OfficePdfOrientation.LandscapeA4 || (orientation == OfficePdfOrientation.Auto && maxCols >= 6);
        using var writer = new VectorFlowWriter(pdf, PageLayout.A4(landscape));
        writer.DrawWrappedParagraph(title, 13.5, bold: true, isHeading: true);
        if (rows.Count > 0) writer.DrawTable(rows, firstRowHeader: true, rightAlignNumbers: true);
        writer.EnsureAtLeastOnePage();
        return SavePdfBytes(pdf);
    }

    public static byte[] ConvertPlainTextToPdf(string text, string title, OfficePdfOrientation orientation = OfficePdfOrientation.Auto)
    {
        using var pdf = CreatePdfDoc(title);
        using var writer = new VectorFlowWriter(pdf, PageLayout.A4(orientation == OfficePdfOrientation.LandscapeA4));
        foreach (string line in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) writer.AddVerticalGap(6);
            else writer.DrawWrappedParagraph(line, 10.0, bold: false, monospace: true);
        }
        writer.EnsureAtLeastOnePage();
        return SavePdfBytes(pdf);
    }

    internal static IReadOnlyList<string> BuildEdgeHeadlessArgs(string tmpPdfPath, string fileUri, string tempProfileDir) =>
    [
        "--headless=new",
        "--disable-gpu",
        "--no-pdf-header-footer",
        "--disable-extensions",
        "--disable-background-networking",
        "--host-resolver-rules=MAP * ~NOTFOUND",
        $"--user-data-dir={tempProfileDir}",
        $"--print-to-pdf={tmpPdfPath}",
        fileUri
    ];

    /// <summary>
    /// The page with a policy in front of everything else that forbids scripts, frames and everything from the internet. Edge's own switch
    /// for scripts also stops its printing. Pictures and styles beside the original file are still found.
    /// </summary>
    internal static string WithoutScripts(string html, string originalPath)
    {
        string folder = new Uri(Path.GetFullPath(originalPath)).AbsoluteUri;
        // Only a document type right at the start may come first. Skipping comments as well could be tricked into skipping a script.
        int at = Regex.Match(html, @"^\s*<!doctype[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Length;
        return html.Insert(at, "<meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src file: data:; style-src 'unsafe-inline' file:; font-src file: data:\">"
            + $"<base href=\"{WebUtility.HtmlEncode(folder)}\">");
    }

    public static byte[] ConvertHtmlFileToPdf(string htmlPath, string title, OfficePdfOrientation orientation, bool preferLocalEdge)
    {
        // Fast local Edge Headless offline print-to-PDF (blocks outbound DNS/network & JS, isolated temp profile).
        // Edge takes the paper from the page's own CSS, so a chosen orientation needs the converter below.
        if (preferLocalEdge && orientation == OfficePdfOrientation.Auto && TryFindLocalEdgeExe() is string edgeExe)
        {
            string tmpPdf = Path.Combine(Path.GetTempPath(), $"korakagaz_html_{Guid.NewGuid():N}.pdf");
            string tmpProfile = Path.Combine(Path.GetTempPath(), $"korakagaz_edge_prof_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tmpProfile);
                string safeCopy = Path.Combine(tmpProfile, "page.html");
                File.WriteAllText(safeCopy, WithoutScripts(MultiFormatRedactor.DecodeTextDetectEncoding(File.ReadAllBytes(htmlPath), out _), htmlPath), new UTF8Encoding(true));
                string fileUri = new Uri(safeCopy).AbsoluteUri;
                var psi = new ProcessStartInfo
                {
                    FileName = edgeExe,
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                foreach (string arg in BuildEdgeHeadlessArgs(tmpPdf, fileUri, tmpProfile))
                    psi.ArgumentList.Add(arg);

                using Process? proc = Process.Start(psi);
                if (proc is not null)
                {
                    if (!proc.WaitForExit(45000))
                    {
                        try { proc.Kill(entireProcessTree: true); } catch (Exception) { /* Best-effort resource teardown */ }
                        AppLogger.Warn("OfficeToPdf", "Local Edge HTML-to-PDF timed out after 45s and was terminated");
                    }
                    else if (File.Exists(tmpPdf) && new FileInfo(tmpPdf).Length > 200)
                    {
                        return File.ReadAllBytes(tmpPdf);
                    }
                    else AppLogger.Warn("OfficeToPdf", $"Local Edge wrote no PDF (exit code {proc.ExitCode}); using the built-in HTML converter");
                }
            }
            catch (Exception ex) { AppLogger.Warn("OfficeToPdf", "Local Edge HTML-to-PDF fallback to pure C#", ex.Message); }
            finally
            {
                SafeFile.TryDelete(tmpPdf, "OfficeToPdf");
                try { if (Directory.Exists(tmpProfile)) Directory.Delete(tmpProfile, recursive: true); } catch (Exception) { /* Best-effort temp file cleanup */ }
            }
        }

        // Pure-C# offline fallback for HTML (works on any Windows machine even without Edge)
        return ConvertHtmlStringToPdf(MultiFormatRedactor.DecodeTextDetectEncoding(File.ReadAllBytes(htmlPath), out _), title, orientation);
    }

    public static byte[] ConvertHtmlStringToPdf(string html, string title, OfficePdfOrientation orientation = OfficePdfOrientation.Auto)
    {
        string clean = Regex.Replace(html ?? string.Empty, @"<(script|style)[^>]*>[\s\S]*?</\1>", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        clean = Regex.Replace(clean, @"<(head|title)(\s[^>]*)?>[\s\S]*?</\1>", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // One table row per line, closed on both sides, so that it is drawn as a table. Tags inside its cells are dropped.
        clean = Regex.Replace(clean, @"<tr(?=[\s/>])[^>]*>([\s\S]*?)</tr>", m =>
        {
            string cells = Regex.Replace(m.Groups[1].Value, @"<(?:p|div|br)(?=[\s/>])[^>]*>|\s+", " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            cells = Regex.Replace(cells, @"\s*<t[dh](?=[\s/>])[^>]*>", " | ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return "\n" + Regex.Replace(cells, @"<[^>]+>", "").Trim() + " |";
        }, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        clean = Regex.Replace(clean, @"<(b|strong|i|em)(?:\s[^>]*)?>([^<*\r\n]*[^<*\s][^<*\r\n]*)</\1>",
            m => m.Groups[1].Value.ToLowerInvariant() is "b" or "strong" ? $"**{m.Groups[2].Value}**" : $"*{m.Groups[2].Value}*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        clean = Regex.Replace(clean, @"<(h[1-3])[^>]*>([\s\S]*?)</\1>", "\n## $2\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        clean = Regex.Replace(clean, @"<li[^>]*>([\s\S]*?)</li>", "\n- $1", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        clean = Regex.Replace(clean, @"<(?:p|div|br|tr)[^>]*/?>", "\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        clean = Regex.Replace(clean, @"<t[dh](?=[\s/>])[^>]*>", " | ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        clean = Regex.Replace(clean, @"<[^>]+>", "");
        clean = WebUtility.HtmlDecode(clean);
        return ConvertMarkdownToPdf(clean, title, orientation);
    }

    internal static string? TryFindLocalEdgeExe()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string StripMarkdownInline(string s)
    {
        s = Regex.Replace(s, @"\*\*(.+?)\*\*", "$1");
        s = Regex.Replace(s, @"__(.+?)__", "$1");
        s = Regex.Replace(s, @"`([^`]+)`", "$1");
        s = Regex.Replace(s, @"\[([^\]]+)\]\([^)]+\)", "$1");
        return s;
    }

    internal static List<List<string>> ParseCsvRows(string csvText)
    {
        var rows = new List<List<string>>();
        var curRow = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;
        string s = csvText.Replace("\r\n", "\n").Replace('\r', '\n');

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < s.Length && s[i + 1] == '"') { sb.Append('"'); i++; }
                else inQuotes = !inQuotes;
            }
            else if (c == ',' && !inQuotes)
            {
                curRow.Add(sb.ToString().Trim());
                sb.Clear();
            }
            else if (c == '\n' && !inQuotes)
            {
                curRow.Add(sb.ToString().Trim());
                sb.Clear();
                if (curRow.Any(cell => cell.Length > 0))
                    rows.Add(curRow);
                curRow = [];
            }
            else
            {
                sb.Append(c == '\n' ? ' ' : c);
            }
        }
        curRow.Add(sb.ToString().Trim());
        if (curRow.Any(cell => cell.Length > 0))
            rows.Add(curRow);
        return rows;
    }

    private static int ParseExcelColIndex(string? cellRef)
    {
        if (string.IsNullOrEmpty(cellRef)) return -1;
        int col = 0;
        bool any = false;
        foreach (char ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z') { col = col * 26 + (ch - 'A' + 1); any = true; }
            else if (ch is >= 'a' and <= 'z') { col = col * 26 + (ch - 'a' + 1); any = true; }
            else break;
        }
        return any ? col - 1 : -1;
    }

    internal sealed record InlineStyledRun(string Text, bool Bold, bool Italic, bool Underline = false, XColor? Color = null);
    private sealed record MergedTableCell(string Text, int ColSpan, bool IsVerticalContinuation, IReadOnlyList<InlineStyledRun> Runs, XColor? Fill = null);

    /// <summary>The colour itself, or black or white when it could not be seen on this background. A background we do not draw must not hide text.</summary>
    private static XColor Readable(XColor ink, XColor paper)
    {
        static double Light(XColor c)
        {
            static double Part(byte v) => v / 255.0 is var x && x <= 0.04045 ? x / 12.92 : Math.Pow((v / 255.0 + 0.055) / 1.055, 2.4);
            return 0.2126 * Part(c.R) + 0.7152 * Part(c.G) + 0.0722 * Part(c.B);
        }
        double a = Light(ink), b = Light(paper);
        if ((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05) >= 1.6) return ink;
        return b < 0.18 ? XColors.White : XColor.FromArgb(22, 26, 34);
    }
    private sealed record Segment(string Text, XFont Font, double Width, bool Underline, XColor? Color);
    private readonly record struct CellArea(int FirstCol, int LastCol, uint FirstRow, uint LastRow);

    /// <summary>Paper and margins in points.</summary>
    private sealed record PageLayout(double Width, double Height, double Left = 42, double Top = 42, double Right = 42, double Bottom = 42)
    {
        /// <summary>How far header and footer are from the paper's edge.</summary>
        public double HeaderAt { get; init; } = 36;
        public double FooterAt { get; init; } = 36;
        /// <summary>A negative margin in Word: the text stays where it is, also under a tall header or footer.</summary>
        public bool FixedTop { get; init; }
        public bool FixedBottom { get; init; }
        public static PageLayout A4(bool landscape) => landscape ? new(841.89, 595.28) : new(595.28, 841.89);
    }

    /// <summary>Cell style index to number format code, for the styles that show a number other than as typed.</summary>
    private static Dictionary<uint, string> BuildExcelStyleFormats(Ss.Stylesheet? styles)
    {
        var byStyle = new Dictionary<uint, string>();
        if (styles?.CellFormats is null) return byStyle;
        var customFormats = new Dictionary<uint, string>();
        if (styles.NumberingFormats is not null)
        {
            foreach (Ss.NumberingFormat nf in styles.NumberingFormats.Elements<Ss.NumberingFormat>())
                if (nf.NumberFormatId is not null && nf.FormatCode?.Value is string code)
                    customFormats[nf.NumberFormatId.Value] = code;
        }
        uint idx = 0;
        foreach (Ss.CellFormat cf in styles.CellFormats.Elements<Ss.CellFormat>())
        {
            uint numFmtId = cf.NumberFormatId?.Value ?? 0;
            // Excel does not write out its built-in formats; 14 and 22 follow the Windows short date.
            string? code = customFormats.TryGetValue(numFmtId, out string? custom) ? custom : numFmtId switch
            {
                1 => "0", 2 => "0.00", 3 => "#,##0", 4 => "#,##0.00", 9 => "0%", 10 => "0.00%",
                14 => ShortDate, 15 => "d-mmm-yy", 16 => "d-mmm", 17 => "mmm-yy", 18 => "h:mm AM/PM", 19 => "h:mm:ss AM/PM",
                20 => "h:mm", 21 => "h:mm:ss", 22 => ShortDate + " h:mm", 45 => "mm:ss",
                37 or 38 or 41 => "#,##0;(#,##0)", 39 or 40 or 43 => "#,##0.00;(#,##0.00)",
                _ => null
            };
            if (code is not null) byStyle[idx] = code;
            idx++;
        }
        return byStyle;
    }

    internal const string ShortDate = "<short date>";

    /// <summary>A number as Excel shows it under the format code, or null for a kind not covered here (scientific, fraction, text).</summary>
    internal static string? FormatExcelNumber(double value, string code, bool date1904 = false)
    {
        if (code.Equals("General", StringComparison.OrdinalIgnoreCase) || !double.IsFinite(value)) return null;
        List<string> sections = [.. Regex.Matches(code + ";", @"((?:""[^""]*""|\\.|\[[^\]]*\]|[^;""\\\[])*);").Select(m => m.Groups[1].Value)];
        if (sections.Count == 0) return null;
        string bare = Regex.Replace(sections[0], @"""[^""]*""|\\.|_.|\*.|\[[^\]]*\]", "");
        // General with text around it: keep the number as it is rather than print the word.
        if (Regex.IsMatch(Regex.Replace(code, @"""[^""]*""|\\.", ""), "General", RegexOptions.IgnoreCase)) return null;
        if (code.StartsWith(ShortDate, StringComparison.Ordinal) || Regex.IsMatch(bare, "[ydhs]", RegexOptions.IgnoreCase) || Regex.IsMatch(sections[0], @"\[(h+|m+|s+)\]", RegexOptions.IgnoreCase)
            || (bare.Contains('m', StringComparison.OrdinalIgnoreCase) && bare.IndexOfAny(['0', '#']) < 0))
        {
            // A workbook in the 1904 date system (old Mac files) counts its days from 1462 days later.
            double serial = date1904 ? value + 1462 : value;
            return value >= 0 && serial <= 2958465 ? FormatExcelDate(serial, sections[0], value) : null;
        }

        // Which section: by its condition ([>=100000]) where there are any, else positive; negative; zero.
        static Match Condition(string s) => Regex.Match(s, @"\[(<=|>=|<>|<|>|=)(-?\d+(?:\.\d+)?)\]");
        string section;
        bool minus = value < 0;
        if (sections.Any(s => Condition(s).Success))
        {
            string? match = sections.FirstOrDefault(s =>
            {
                Match c = Condition(s);
                if (!c.Success) return false;
                double limit = double.Parse(c.Groups[2].Value, CultureInfo.InvariantCulture);
                return c.Groups[1].Value switch { "<" => value < limit, "<=" => value <= limit, ">" => value > limit, ">=" => value >= limit, "=" => value == limit, _ => value != limit };
            }) ?? sections.FirstOrDefault(s => !Condition(s).Success);
            if (match is null) return null;
            section = match;
        }
        else if (value < 0 && sections.Count >= 2) { section = sections[1]; minus = false; }
        else if (value == 0 && sections.Count >= 3) section = sections[2];
        else section = sections[0];

        // Tokens: digit places (0 # ?), the point, grouping commas, and literal text.
        var tokens = new List<(char Kind, string Text)>();
        int percents = 0;
        for (int i = 0; i < section.Length; i++)
        {
            char c = section[i];
            if (c == '"')
            {
                int end = section.IndexOf('"', i + 1);
                if (end < 0) return null;
                tokens.Add(('t', section[(i + 1)..end]));
                i = end;
            }
            else if (c == '\\' && i + 1 < section.Length) tokens.Add(('t', section[++i].ToString()));
            else if (c == '_' && i + 1 < section.Length) { tokens.Add(('t', " ")); i++; }
            else if (c == '*' && i + 1 < section.Length) i++;
            else if (c == '[')
            {
                int end = section.IndexOf(']', i + 1);
                if (end < 0) return null;
                string inner = section[(i + 1)..end];
                if (inner.StartsWith('$')) tokens.Add(('t', inner[1..].Split('-')[0]));
                i = end;
            }
            else if (c is '0' or '#' or '?' or '.' or ',') tokens.Add((c, c.ToString()));
            else if (c is '@' or '/' || (c is 'E' or 'e' && i + 1 < section.Length && section[i + 1] is '+' or '-')) return null;
            else
            {
                if (c == '%') percents++;
                tokens.Add(('t', c.ToString()));
            }
        }

        static bool IsPlace((char Kind, string Text) t) => t.Kind is '0' or '#' or '?';
        int first = tokens.FindIndex(IsPlace), last = tokens.FindLastIndex(IsPlace);
        if (first < 0) return (minus ? "-" : "") + string.Concat(tokens.Select(t => t.Text));

        // Commas straight after the last digit place divide by a thousand each.
        int scaling = 0;
        while (last + 1 < tokens.Count && tokens[last + 1].Kind == ',') { tokens.RemoveAt(last + 1); scaling++; }
        int point = tokens.FindIndex(t => t.Kind == '.');
        int intEnd = point < 0 ? tokens.Count : point;
        bool grouping = tokens.Skip(first).Take(Math.Max(0, intEnd - first)).Any(t => t.Kind == ',');
        List<(char Kind, string Text)> fraction = point < 0 ? [] : tokens.Skip(point + 1).ToList();
        int places = fraction.Count(IsPlace);
        double scaled = Math.Abs(value) * Math.Pow(100, percents) / Math.Pow(1000, scaling);
        if (scaled >= 1e15 || places > 15) return null;
        string[] digits = Math.Round((decimal)scaled, places, MidpointRounding.AwayFromZero).ToString("F" + places, CultureInfo.InvariantCulture).Split('.');
        string whole = digits[0] == "0" ? "" : digits[0];

        var intTokens = tokens.Take(intEnd).Where(t => t.Kind != ',').ToList();
        int firstPlace = intTokens.FindIndex(IsPlace), lastPlace = intTokens.FindLastIndex(IsPlace);
        var result = new StringBuilder();
        if (firstPlace < 0) result.Append(string.Concat(intTokens.Select(t => t.Text))).Append(whole);
        else if (grouping)
        {
            int zeros = intTokens.Count(t => t.Kind == '0');
            whole = whole.PadLeft(zeros, '0');
            // Excel groups as Windows is set (lakh and crore in India), or as the format's own Indian locale says.
            bool lakh = CultureInfo.CurrentCulture.NumberFormat.NumberGroupSizes is [3, 2, ..] || Regex.IsMatch(code, @"-[0-9A-Fa-f]*(4009|439)\]");
            var grouped = new StringBuilder(whole);
            for (int at = whole.Length - 3; at > 0; at -= lakh ? 2 : 3) grouped.Insert(at, ',');
            result.Append(string.Concat(intTokens.Take(firstPlace).Select(t => t.Text))).Append(grouped)
                  .Append(string.Concat(intTokens.Skip(lastPlace + 1).Select(t => t.Text)));
        }
        else
        {
            // Fill the places from the right; a literal between places (12\,345) shows only while digits remain to its left.
            int next = whole.Length - 1;
            for (int i = intTokens.Count - 1; i >= 0; i--)
            {
                var t = intTokens[i];
                if (IsPlace(t))
                {
                    if (next >= 0) result.Insert(0, whole[next--]);
                    else if (t.Kind != '#') result.Insert(0, t.Kind == '0' ? '0' : ' ');
                    if (i == firstPlace && next >= 0) { result.Insert(0, whole[..(next + 1)]); next = -1; }
                }
                else if (i < firstPlace || i > lastPlace || next >= 0 || intTokens.Take(i).Any(x => x.Kind == '0')) result.Insert(0, t.Text);
            }
        }

        if (point >= 0)
        {
            string decimals = digits.Length > 1 ? digits[1] : "";
            int keep = decimals.Length, place = places;
            for (int i = fraction.Count - 1; i >= 0; i--)
                if (IsPlace(fraction[i]))
                {
                    if (fraction[i].Kind != '#' || place != keep || keep == 0 || decimals[keep - 1] != '0') break;
                    keep--; place--;
                }
            result.Append('.');
            int used = 0;
            foreach (var t in fraction)
                if (!IsPlace(t)) result.Append(t.Text);
                else if (used < keep) result.Append(decimals[used++]);
        }
        return (minus ? "-" : "") + result;
    }

    /// <param name="length">The value itself, for a format that counts on over 24 hours ([h]:mm); a date system has no part in that.</param>
    private static string FormatExcelDate(double serial, string section, double length)
    {
        // Excel rounds to the second, or to the part of it that is shown
        int places = Math.Min(3, Regex.Match(Regex.Replace(section, @"""[^""]*""|\\.", ""), @"(?<=[sS]\]?)\.(0+)").Groups[1].Length);
        double seconds = Math.Round(serial * 86400, places, MidpointRounding.AwayFromZero), lasts = Math.Round(length * 86400, places, MidpointRounding.AwayFromZero);
        double day = Math.Floor(seconds / 86400);
        // Excel counts a 29 February 1900 that never was, so its first two months lie a day later; day 0 is a time without a date
        DateTime date = DateTime.FromOADate(day < 60 ? Math.Max(1, day) + 1 : day).AddMilliseconds(Math.Round((seconds - day * 86400) * 1000));
        if (section == ShortDate) return WindowsDateTime.FormatDate(date);
        if (section.StartsWith(ShortDate, StringComparison.Ordinal))
            return WindowsDateTime.FormatDate(date) + " " + date.ToString("H:mm", CultureInfo.InvariantCulture);

        // Month and day names in English where the format says so, else in the Windows language.
        CultureInfo names = Regex.IsMatch(section, @"-[0-9A-Fa-f]*(409|809|4009)\]") ? CultureInfo.InvariantCulture : CultureInfo.CurrentCulture;
        bool twelveHour = Regex.IsMatch(section, "AM/PM|A/P", RegexOptions.IgnoreCase);
        List<string> parts = [.. Regex.Matches(section, @"""[^""]*""|\\.|_.|\*.|\[[^\]]*\]|AM/PM|A/P|y+|m+|d+|h+|s+|\.0+|.", RegexOptions.IgnoreCase).Select(m => m.Value)];
        static bool Is(string part, char letter) => char.ToLowerInvariant(part[0]) == letter;
        static string Bare(string part) => part is ['[', 'h' or 'H' or 's' or 'S', ..] ? part[1..] : part;
        var result = new StringBuilder();
        for (int i = 0; i < parts.Count; i++)
        {
            string p = parts[i];
            int n = p.Length;
            if (p[0] == '"') result.Append(p.Trim('"'));
            else if (p[0] == '\\') result.Append(p[1..]);
            else if (p[0] == '_') result.Append(' ');
            else if (Regex.Match(p, @"^\[(h+|m+|s+)\]$", RegexOptions.IgnoreCase) is { Success: true } all)
                result.Append(Math.Floor(lasts / (char.ToLowerInvariant(p[1]) switch { 'h' => 3600, 'm' => 60, _ => 1 })).ToString(new string('0', all.Groups[1].Length), CultureInfo.InvariantCulture));
            else if (p[0] is '*' or '[') continue;
            else if (p[0] == '.' && n > 1) result.Append((lasts - Math.Floor(lasts)).ToString("." + new string('0', Math.Min(3, n - 1)), CultureInfo.InvariantCulture));
            else if (p.Equals("AM/PM", StringComparison.OrdinalIgnoreCase)) result.Append(date.Hour < 12 ? "AM" : "PM");
            else if (p.Equals("A/P", StringComparison.OrdinalIgnoreCase)) result.Append(date.Hour < 12 ? "A" : "P");
            else if (Is(p, 'y')) result.Append(date.ToString(n > 2 ? "yyyy" : "yy", CultureInfo.InvariantCulture));
            else if (Is(p, 'd')) result.Append(n >= 3 ? date.ToString(n == 3 ? "ddd" : "dddd", names) : (day < 1 ? 0 : date.Day).ToString(n == 2 ? "00" : "0", CultureInfo.InvariantCulture));
            else if (Is(p, 'h')) result.Append((twelveHour ? (date.Hour + 11) % 12 + 1 : date.Hour).ToString(n >= 2 ? "00" : "0", CultureInfo.InvariantCulture));
            else if (Is(p, 's')) result.Append(date.Second.ToString(n >= 2 ? "00" : "0", CultureInfo.InvariantCulture));
            else if (Is(p, 'm'))
            {
                // "m" means minutes after an hour or before a second, otherwise the month.
                string? before = parts.Take(i).Select(Bare).LastOrDefault(x => Is(x, 'h') || Is(x, 'y') || Is(x, 'd') || Is(x, 's') || Is(x, 'm'));
                string? after = parts.Skip(i + 1).Select(Bare).FirstOrDefault(x => Is(x, 'h') || Is(x, 'y') || Is(x, 'd') || Is(x, 's') || Is(x, 'm'));
                if (n <= 2 && ((before is not null && Is(before, 'h')) || (after is not null && Is(after, 's'))))
                    result.Append(date.Minute.ToString(n == 2 ? "00" : "0", CultureInfo.InvariantCulture));
                else if (n <= 2) result.Append(date.Month.ToString(n == 2 ? "00" : "0", CultureInfo.InvariantCulture));
                else if (n == 4) result.Append(date.ToString("MMMM", names));
                else
                {
                    string month = date.ToString("MMM", names);
                    result.Append(n == 5 ? month[..1] : month);
                }
            }
            else result.Append(p);
        }
        return result.ToString();
    }

    /// <summary>The cell ranges of a print area or print title name, such as 'Sheet one'!$A$1:$D$20 or Sheet1!$1:$2.</summary>
    private static List<CellArea> ReadExcelDefinedAreas(Ss.Workbook workbook, string name, int sheetIndex)
    {
        var areas = new List<CellArea>();
        string? text = workbook.DefinedNames?.Elements<Ss.DefinedName>()
            .FirstOrDefault(n => n.Name?.Value == name && n.LocalSheetId?.Value == sheetIndex)?.Text;
        foreach (Match m in Regex.Matches(text ?? string.Empty, @"!\$?([A-Z]{0,3})\$?(\d*)(?::\$?([A-Z]{0,3})\$?(\d*))?(?=,|$)"))
        {
            string c1 = m.Groups[1].Value, r1 = m.Groups[2].Value;
            if (c1.Length + r1.Length == 0) continue;   // #REF! and the like
            string c2 = m.Groups[3].Success ? m.Groups[3].Value : c1, r2 = m.Groups[4].Success ? m.Groups[4].Value : r1;
            areas.Add(new CellArea(
                c1.Length > 0 ? ParseExcelColIndex(c1) : 0, c2.Length > 0 ? ParseExcelColIndex(c2) : int.MaxValue,
                uint.TryParse(r1, out uint first) ? first : 0, uint.TryParse(r2, out uint lastRow) ? lastRow : uint.MaxValue));
        }
        return areas;
    }

    private static PageLayout ExcelPageLayout(Ss.PageSetup? setup, Ss.PageMargins? margins, bool fitToPage, OfficePdfOrientation orientation, int columns)
    {
        if (orientation != OfficePdfOrientation.Auto)
            return PageLayout.A4(orientation == OfficePdfOrientation.LandscapeA4) with { HeaderAt = 18, FooterAt = 18 };
        PageLayout layout;
        if (setup is null && !fitToPage) layout = PageLayout.A4(columns >= 6);
        else
        {
            (double w, double h) = setup?.PaperSize?.Value switch
            {
                1 => (612.0, 792.0),          // Letter
                3 => (792.0, 1224.0),         // Tabloid
                5 => (612.0, 1008.0),         // Legal
                7 => (522.0, 756.0),          // Executive
                8 => (841.89, 1190.55),       // A3
                11 => (419.53, 595.28),       // A5
                12 => (728.50, 1031.81),      // B4 (JIS)
                13 => (515.91, 728.50),       // B5 (JIS)
                _ => (595.28, 841.89)         // A4, also when the file names no paper
            };
            layout = setup?.Orientation?.Value == Ss.OrientationValues.Landscape ? new PageLayout(h, w) : new PageLayout(w, h);
        }

        // Excel gives margins in inches.
        layout = layout with { HeaderAt = (margins?.Header?.Value ?? 0.3) * 72, FooterAt = (margins?.Footer?.Value ?? 0.3) * 72 };
        if (margins?.Left?.Value is double l && margins.Right?.Value is double r && l >= 0 && r >= 0 && (l + r) * 72 <= layout.Width - 72)
            layout = layout with { Left = l * 72, Right = r * 72 };
        if (margins?.Top?.Value is double t && margins.Bottom?.Value is double below && t >= 0 && below >= 0 && (t + below) * 72 <= layout.Height - 72)
            layout = layout with { Top = t * 72, Bottom = below * 72 };
        return layout;
    }

    private static Dictionary<uint, int> ParseExcelMergedHorizontalSpans(Ss.Worksheet? ws)
    {
        var rowSpans = new Dictionary<uint, int>();
        if (ws is null) return rowSpans;
        foreach (Ss.MergeCell mc in ws.Descendants<Ss.MergeCell>())
        {
            string? r = mc.Reference?.Value;
            if (string.IsNullOrWhiteSpace(r)) continue;
            string[] parts = r.Split(':');
            if (parts.Length != 2) continue;
            int c1 = ParseExcelColIndex(parts[0]), c2 = ParseExcelColIndex(parts[1]);
            Match m1 = Regex.Match(parts[0], @"\d+");
            Match m2 = Regex.Match(parts[1], @"\d+");
            if (c1 >= 0 && c2 > c1 && m1.Success && m2.Success &&
                uint.TryParse(m1.Value, out uint r1) && uint.TryParse(m2.Value, out uint r2) && r1 == r2)
            {
                int span = c2 - c1 + 1;
                if (!rowSpans.TryGetValue(r1, out int prev) || span > prev)
                    rowSpans[r1] = span;
            }
        }
        return rowSpans;
    }

    internal static bool TryEvaluateSimpleExcelFormula(string formula, IReadOnlyDictionary<(int Col, int Row), double> grid, out double result)
    {
        result = 0;
        if (string.IsNullOrWhiteSpace(formula)) return false;
        string expr = formula.Trim().TrimStart('=').Trim();

        static bool TryParseRef(string cellRef, out (int Col, int Row) coord)
        {
            coord = default;
            Match m = Regex.Match(cellRef.Trim().Replace("$", ""), @"^([A-Za-z]{1,3})(\d+)$");
            if (!m.Success) return false;
            int col = ParseExcelColIndex(m.Groups[1].Value + "1");
            if (col < 0 || !int.TryParse(m.Groups[2].Value, out int row) || row <= 0) return false;
            coord = (col, row);
            return true;
        }

        // Aggregate functions: SUM / AVERAGE / MIN / MAX / COUNT over ranges or comma-separated refs
        Match fnM = Regex.Match(expr, @"^(SUM|AVERAGE|AVG|MIN|MAX|COUNT)\s*\(([^()]+)\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (fnM.Success)
        {
            string fn = fnM.Groups[1].Value.ToUpperInvariant();
            var vals = new List<double>();
            foreach (string part in fnM.Groups[2].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string tok = part.Trim();
                if (tok.Contains(':'))
                {
                    string[] ends = tok.Split(':');
                    if (ends.Length == 2 && TryParseRef(ends[0], out var a) && TryParseRef(ends[1], out var b))
                    {
                        int c0 = Math.Min(a.Col, b.Col), c1 = Math.Max(a.Col, b.Col);
                        int r0 = Math.Min(a.Row, b.Row), r1 = Math.Max(a.Row, b.Row);
                        for (int rr = r0; rr <= r1; rr++)
                            for (int cc = c0; cc <= c1; cc++)
                                if (grid.TryGetValue((cc, rr), out double v)) vals.Add(v);
                    }
                }
                else if (TryParseRef(tok, out var single) && grid.TryGetValue(single, out double sv))
                    vals.Add(sv);
                else if (double.TryParse(tok, NumberStyles.Any, CultureInfo.InvariantCulture, out double lit))
                    vals.Add(lit);
            }
            if (vals.Count == 0 && fn != "COUNT") return false;
            result = fn switch
            {
                "SUM" => vals.Sum(),
                "AVERAGE" or "AVG" => vals.Average(),
                "MIN" => vals.Min(),
                "MAX" => vals.Max(),
                "COUNT" => vals.Count,
                _ => 0
            };
            return true;
        }

        // Binary arithmetic: e.g. D4-E4, B2*C2, B2+C2, B2/C2
        Match binM = Regex.Match(expr, @"^(\$?[A-Za-z]{1,3}\$?\d+|\d+(?:\.\d+)?)\s*([+\-*/])\s*(\$?[A-Za-z]{1,3}\$?\d+|\d+(?:\.\d+)?)$");
        if (binM.Success)
        {
            bool TryVal(string tok, out double v)
            {
                if (double.TryParse(tok, NumberStyles.Any, CultureInfo.InvariantCulture, out v)) return true;
                if (TryParseRef(tok, out var cr) && grid.TryGetValue(cr, out v)) return true;
                v = 0;
                return false;
            }
            if (TryVal(binM.Groups[1].Value, out double lhs) && TryVal(binM.Groups[3].Value, out double rhs))
            {
                string op = binM.Groups[2].Value;
                if (op == "/" && Math.Abs(rhs) < 1e-12) return false;
                result = op switch { "+" => lhs + rhs, "-" => lhs - rhs, "*" => lhs * rhs, "/" => lhs / rhs, _ => 0 };
                return true;
            }
        }
        return false;
    }

    /// <summary>A shared or inline string without the phonetic guides stored beside it.</summary>
    private static string ExcelStringText(OpenXmlElement item) =>
        string.Concat(item.Descendants<Ss.Text>().Where(t => t.Parent is not Ss.PhoneticRun).Select(t => t.Text));

    private static string ReadExcelCellText(Ss.Cell cell, Ss.SharedStringTable? sst, string? format = null, bool date1904 = false)
    {
        if (cell.DataType?.Value == Ss.CellValues.SharedString &&
            int.TryParse(cell.CellValue?.Text, out int idx) &&
            sst is not null && idx >= 0 && idx < sst.ChildElements.Count)
        {
            return ExcelStringText(sst.ChildElements[idx]);
        }
        if (cell.DataType?.Value == Ss.CellValues.InlineString)
            return cell.InlineString is { } inline ? ExcelStringText(inline) : string.Empty;
        if (cell.DataType?.Value == Ss.CellValues.Boolean)
            return cell.CellValue?.Text == "1" ? "TRUE" : "FALSE";

        string raw = cell.CellValue?.Text ?? (cell.CellFormula is not null ? string.Empty : (cell.InnerText ?? string.Empty));
        if ((cell.DataType is null || cell.DataType.Value == Ss.CellValues.Number) &&
            double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out double dVal))
        {
            if (format is not null)
            {
                try { if (FormatExcelNumber(dVal, format, date1904) is string shown) return shown; }
                catch (Exception ex) { AppLogger.Warn("OfficeToPdf", "Excel number format fallback", ex.Message); }
            }
            if (Math.Abs(dVal) >= 1e9 && Math.Abs(dVal - Math.Round(dVal)) < 1e-6)
                return ((long)Math.Round(dVal)).ToString(CultureInfo.InvariantCulture);
            return Math.Round(dVal, 6).ToString("0.######", CultureInfo.InvariantCulture);
        }
        return raw;
    }

    /// <summary>The headers and footers of the sheets. Room is kept while the cells are laid out; they are drawn afterwards, when the page count is known.</summary>
    private sealed class ExcelHeadersFooters(string title)
    {
        private const double Size = 9, LineH = Size * 1.3;
        private sealed record Page(PdfPage Sheet, PageLayout Layout, string Name, int Number, string? Header, string? Footer);
        private readonly string _file = title.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ? title : title + ".xlsx";
        private readonly List<Page> _pages = [];
        private Ss.HeaderFooter? _codes;
        private string _name = "";
        private int? _firstNumber;
        private int _onSheet;

        public void StartSheet(Ss.HeaderFooter? codes, Ss.PageSetup? setup, string name)
        {
            (_codes, _name, _onSheet) = (codes, name, 0);
            _firstNumber = setup?.UseFirstPageNumber?.Value == true && setup.FirstPageNumber?.Value is uint n ? (int)n : null;
        }

        public (double Top, double Bottom) Reserve(PdfPage sheet, PageLayout layout)
        {
            int number = _onSheet == 0 && _firstNumber is int first ? first : _pages.Count == 0 ? 1 : _pages[^1].Number + 1;
            bool isFirst = _onSheet++ == 0 && _codes?.DifferentFirst?.Value == true;
            bool isEven = !isFirst && _codes?.DifferentOddEven?.Value == true && number % 2 == 0;
            var page = new Page(sheet, layout, _name, number,
                isFirst ? _codes?.FirstHeader?.Text : isEven ? _codes?.EvenHeader?.Text : _codes?.OddHeader?.Text,
                isFirst ? _codes?.FirstFooter?.Text : isEven ? _codes?.EvenFooter?.Text : _codes?.OddFooter?.Text);
            _pages.Add(page);

            // Text never runs into a header or footer, however small the margin.
            double Room(string? code, double at, double margin) =>
                code is null ? margin : Math.Max(margin, Math.Min(layout.Height * 0.4, at + Parts(code, page, 99).Max(p => p.Split('\n').Length) * LineH + 4));
            return (Room(page.Header, layout.HeaderAt, layout.Top), Room(page.Footer, layout.FooterAt, layout.Bottom));
        }

        /// <summary>The left, centre and right text of a header or footer code; fonts, colours and pictures are left out.</summary>
        private string[] Parts(string code, Page page, int pages)
        {
            StringBuilder[] parts = [new(), new(), new()];
            int at = 1; // text before any &L, &C or &R is centred
            for (int i = 0; i < code.Length; i++)
            {
                if (code[i] != '&' || i + 1 >= code.Length) { parts[at].Append(code[i]); continue; }
                char c = code[++i];
                switch (char.ToUpperInvariant(c))
                {
                    case '&': parts[at].Append('&'); break;
                    case 'L': at = 0; break;
                    case 'C': at = 1; break;
                    case 'R': at = 2; break;
                    case 'P': parts[at].Append(page.Number); break;
                    case 'N': parts[at].Append(pages); break;
                    case 'D': parts[at].Append(WindowsDateTime.FormatDate(DateTime.Now)); break;
                    case 'T': parts[at].Append(DateTime.Now.ToString("H:mm", CultureInfo.InvariantCulture)); break;
                    case 'A': parts[at].Append(page.Name); break;
                    case 'F': parts[at].Append(_file); break;
                    case '"': // &"font,style"
                        int end = code.IndexOf('"', i + 1);
                        i = end < 0 ? code.Length : end;
                        break;
                    case 'K': i += 6; break; // colour
                    default:
                        // Font size: &14. Other codes (bold, underline, picture, path) add no text.
                        while (char.IsAsciiDigit(c) && i + 1 < code.Length && char.IsAsciiDigit(code[i + 1])) i++;
                        break;
                }
            }
            return [.. parts.Select(p => p.ToString().Replace("\r", "").Trim('\n'))];
        }

        public void Draw(PdfDocument doc)
        {
            var brush = new XSolidBrush(XColor.FromArgb(24, 28, 36));
            foreach (Page page in _pages)
            {
                if (page.Header is null && page.Footer is null) continue;
                using XGraphics gfx = XGraphics.FromPdfPage(page.Sheet);
                double width = page.Layout.Width - page.Layout.Left - page.Layout.Right;
                foreach (var (code, isFooter) in new[] { (page.Header, false), (page.Footer, true) })
                {
                    if (code is null) continue;
                    string[] parts = Parts(code, page, doc.PageCount);
                    for (int at = 0; at < 3; at++)
                    {
                        if (parts[at].Length == 0) continue;
                        var font = new XFont(PdfOperations.ContainsIndic(parts[at]) ? "Nirmala UI" : "Segoe UI", Size);
                        List<string> lines = VectorFlowWriter.WrapLines(gfx, parts[at], font, width);
                        // A footer ends at its margin, a header starts at it.
                        double y = isFooter ? page.Layout.Height - page.Layout.FooterAt - lines.Count * LineH : page.Layout.HeaderAt;
                        foreach (string line in lines)
                        {
                            double spare = Math.Max(0, width - gfx.TextWidth(line, font));
                            gfx.DrawText(line, font, brush, new XPoint(page.Layout.Left + spare * at / 2, y + Size * 0.85));
                            y += LineH;
                        }
                    }
                }
            }
        }
    }

    private static PdfDocument CreatePdfDoc(string title)
    {
        var doc = new PdfDocument();
        doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
        doc.Options.CompressContentStreams = true;
        doc.Options.Layout = PdfWriterLayout.Compact;
        doc.Info.Title = title;
        doc.Info.Creator = $"KoraKagaz v{AppUpdaterService.CurrentVersion}";
        return doc;
    }

    private static byte[] SavePdfBytes(PdfDocument doc)
    {
        using var ms = new MemoryStream();
        doc.Save(ms, closeStream: false);
        return ms.ToArray();
    }

    private sealed class VectorFlowWriter : IDisposable
    {
        private readonly PdfDocument _doc;
        private PageLayout _layout;
        private double _pageW;
        private double _pageH;
        private PdfPage? _page;
        private XGraphics? _gfx;
        private double _y;
        private double _tableTop;
        private double _top;
        private double _bottomEdge;
        private readonly bool _boxed;

        public VectorFlowWriter(PdfDocument doc, PageLayout layout)
        {
            _doc = doc;
            _layout = layout;
            _pageW = layout.Width;
            _pageH = layout.Height;
            _top = layout.Top;
            _bottomEdge = layout.Height - layout.Bottom;
        }

        /// <summary>Draws one block, such as a header, from <paramref name="y"/> down on a page that exists already; it never starts another.</summary>
        public VectorFlowWriter(PdfDocument doc, PdfPage page, PageLayout layout, double y) : this(doc, layout)
        {
            _boxed = true;
            _page = page;
            _gfx = XGraphics.FromPdfPage(page);
            _y = y;
            _top = y;
            _bottomEdge = double.MaxValue / 4;
        }

        /// <summary>Asked for each new page how far down its text starts and ends, to leave room for header and footer.</summary>
        public Func<PdfPage, PageLayout, (double Top, double Bottom)>? PageStarting { get; set; }

        /// <summary>Where the next thing would be drawn.</summary>
        public double Y => _y;

        /// <summary>A short rule, such as the one above footnotes.</summary>
        public void DrawRule()
        {
            if (_page is null || _gfx is null) StartNewPage();
            if (_y + 24 > Bottom) StartNewPage();
            _gfx!.DrawLine(new XPen(XColor.FromArgb(150, 158, 170), 0.6), _layout.Left, _y + 4, _layout.Left + 120, _y + 4);
            _y += 10;
        }

        /// <summary>Paper and margins for what follows; without a new page only the side margins take effect at once.</summary>
        public void SetLayout(PageLayout layout, bool newPage)
        {
            _layout = layout;
            _pageW = layout.Width;
            _pageH = layout.Height;
            if (newPage) NewPage();
        }

        /// <summary>The next thing drawn starts a new page.</summary>
        public void NewPage()
        {
            if (_boxed) return;
            _gfx?.Dispose();
            _gfx = null;
            _page = null;
        }

        private double ContentW => _pageW - _layout.Left - _layout.Right;
        private double Bottom => _bottomEdge;

        private void StartNewPage()
        {
            if (_boxed) return;
            _gfx?.Dispose();
            _page = _doc.AddPage();
            _page.Width = XUnit.FromPoint(_pageW);
            _page.Height = XUnit.FromPoint(_pageH);
            (_top, double below) = PageStarting?.Invoke(_page, _layout) ?? (_layout.Top, _layout.Bottom);
            _bottomEdge = _pageH - below;
            _gfx = XGraphics.FromPdfPage(_page);
            _y = _top;
        }

        /// <summary>How many of a table row's remaining lines go on this page, starting a new one first where that is better.</summary>
        private int LinesThatFit(int remaining, double lineH, double padding, Action startPage)
        {
            double space = Bottom - _y - padding;
            if (remaining * lineH <= space) return remaining;
            // A row that fits a page moves over whole; a taller one is split.
            if (_y > _tableTop + 0.1 && (remaining * lineH <= Bottom - _top - padding || space < lineH))
            {
                startPage();
                space = Bottom - _y - padding;
            }
            return Math.Clamp((int)(space / lineH), 1, remaining);
        }

        public void EnsureAtLeastOnePage()
        {
            if (_page is null) StartNewPage();
            _gfx?.Dispose();
            _gfx = null;
        }

        public void Dispose()
        {
            _gfx?.Dispose();
            _gfx = null;
        }

        public void AddVerticalGap(double pt)
        {
            if (_page is null) StartNewPage();
            _y += pt;
        }

        private static XFont MakeFont(string text, double size, bool bold, bool monospace, bool italic = false)
        {
            string family = PdfOperations.ContainsIndic(text) ? "Nirmala UI"
                          : monospace ? "Consolas"
                          : "Segoe UI";
            XFontStyleEx style = (bold, italic) switch
            {
                (true, true) => XFontStyleEx.BoldItalic,
                (true, false) => XFontStyleEx.Bold,
                (false, true) => XFontStyleEx.Italic,
                _ => XFontStyleEx.Regular
            };
            return new XFont(family, size, style);
        }

        public void DrawEmbeddedImage(byte[] imageBytes, XSize? shown = null)
        {
            if (imageBytes is not { Length: > 16 }) return;
            if (_page is null || _gfx is null) StartNewPage();
            try
            {
                using var ms = new MemoryStream(imageBytes, writable: false);
                using XImage xImg = OpenPicture(ms);
                double maxW = ContentW;
                double maxH = Math.Min(320.0, (_pageH - _layout.Top - _layout.Bottom) * 0.55);
                double ptW = shown?.Width ?? (xImg.PointWidth > 1 ? xImg.PointWidth : xImg.PixelWidth * 0.75);
                double ptH = shown?.Height ?? (xImg.PointHeight > 1 ? xImg.PointHeight : xImg.PixelHeight * 0.75);
                double scale = Math.Min(1.0, Math.Min(maxW / Math.Max(1.0, ptW), maxH / Math.Max(1.0, ptH)));
                double drawW = Math.Max(20.0, ptW * scale);
                double drawH = Math.Max(16.0, ptH * scale);
                if (_y + drawH > Bottom) StartNewPage();
                double x = _layout.Left + (maxW - drawW) * 0.5;
                _gfx!.DrawImage(xImg, x, _y, drawW, drawH);
                _y += drawH + 8.0;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("OfficeToPdf", "Embedded image draw skipped", ex.Message);
                LeftOut.Say(NoPicture);
            }
        }

        /// <summary>A picture, chart, diagram or shape, in the middle of the page and as large as in its own program where that fits.</summary>
        public void DrawGraphic(Graphic what)
        {
            if (what.Data is not null) { DrawEmbeddedImage(what.Data, what.Shown); return; }
            if (_page is null || _gfx is null) StartNewPage();
            XSize size = what.Shown ?? new XSize(360, 216);
            double k = Math.Min(1.0, Math.Min(ContentW / Math.Max(1.0, size.Width), (_pageH - _layout.Top - _layout.Bottom) * 0.9 / Math.Max(1.0, size.Height)));
            XRect box = new(_layout.Left + (ContentW - size.Width * k) / 2, _y, size.Width * k, size.Height * k);
            if (box.Bottom > Bottom) { StartNewPage(); box.Y = _y; }
            XGraphicsState before = _gfx!.Save();
            try { what.Draw!(_gfx, box, k); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.Warn("OfficeToPdf", "A chart or shape could not be drawn", ex.Message);
                LeftOut.Say(NoChart);
            }
            _gfx.Restore(before);
            _y = box.Bottom + 8.0;
        }

        public void DrawWrappedParagraph(string text, double fontSize, bool bold, bool isHeading = false, bool monospace = false, string alignment = "Left")
        {
            if (_page is null || _gfx is null) StartNewPage();
            XFont font = MakeFont(text, fontSize, bold, monospace);
            double maxW = ContentW;
            double lineH = fontSize * 1.38;
            if (isHeading && _y > _top + 4) _y += 6;

            List<string> lines = WrapLines(_gfx!, text, font, maxW);
            XBrush brush = isHeading ? new XSolidBrush(XColor.FromArgb(18, 36, 72)) : new XSolidBrush(XColor.FromArgb(24, 28, 36));
            foreach (string ln in lines)
            {
                if (_y + lineH > Bottom) StartNewPage();
                double lw = _gfx!.TextWidth(ln, font);
                double dx = alignment == "Center" ? _layout.Left + Math.Max(0, (maxW - lw) * 0.5)
                          : alignment == "Right" ? _layout.Left + Math.Max(0, maxW - lw)
                          : _layout.Left;
                _gfx!.DrawText(ln, font, brush, new XPoint(dx, _y + fontSize * 0.85));
                _y += lineH;
            }
            _y += isHeading ? 5.0 : 3.5;
        }

        public void DrawStyledRunsParagraph(IReadOnlyList<InlineStyledRun> runs, double fontSize, bool isHeading = false, string alignment = "Left")
        {
            if (runs.Count == 0) return;
            if (_page is null || _gfx is null) StartNewPage();
            double maxW = ContentW;
            double lineH = fontSize * 1.38;
            if (isHeading && _y > _top + 4) _y += 6;

            XBrush brush = isHeading ? new XSolidBrush(XColor.FromArgb(18, 36, 72)) : new XSolidBrush(XColor.FromArgb(24, 28, 36));
            foreach (var ln in LayoutRuns(runs, fontSize, maxW, forceBold: false, keepBlankLines: false))
            {
                if (ln is null) { StartNewPage(); continue; }
                if (_y + lineH > Bottom) StartNewPage();
                double totalW = ln.Sum(seg => seg.Width);
                double x = alignment == "Center" ? _layout.Left + Math.Max(0, (maxW - totalW) * 0.5)
                         : alignment == "Right" ? _layout.Left + Math.Max(0, maxW - totalW)
                         : _layout.Left;
                DrawSegments(ln, x, _y + fontSize * 0.85, brush);
                _y += lineH;
            }
            _y += isHeading ? 5.0 : 3.5;
        }

        private void DrawSegments(IReadOnlyList<Segment> line, double x, double baseline, XBrush brush, XColor? paper = null)
        {
            foreach (Segment seg in line)
            {
                XBrush ink = new XSolidBrush(Readable(seg.Color ?? (brush as XSolidBrush)?.Color ?? XColors.Black, paper ?? XColors.White));
                _gfx!.DrawText(seg.Text, seg.Font, ink, new XPoint(x, baseline));
                if (seg.Underline)
                {
                    XColor colour = ((XSolidBrush)ink).Color;
                    double under = baseline + seg.Font.Size * 0.12;
                    _gfx!.DrawLine(new XPen(colour, seg.Font.Size * 0.06), x, under, x + seg.Width, under);
                }
                x += seg.Width;
            }
        }

        /// <summary>Wraps styled runs into lines; a null line stands for a manual page break.</summary>
        private List<List<Segment>?> LayoutRuns(IReadOnlyList<InlineStyledRun> runs, double fontSize, double maxW, bool forceBold, bool keepBlankLines)
        {
            // A word is every piece up to the next blank, also where its style changes on the way.
            var words = new List<(List<(string Text, InlineStyledRun Style)> Pieces, char Kind)>(); // w word, s space, n new line, f new page
            foreach (InlineStyledRun run in runs)
            {
                // A form feed marks a manual page break.
                string[] parts = run.Text.Replace("\r\n", "\n").Replace("\f", "\n\f\n").Split('\n');
                for (int pi = 0; pi < parts.Length; pi++)
                {
                    if (pi > 0) words.Add(([], 'n'));
                    if (parts[pi] == "\f") { words.Add(([], 'f')); continue; }
                    string clean = new string(parts[pi].Replace("\t", "    ").Where(ch => ch >= 32).ToArray());
                    foreach (Match m in Regex.Matches(clean, @"\S+|\s+"))
                    {
                        char kind = char.IsWhiteSpace(m.Value[0]) ? 's' : 'w';
                        if (kind == 'w' && words.Count > 0 && words[^1].Kind == 'w') words[^1].Pieces.Add((m.Value, run));
                        else words.Add(([(m.Value, run)], kind));
                    }
                }
            }

            var lines = new List<List<Segment>?>();
            var curLine = new List<Segment>();
            double curW = 0.0;

            void FlushLine(bool keepBlank = false)
            {
                while (curLine.Count > 0 && string.IsNullOrWhiteSpace(curLine[^1].Text))
                    curLine.RemoveAt(curLine.Count - 1);
                if (curLine.Count > 0 || keepBlank) lines.Add(curLine);
                curLine = [];
                curW = 0.0;
            }

            Segment Measure(string text, InlineStyledRun style)
            {
                XFont f = MakeFont(text, fontSize, style.Bold || forceBold, monospace: false, italic: style.Italic);
                return new Segment(text, f, _gfx!.TextWidth(text, f), style.Underline, style.Color);
            }

            foreach (var (pieces, kind) in words)
            {
                if (kind == 'n') { FlushLine(keepBlankLines); continue; }
                if (kind == 'f') { FlushLine(); lines.Add(null); continue; }
                if (curLine.Count == 0 && kind == 's') continue;
                List<Segment> segments = [.. pieces.Select(p => Measure(p.Text, p.Style))];
                double width = segments.Sum(x => x.Width);
                if (curLine.Count > 0 && curW + width > maxW && kind == 'w')
                    FlushLine();
                if (width <= maxW || kind == 's')
                {
                    curLine.AddRange(segments);
                    curW += width;
                    continue;
                }
                foreach (var (text, style) in pieces)
                    foreach (string chunk in BreakOverlongToken(_gfx!, text, Measure(text, style).Font, maxW))
                    {
                        Segment part = Measure(chunk, style);
                        if (curLine.Count > 0 && curW + part.Width > maxW) FlushLine();
                        curLine.Add(part);
                        curW += part.Width;
                    }
            }
            FlushLine();
            return lines;
        }

        public void DrawMergedTable(List<List<MergedTableCell>> rows, bool firstRowHeader)
        {
            if (rows.Count == 0) return;
            if (_page is null || _gfx is null) StartNewPage();

            int cols = rows.Max(r => r.Sum(c => Math.Max(1, c.ColSpan)));
            if (cols <= 0) return;

            double tableW = ContentW;
            double fontSize = cols >= 9 ? 7.5 : cols >= 7 ? 8.3 : 9.0;
            double cellPadX = 4.5, cellPadY = 3.5;

            double[] weights = new double[cols];
            Array.Fill(weights, 4.0);
            for (int r = 0; r < Math.Min(rows.Count, 30); r++)
            {
                int colCursor = 0;
                foreach (MergedTableCell cell in rows[r])
                {
                    int sp = Math.Max(1, cell.ColSpan);
                    if (sp == 1 && colCursor < cols)
                        weights[colCursor] = Math.Max(weights[colCursor], Math.Min(36, cell.Text.Length));
                    colCursor += sp;
                }
            }
            double wSum = Math.Max(1.0, weights.Sum());
            double[] colW = weights.Select(w => Math.Max(28.0, tableW * (w / wSum))).ToArray();
            double actualSum = colW.Sum();
            if (actualSum > tableW)
                for (int c = 0; c < cols; c++) colW[c] *= tableW / actualSum;

            var gridPen = new XPen(XColor.FromArgb(195, 203, 214), 0.6);
            var hdrBg = new XSolidBrush(XColor.FromArgb(236, 241, 248));
            var altBg = new XSolidBrush(XColor.FromArgb(250, 251, 253));
            var textBrush = new XSolidBrush(XColor.FromArgb(22, 26, 34));

            _tableTop = _top;
            for (int rIdx = 0; rIdx < rows.Count; rIdx++)
            {
                bool isHdr = firstRowHeader && rIdx == 0;
                var row = rows[rIdx];
                var wrapped = new List<(double Width, List<List<Segment>?> Lines, MergedTableCell Cell)>(row.Count);
                int colCursor = 0, maxLines = 1;

                foreach (MergedTableCell cell in row)
                {
                    int sp = Math.Clamp(cell.ColSpan, 1, Math.Max(1, cols - colCursor));
                    double spanW = 0;
                    for (int k = 0; k < sp && colCursor + k < cols; k++) spanW += colW[colCursor + k];
                    List<List<Segment>?> wLines = LayoutRuns(cell.Runs, fontSize, Math.Max(16.0, spanW - cellPadX * 2.0), forceBold: isHdr, keepBlankLines: true);
                    wLines.RemoveAll(l => l is null); // a page break inside a cell is not followed
                    maxLines = Math.Max(maxLines, wLines.Count);
                    wrapped.Add((spanW, wLines, cell));
                    colCursor += sp;
                }

                double lineH = fontSize * 1.28;
                int done = 0;
                do
                {
                    int take = LinesThatFit(maxLines - done, lineH, cellPadY * 2.0, StartNewPage);
                    double rowH = take * lineH + cellPadY * 2.0;

                    double x = _layout.Left;
                    foreach (var (spanW, wLines, cell) in wrapped)
                    {
                        var cellRect = new XRect(x, _y, spanW, rowH);
                        XSolidBrush? back = cell.Fill is XColor fill ? new XSolidBrush(fill) : isHdr ? hdrBg : rIdx % 2 == 0 ? altBg : null;
                        if (back is not null) _gfx!.DrawRectangle(back, cellRect);

                        // Draw outer borders cleanly; omit top border on vertical-merge continuations
                        _gfx!.DrawLine(gridPen, x, _y, x, _y + rowH);
                        _gfx.DrawLine(gridPen, x + spanW, _y, x + spanW, _y + rowH);
                        _gfx.DrawLine(gridPen, x, _y + rowH, x + spanW, _y + rowH);
                        if (!cell.IsVerticalContinuation)
                            _gfx.DrawLine(gridPen, x, _y, x + spanW, _y);

                        if (!cell.IsVerticalContinuation)
                        {
                            double cy = _y + cellPadY + fontSize * 0.84;
                            foreach (List<Segment>? ln in wLines.Skip(done).Take(take))
                            {
                                DrawSegments(ln!, x + cellPadX, cy, textBrush, back?.Color);
                                cy += lineH;
                            }
                        }
                        x += spanW;
                    }
                    _y += rowH;
                    done += take;
                } while (done < maxLines);
            }
            _y += 8.0;
        }

        /// <param name="repeatRows">Rows printed again at the top of every later page (Excel print titles), with <paramref name="pageTop"/> above them.</param>
        /// <param name="fitPages">Shrink until the table needs no more than this many pages; 0 leaves the size alone.</param>
        public void DrawTable(List<List<string>> rows, bool firstRowHeader, bool rightAlignNumbers = false,
            IReadOnlyList<int>? repeatRows = null, int fitPages = 0, Action? pageTop = null, double scale = 1.0)
        {
            if (rows.Count == 0) return;
            if (_page is null || _gfx is null) StartNewPage();

            int cols = rows.Max(r => r.Count);
            if (cols <= 0) return;

            // A sheet printed smaller is also narrower; printed larger it can only be as wide as the page.
            double tableW = ContentW * Math.Min(1.0, scale);
            double fontSize = (cols >= 9 ? 7.5 : cols >= 7 ? 8.3 : 9.0) * scale;
            double cellPadX = 4.5 * scale, cellPadY = 3.5 * scale;

            // Compute proportional column widths from sample content lengths
            double[] weights = new double[cols];
            for (int c = 0; c < cols; c++)
            {
                int maxLen = 4;
                for (int r = 0; r < Math.Min(rows.Count, 30); r++)
                    if (c < rows[r].Count) maxLen = Math.Max(maxLen, Math.Min(36, rows[r][c].Length));
                weights[c] = maxLen;
            }
            double wSum = Math.Max(1.0, weights.Sum());
            double[] colW = weights.Select(w => Math.Max(28.0 * scale, tableW * (w / wSum))).ToArray();
            double actualSum = colW.Sum();
            if (actualSum > tableW)
                for (int c = 0; c < cols; c++) colW[c] *= tableW / actualSum;

            var gridPen = new XPen(XColor.FromArgb(195, 203, 214), 0.6);
            var hdrBg = new XSolidBrush(XColor.FromArgb(236, 241, 248));
            var altBg = new XSolidBrush(XColor.FromArgb(250, 251, 253));
            var textBrush = new XSolidBrush(XColor.FromArgb(22, 26, 34));

            List<List<string>> Wrap(int rIdx)
            {
                bool isHdr = firstRowHeader && rIdx == 0;
                return [.. Enumerable.Range(0, cols).Select(c =>
                {
                    string val = c < rows[rIdx].Count ? rows[rIdx][c] : string.Empty;
                    return WrapLines(_gfx!, val, MakeFont(val, fontSize, isHdr, monospace: false), Math.Max(16.0 * Math.Min(1.0, scale), colW[c] - cellPadX * 2.0));
                })];
            }
            double RowHeight(int lines) => lines * fontSize * 1.28 + cellPadY * 2.0;

            if (fitPages > 0)
            {
                double full = fontSize, fullPadX = cellPadX, fullPadY = cellPadY;
                for (double fit = 1.0; fit > 0.3; fit *= 0.95)
                {
                    (fontSize, cellPadX, cellPadY) = (full * fit, fullPadX * fit, fullPadY * fit);
                    double y = _y, repeated = repeatRows?.Sum(r => RowHeight(Wrap(r).Max(l => l.Count))) ?? 0;
                    int pages = 1;
                    for (int r = 0; r < rows.Count; r++)
                    {
                        double h = RowHeight(Wrap(r).Max(l => l.Count));
                        if (y + h > Bottom) { pages++; y = _top + repeated; }
                        y += h;
                    }
                    if (pages <= fitPages) break;
                }
            }

            void DrawRow(int rIdx, bool canBreak)
            {
                bool isHdr = firstRowHeader && rIdx == 0;
                List<string> row = rows[rIdx];
                List<List<string>> wrappedCols = Wrap(rIdx);
                int maxLines = Math.Max(1, wrappedCols.Max(l => l.Count));
                double lineH = fontSize * 1.28;
                int done = 0;
                do
                {
                    int take = canBreak ? LinesThatFit(maxLines - done, lineH, cellPadY * 2.0, () => NextPage(rIdx)) : maxLines;
                    double rowH = take * lineH + cellPadY * 2.0;

                    double x = _layout.Left;
                    for (int c = 0; c < cols; c++)
                    {
                        var cellRect = new XRect(x, _y, colW[c], rowH);
                        if (isHdr) _gfx!.DrawRectangle(hdrBg, cellRect);
                        else if (rIdx % 2 == 0) _gfx!.DrawRectangle(altBg, cellRect);
                        _gfx!.DrawRectangle(gridPen, cellRect);

                        string rawVal = c < row.Count ? row[c] : string.Empty;
                        bool isNum = rightAlignNumbers && !isHdr && Regex.IsMatch(rawVal.Trim(), @"^[\(₹\$€£\-+]?\d[\d,\.]*[%)]?$");
                        XFont f = MakeFont(rawVal, fontSize, isHdr, monospace: false);

                        double cy = _y + cellPadY + fontSize * 0.84;
                        foreach (string ln in wrappedCols[c].Skip(done).Take(take))
                        {
                            double tx = x + cellPadX;
                            if (isNum)
                            {
                                double tw = _gfx.TextWidth(ln, f);
                                tx = Math.Max(x + cellPadX, x + colW[c] - cellPadX - tw);
                            }
                            _gfx.DrawText(ln, f, textBrush, new XPoint(tx, cy));
                            cy += lineH;
                        }
                        x += colW[c];
                    }
                    _y += rowH;
                    done += take;
                } while (done < maxLines);
            }

            void NextPage(int current)
            {
                StartNewPage();
                // Titles taller than half the page are printed once only.
                if (repeatRows is not null && repeatRows.Count > 0 && current > repeatRows[0]
                    && repeatRows.Sum(r => RowHeight(Wrap(r).Max(l => l.Count))) < (_pageH - _layout.Top - _layout.Bottom) / 2)
                {
                    pageTop?.Invoke();
                    foreach (int r in repeatRows.Where(r => r < current)) DrawRow(r, canBreak: false);
                }
                _tableTop = _y;
            }

            _tableTop = _top;
            for (int rIdx = 0; rIdx < rows.Count; rIdx++) DrawRow(rIdx, canBreak: true);
            _y += 8.0;
        }

        private static List<string> BreakOverlongToken(XGraphics gfx, string token, XFont font, double maxW)
        {
            var parts = new List<string>();
            int pos = 0;
            while (pos < token.Length)
            {
                int lo = 1, hi = token.Length - pos, best = 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (gfx.TextWidth(token.Substring(pos, mid), font) <= maxW) { best = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                parts.Add(token.Substring(pos, best));
                pos += best;
            }
            return parts;
        }

        internal static List<string> WrapLines(XGraphics gfx, string text, XFont font, double maxW)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(text)) { result.Add(string.Empty); return result; }
            if (text.Contains('\n'))
            {
                foreach (string line in text.Replace("\r", "").Split('\n'))
                    result.AddRange(WrapLines(gfx, line, font, maxW));
                return result;
            }
            string clean = new string(text.Replace("\t", "    ").Where(ch => ch >= 32).ToArray());
            if (string.IsNullOrEmpty(clean)) { result.Add(string.Empty); return result; }
            string[] words = clean.Split(' ');
            var cur = new StringBuilder();
            foreach (string w in words)
            {
                if (w.Length > 1 && gfx.TextWidth(w, font) > maxW)
                {
                    if (cur.Length > 0) { result.Add(cur.ToString()); cur.Clear(); }
                    result.AddRange(BreakOverlongToken(gfx, w, font, maxW));
                    continue;
                }
                string candidate = cur.Length == 0 ? w : $"{cur} {w}";
                if (gfx.TextWidth(candidate, font) <= maxW || cur.Length == 0)
                {
                    cur.Clear();
                    cur.Append(candidate);
                }
                else
                {
                    result.Add(cur.ToString());
                    cur.Clear();
                    cur.Append(w);
                }
            }
            if (cur.Length > 0) result.Add(cur.ToString());
            return result;
        }
    }

    /// <summary>PDFsharp cannot read a font collection, and Windows 11 ships Nirmala UI (Hindi and the other Indian scripts) only as
    /// Nirmala.ttc: without this any such text stopped the conversion. Asked only when PDFsharp's own lookup has failed.</summary>
    private sealed class NirmalaFontResolver : IFontResolver
    {
        private static readonly string Collection = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "Nirmala.ttc");

        public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic) =>
            familyName.Equals("Nirmala UI", StringComparison.OrdinalIgnoreCase) && File.Exists(Collection)
                ? new FontResolverInfo(isBold ? "Nirmala#1" : "Nirmala#0", mustSimulateBold: false, mustSimulateItalic: isItalic)
                : null;

        /// <summary>Copies one face of the collection (0 regular, 1 bold) into a plain TrueType font.</summary>
        public byte[]? GetFont(string faceName)
        {
            byte[] ttc = File.ReadAllBytes(Collection);
            int At(int offset) => (int)BinaryPrimitives.ReadUInt32BigEndian(ttc.AsSpan(offset));
            int directory = At(12 + 4 * (faceName.EndsWith('1') ? 1 : 0));
            int tables = BinaryPrimitives.ReadUInt16BigEndian(ttc.AsSpan(directory + 4));
            byte[] header = ttc.AsSpan(directory, 12 + 16 * tables).ToArray();
            using var body = new MemoryStream();
            for (int t = 0; t < tables; t++)
            {
                int record = 12 + 16 * t;
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(record + 8), (uint)(header.Length + body.Length));
                body.Write(ttc, At(directory + record + 8), At(directory + record + 12));
                while (body.Length % 4 != 0) body.WriteByte(0);
            }
            return [.. header, .. body.ToArray()];
        }
    }
}
