using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using DocumentFormat.OpenXml.Packaging;
using DW = DocumentFormat.OpenXml.Drawing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using P = DocumentFormat.OpenXml.Presentation;
using Ss = DocumentFormat.OpenXml.Spreadsheet;
using Wp = DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Win32;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using TextBlock = System.Windows.Controls.TextBlock;

namespace KoraKagaz;

public enum OfficePdfOrientation { Auto, PortraitA4, LandscapeA4 }

/// <summary>100% offline converter turning Word (.docx), Excel (.xlsx), Markdown (.md), HTML (.html), CSV & TXT into clean vector PDFs.</summary>
public static class OfficeToPdfService
{
    public static readonly string[] SupportedExtensions = [".docx", ".xlsx", ".pptx", ".md", ".html", ".htm", ".txt", ".csv"];

    public static byte[] ConvertFileToPdf(string inputPath, OfficePdfOrientation orientation = OfficePdfOrientation.Auto, bool preferLocalEdgeForHtml = true)
    {
        if (!File.Exists(inputPath))
            throw new FileNotFoundException("Input file not found.", inputPath);

        string ext = Path.GetExtension(inputPath).ToLowerInvariant();
        string title = Path.GetFileNameWithoutExtension(inputPath);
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

    public static byte[] ConvertWordToPdf(byte[] docxBytes, string title, OfficePdfOrientation orientation = OfficePdfOrientation.Auto)
    {
        var sw = Stopwatch.StartNew();
        using var inMs = new MemoryStream(docxBytes, writable: false);
        using WordprocessingDocument wordDoc = WordprocessingDocument.Open(inMs, false);
        Wp.Body? body = wordDoc.MainDocumentPart?.Document?.Body;

        using var pdf = CreatePdfDoc(title);
        bool landscape = orientation == OfficePdfOrientation.LandscapeA4;
        using var writer = new VectorFlowWriter(pdf, landscape);

        MainDocumentPart? mainPart = wordDoc.MainDocumentPart;
        if (body is not null)
        {
            foreach (var child in body.ChildElements)
            {
                if (child is Wp.Paragraph para)
                {
                    if (mainPart is not null)
                    {
                        foreach (byte[] imgBytes in ExtractWordParagraphImages(mainPart, para))
                            writer.DrawEmbeddedImage(imgBytes);
                    }

                    string styleId = para.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? string.Empty;
                    bool isHeading = styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase)
                                  || styleId.Equals("Title", StringComparison.OrdinalIgnoreCase);
                    int headingLevel = styleId.Contains('1') || styleId.Equals("Title", StringComparison.OrdinalIgnoreCase) ? 1
                                     : styleId.Contains('2') ? 2 : 3;
                    bool hasList = para.ParagraphProperties?.NumberingProperties is not null;
                    string align = GetWordParagraphAlignment(para);

                    List<InlineStyledRun> styledRuns = ExtractWordParagraphRuns(para, forceBold: isHeading);
                    string fullText = string.Concat(styledRuns.Select(r => r.Text));
                    if (string.IsNullOrWhiteSpace(fullText))
                    {
                        if (!para.Descendants<DW.Blip>().Any()) writer.AddVerticalGap(6);
                        continue;
                    }
                    if (hasList && !fullText.TrimStart().StartsWith("•"))
                        styledRuns.Insert(0, new InlineStyledRun("• ", isHeading, false));

                    double fontSize = isHeading ? (headingLevel == 1 ? 15.5 : headingLevel == 2 ? 13.0 : 11.5) : 10.5;
                    writer.DrawStyledRunsParagraph(styledRuns, fontSize, isHeading: isHeading, alignment: align);
                }
                else if (child is Wp.Table tbl)
                {
                    var mergedRows = new List<List<MergedTableCell>>();
                    foreach (Wp.TableRow tr in tbl.Elements<Wp.TableRow>())
                    {
                        var cells = new List<MergedTableCell>();
                        foreach (Wp.TableCell tc in tr.Elements<Wp.TableCell>())
                        {
                            var tcPr = tc.TableCellProperties;
                            int span = Math.Max(1, tcPr?.GridSpan?.Val?.Value ?? 1);
                            var vm = tcPr?.VerticalMerge;
                            bool isVCont = vm is not null && (vm.Val is null || vm.Val.Value == Wp.MergedCellValues.Continue);
                            string text = isVCont ? string.Empty : Regex.Replace(tc.InnerText ?? string.Empty, @"\s+", " ").Trim();
                            cells.Add(new MergedTableCell(text, span, isVCont));
                        }
                        if (cells.Count > 0) mergedRows.Add(cells);
                    }
                    if (mergedRows.Count > 0)
                        writer.DrawMergedTable(mergedRows, firstRowHeader: true);
                }
            }
        }

        writer.EnsureAtLeastOnePage();
        int pageCount = pdf.PageCount;
        byte[] result = SavePdfBytes(pdf);
        AppLogger.Action("Convert", $"Word (.docx) -> PDF ({pageCount} pg, {result.Length / 1024} KB) in {sw.ElapsedMilliseconds}ms");
        return result;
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
            foreach (Ss.Sheet sheet in wbPart.Workbook.Sheets.Elements<Ss.Sheet>())
            {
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

                HashSet<uint> dateStyleIndices = BuildExcelDateStyleSet(wbPart.WorkbookStylesPart?.Stylesheet);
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
                    foreach (Ss.Cell c in r.Elements<Ss.Cell>())
                    {
                        int colIdx = ParseExcelColIndex(c.CellReference?.Value);
                        if (colIdx >= 0 && hiddenCols.Contains(colIdx))
                            continue;
                        if (colIdx >= 0)
                        {
                            int hiddenBefore = hiddenCols.Count(h => h < colIdx);
                            int targetVis = Math.Max(0, colIdx - hiddenBefore);
                            while (rowVals.Count < targetVis) rowVals.Add(string.Empty);
                        }
                        string cellTxt = ReadExcelCellText(c, sst, dateStyleIndices);
                        if (string.IsNullOrWhiteSpace(cellTxt) && !string.IsNullOrWhiteSpace(c.CellFormula?.Text)
                            && TryEvaluateSimpleExcelFormula(c.CellFormula.Text, numericGrid, out double evalVal))
                        {
                            if (colIdx >= 0) numericGrid[(colIdx, rNum)] = evalVal;
                            cellTxt = Math.Round(evalVal, 6).ToString("0.######", CultureInfo.InvariantCulture);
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
                if (rawRows.Count == 0) continue;

                bool landscape = orientation == OfficePdfOrientation.LandscapeA4 || (orientation == OfficePdfOrientation.Auto && maxCols >= 6);
                using var writer = new VectorFlowWriter(pdf, landscape);
                string sheetName = sheet.Name?.Value ?? "Sheet";
                writer.DrawWrappedParagraph(sheetName, 13.5, bold: true, isHeading: true);

                var tableRows = new List<List<string>>();
                int startRow = 0;
                while (startRow < rawRows.Count && startRow < 3)
                {
                    var (rIdx, vals) = rawRows[startRow];
                    int nonEmpty = vals.Count(v => !string.IsNullOrWhiteSpace(v));
                    bool isMergedBanner = nonEmpty == 1 && mergedRowSpans.TryGetValue(rIdx, out int spanCols) && spanCols >= Math.Max(2, maxCols - 1);
                    if (isMergedBanner)
                    {
                        string banner = vals.First(v => !string.IsNullOrWhiteSpace(v)).Trim();
                        writer.DrawWrappedParagraph(banner, 11.2, bold: true, isHeading: false, alignment: "Center");
                        startRow++;
                    }
                    else break;
                }

                for (int ri = startRow; ri < rawRows.Count; ri++)
                {
                    var rv = rawRows[ri].Vals;
                    while (rv.Count < maxCols) rv.Add(string.Empty);
                    tableRows.Add(rv);
                }

                if (tableRows.Count > 0)
                    writer.DrawTable(tableRows, firstRowHeader: true, rightAlignNumbers: true);
                writer.EnsureAtLeastOnePage();
            }
        }

        if (pdf.PageCount == 0)
        {
            using var emptyW = new VectorFlowWriter(pdf, landscape: false);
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

        foreach (P.SlideId sId in slideIds)
        {
            string? rId = sId.RelationshipId?.Value;
            if (string.IsNullOrEmpty(rId) || presPart is null) continue;
            if (presPart.GetPartById(rId) is not SlidePart slidePart) continue;
            P.Slide? slide = slidePart.Slide;
            if (slide is null) continue;

            PdfPage page = pdf.AddPage();
            page.Width = XUnit.FromPoint(pageWPt);
            page.Height = XUnit.FromPoint(pageHPt);

            using XGraphics gfx = XGraphics.FromPdfPage(page);
            gfx.DrawRectangle(XBrushes.White, 0, 0, pageWPt, pageHPt);

            DW.RgbColorModelHex? bgRgb = slide.CommonSlideData?.Background?.BackgroundProperties?.GetFirstChild<DW.SolidFill>()?.RgbColorModelHex;
            if (bgRgb?.Val?.Value is string bgHex && TryParseHexColor(bgHex, out XColor bgCol))
                gfx.DrawRectangle(new XSolidBrush(bgCol), offX, offY, slideWPt * scale, slideHPt * scale);

            P.ShapeTree? tree = slide.CommonSlideData?.ShapeTree;
            if (tree is null) continue;

            foreach (var elem in tree.ChildElements)
            {
                if (elem is P.Picture pic)
                    DrawPptxPicture(gfx, slidePart, pic, offX, offY, scale);
                else if (elem is P.GraphicFrame gf)
                    DrawPptxGraphicFrame(gfx, gf, offX, offY, scale);
                else if (elem is P.Shape shp)
                    DrawPptxShape(gfx, shp, offX, offY, scale, slideWPt, slideHPt);
            }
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

    private static void DrawPptxPicture(XGraphics gfx, SlidePart slidePart, P.Picture pic, double offX, double offY, double scale)
    {
        string? relId = pic.BlipFill?.Blip?.Embed?.Value;
        DW.Transform2D? xfrm = pic.ShapeProperties?.Transform2D;
        if (string.IsNullOrEmpty(relId) || xfrm?.Offset is null || xfrm.Extents is null) return;
        try
        {
            if (slidePart.GetPartById(relId) is not ImagePart imgPart) return;
            using var ms = new MemoryStream();
            using (Stream s = imgPart.GetStream()) s.CopyTo(ms);
            ms.Position = 0;
            using XImage ximg = XImage.FromStream(ms);
            double x = offX + (xfrm.Offset.X?.Value ?? 0L) / 12700.0 * scale;
            double y = offY + (xfrm.Offset.Y?.Value ?? 0L) / 12700.0 * scale;
            double w = Math.Max(4.0, (xfrm.Extents.Cx?.Value ?? 0L) / 12700.0 * scale);
            double h = Math.Max(4.0, (xfrm.Extents.Cy?.Value ?? 0L) / 12700.0 * scale);
            gfx.DrawImage(ximg, x, y, w, h);
        }
        catch (Exception ex) { AppLogger.Warn("Convert", "PPTX image render skipped", ex.Message); }
    }

    private static void DrawPptxShape(XGraphics gfx, P.Shape shp, double offX, double offY, double scale, double slideWPt, double slideHPt)
    {
        DW.Transform2D? xfrm = shp.ShapeProperties?.Transform2D;
        double x = offX + (xfrm?.Offset?.X?.Value ?? (long)(36 * 12700)) / 12700.0 * scale;
        double y = offY + (xfrm?.Offset?.Y?.Value ?? (long)(36 * 12700)) / 12700.0 * scale;
        double w = Math.Max(24.0, (xfrm?.Extents?.Cx?.Value ?? (long)((slideWPt - 72) * 12700)) / 12700.0 * scale);
        double h = Math.Max(14.0, (xfrm?.Extents?.Cy?.Value ?? (long)(48 * 12700)) / 12700.0 * scale);

        DW.RgbColorModelHex? fillRgb = shp.ShapeProperties?.GetFirstChild<DW.SolidFill>()?.RgbColorModelHex;
        bool hasDarkFill = false;
        if (fillRgb?.Val?.Value is string fHex && TryParseHexColor(fHex, out XColor fillCol))
        {
            gfx.DrawRectangle(new XSolidBrush(fillCol), x, y, w, h);
            hasDarkFill = (fillCol.R * 299 + fillCol.G * 587 + fillCol.B * 114) / 1000 < 130;
        }
        DW.Outline? ln = shp.ShapeProperties?.GetFirstChild<DW.Outline>();
        if (ln?.GetFirstChild<DW.SolidFill>()?.RgbColorModelHex?.Val?.Value is string lnHex && TryParseHexColor(lnHex, out XColor lnCol))
        {
            double penW = Math.Clamp(((ln.Width?.Value ?? 12700) / 12700.0) * scale, 0.4, 4.0);
            gfx.DrawRectangle(new XPen(lnCol, penW), x, y, w, h);
        }

        if (shp.TextBody is null) return;
        double padX = Math.Max(2.0, 4.0 * scale);
        double curY = y + Math.Max(2.0, 3.0 * scale);
        double maxW = Math.Max(12.0, w - padX * 2.0);

        foreach (DW.Paragraph p in shp.TextBody.Elements<DW.Paragraph>())
        {
            var pRuns = new List<(string Text, double Pt, bool Bold, bool Italic, XColor Color)>();
            bool hasBullet = p.ParagraphProperties?.GetFirstChild<DW.CharacterBullet>() is not null || p.ParagraphProperties?.GetFirstChild<DW.AutoNumberedBullet>() is not null;
            DW.TextAlignmentTypeValues? rawAl = p.ParagraphProperties?.Alignment?.Value;
            string align = rawAl == DW.TextAlignmentTypeValues.Center ? "Center"
                : rawAl == DW.TextAlignmentTypeValues.Right ? "Right"
                : "Left";

            foreach (DW.Run r in p.Elements<DW.Run>())
            {
                string txt = r.Text?.Text ?? string.Empty;
                if (txt.Length == 0) continue;
                double pt = Math.Clamp(((r.RunProperties?.FontSize?.Value ?? 1400) / 100.0) * scale, 6.0, 72.0);
                bool bold = r.RunProperties?.Bold?.Value == true;
                bool italic = r.RunProperties?.Italic?.Value == true;
                XColor col = hasDarkFill ? XColors.White : XColor.FromArgb(20, 24, 32);
                if (r.RunProperties?.GetFirstChild<DW.SolidFill>()?.RgbColorModelHex?.Val?.Value is string rHex && TryParseHexColor(rHex, out XColor rc))
                    col = rc;
                pRuns.Add((txt, pt, bold, italic, col));
            }
            if (pRuns.Count == 0) { curY += 6.0 * scale; continue; }

            string fullLine = (hasBullet ? "• " : "") + string.Concat(pRuns.Select(r => r.Text));
            var primary = pRuns[0];
            string fontFamily = PdfOperations.ContainsIndic(fullLine) ? "Nirmala UI" : "Segoe UI";
            XFontStyleEx styleEx = primary.Bold && primary.Italic ? XFontStyleEx.BoldItalic
                : primary.Bold ? XFontStyleEx.Bold
                : primary.Italic ? XFontStyleEx.Italic
                : XFontStyleEx.Regular;
            var font = new XFont(fontFamily, primary.Pt, styleEx);
            var brush = new XSolidBrush(primary.Color);

            foreach (string wrapped in VectorFlowWriter.WrapLines(gfx, fullLine, font, maxW))
            {
                double lw = gfx.MeasureString(wrapped, font).Width;
                double dx = align == "Center" ? x + padX + Math.Max(0, (maxW - lw) * 0.5)
                    : align == "Right" ? x + padX + Math.Max(0, maxW - lw)
                    : x + padX;
                gfx.DrawString(wrapped, font, brush, new XPoint(dx, curY + primary.Pt * 0.88));
                curY += primary.Pt * 1.28;
                if (curY > y + h + primary.Pt) break;
            }
            curY += 2.0 * scale;
        }
    }

    private static void DrawPptxGraphicFrame(XGraphics gfx, P.GraphicFrame gf, double offX, double offY, double scale)
    {
        DW.Table? tbl = gf.Graphic?.GraphicData?.GetFirstChild<DW.Table>();
        P.Transform? xfrm = gf.Transform;
        if (tbl is null || xfrm?.Offset is null || xfrm.Extents is null) return;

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
            for (int c = 0; c < Math.Min(cells.Count, colWs.Length); c++)
            {
                DW.TableCell cell = cells[c];
                if (cell.HorizontalMerge?.Value == true || cell.VerticalMerge?.Value == true) continue;
                int spanC = Math.Clamp(cell.GridSpan?.Value ?? 1, 1, colWs.Length - c);
                double cx = colXs[c];
                double cw = colXs[c + spanC] - colXs[c];

                bool darkBg = false;
                if (cell.TableCellProperties?.GetFirstChild<DW.SolidFill>()?.RgbColorModelHex?.Val?.Value is string cHex && TryParseHexColor(cHex, out XColor cCol))
                {
                    gfx.DrawRectangle(new XSolidBrush(cCol), cx, curY, cw, rowH);
                    darkBg = (cCol.R * 299 + cCol.G * 587 + cCol.B * 114) / 1000 < 130;
                }
                gfx.DrawRectangle(borderPen, cx, curY, cw, rowH);

                string cellText = string.Join(" ", cell.TextBody?.Elements<DW.Paragraph>().Select(p => p.InnerText) ?? []).Trim();
                if (cellText.Length == 0) continue;
                DW.Run? firstRun = cell.TextBody?.Descendants<DW.Run>().FirstOrDefault();
                double pt = Math.Clamp(((firstRun?.RunProperties?.FontSize?.Value ?? 1000) / 100.0) * scale, 6.0, 24.0);
                bool bold = firstRun?.RunProperties?.Bold?.Value == true || r == 0;
                XColor fg = darkBg ? XColors.White : XColor.FromArgb(20, 24, 32);
                if (firstRun?.RunProperties?.GetFirstChild<DW.SolidFill>()?.RgbColorModelHex?.Val?.Value is string fHex && TryParseHexColor(fHex, out XColor fc))
                    fg = fc;

                var f = new XFont(PdfOperations.ContainsIndic(cellText) ? "Nirmala UI" : "Segoe UI", pt, bold ? XFontStyleEx.Bold : XFontStyleEx.Regular);
                double textY = curY + Math.Max(pt * 0.9, (rowH - pt) * 0.5 + pt * 0.78);
                foreach (string wl in VectorFlowWriter.WrapLines(gfx, cellText, f, Math.Max(8.0, cw - 6.0)).Take(3))
                {
                    gfx.DrawString(wl, f, new XSolidBrush(fg), new XPoint(cx + 3.0, textY));
                    textY += pt * 1.22;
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
        using var writer = new VectorFlowWriter(pdf, orientation == OfficePdfOrientation.LandscapeA4);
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
                while (i < lines.Length && lines[i].Trim().StartsWith('|'))
                {
                    string rowLine = lines[i].Trim().Trim('|');
                    i++;
                    if (Regex.IsMatch(rowLine, @"^[\s\|\-:]+$")) continue;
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
        var rx = new Regex(@"(\*\*\*(.+?)\*\*\*|\*\*(.+?)\*\*|__(.+?)__|\*(.+?)\*|_([^_\s][^_]*?)_|`([^`]+)`)", RegexOptions.CultureInvariant);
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
        using var writer = new VectorFlowWriter(pdf, landscape);
        writer.DrawWrappedParagraph(title, 13.5, bold: true, isHeading: true);
        if (rows.Count > 0) writer.DrawTable(rows, firstRowHeader: true, rightAlignNumbers: true);
        writer.EnsureAtLeastOnePage();
        return SavePdfBytes(pdf);
    }

    public static byte[] ConvertPlainTextToPdf(string text, string title, OfficePdfOrientation orientation = OfficePdfOrientation.Auto)
    {
        using var pdf = CreatePdfDoc(title);
        using var writer = new VectorFlowWriter(pdf, orientation == OfficePdfOrientation.LandscapeA4);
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
        "--blink-settings=scriptEnabled=false",
        "--host-resolver-rules=MAP * ~NOTFOUND",
        $"--user-data-dir={tempProfileDir}",
        $"--print-to-pdf={tmpPdfPath}",
        fileUri
    ];

    public static byte[] ConvertHtmlFileToPdf(string htmlPath, string title, OfficePdfOrientation orientation, bool preferLocalEdge)
    {
        // Fast local Edge Headless offline print-to-PDF (blocks outbound DNS/network & JS, isolated temp profile)
        if (preferLocalEdge && TryFindLocalEdgeExe() is string edgeExe)
        {
            string tmpPdf = Path.Combine(Path.GetTempPath(), $"korakagaz_html_{Guid.NewGuid():N}.pdf");
            string tmpProfile = Path.Combine(Path.GetTempPath(), $"korakagaz_edge_prof_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tmpProfile);
                string fileUri = new Uri(Path.GetFullPath(htmlPath)).AbsoluteUri;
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
                    if (!proc.WaitForExit(15000))
                    {
                        try { proc.Kill(entireProcessTree: true); } catch (Exception) { /* Best-effort resource teardown */ }
                        AppLogger.Warn("OfficeToPdf", "Local Edge HTML-to-PDF timed out after 15s and was terminated");
                    }
                    else if (File.Exists(tmpPdf) && new FileInfo(tmpPdf).Length > 200)
                    {
                        return File.ReadAllBytes(tmpPdf);
                    }
                }
            }
            catch (Exception ex) { AppLogger.Warn("OfficeToPdf", "Local Edge HTML-to-PDF fallback to pure C#", ex.Message); }
            finally
            {
                try { if (File.Exists(tmpPdf)) File.Delete(tmpPdf); } catch (Exception) { /* Best-effort temp file cleanup */ }
                try { if (Directory.Exists(tmpProfile)) Directory.Delete(tmpProfile, recursive: true); } catch (Exception) { /* Best-effort temp file cleanup */ }
            }
        }

        // Pure-C# offline fallback for HTML (works on any Windows machine even without Edge)
        return ConvertHtmlStringToPdf(MultiFormatRedactor.DecodeTextDetectEncoding(File.ReadAllBytes(htmlPath), out _), title, orientation);
    }

    public static byte[] ConvertHtmlStringToPdf(string html, string title, OfficePdfOrientation orientation = OfficePdfOrientation.Auto)
    {
        string clean = Regex.Replace(html ?? string.Empty, @"<(script|style)[^>]*>[\s\S]*?</\1>", "", RegexOptions.IgnoreCase);
        clean = Regex.Replace(clean, @"<(h[1-3])[^>]*>([\s\S]*?)</\1>", "\n## $2\n", RegexOptions.IgnoreCase);
        clean = Regex.Replace(clean, @"<li[^>]*>([\s\S]*?)</li>", "\n- $1", RegexOptions.IgnoreCase);
        clean = Regex.Replace(clean, @"<(?:p|div|br|tr)[^>]*/?>", "\n", RegexOptions.IgnoreCase);
        clean = Regex.Replace(clean, @"<t[dh][^>]*>", " | ", RegexOptions.IgnoreCase);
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

    internal sealed record InlineStyledRun(string Text, bool Bold, bool Italic);
    private sealed record MergedTableCell(string Text, int ColSpan, bool IsVerticalContinuation);

    private static List<InlineStyledRun> ExtractWordParagraphRuns(Wp.Paragraph para, bool forceBold)
    {
        var runs = new List<InlineStyledRun>();
        void CollectRun(Wp.Run r)
        {
            var rPr = r.RunProperties;
            bool b = forceBold || (rPr?.Bold is not null && (rPr.Bold.Val is null || rPr.Bold.Val.Value));
            bool it = rPr?.Italic is not null && (rPr.Italic.Val is null || rPr.Italic.Val.Value);
            var sb = new StringBuilder();
            foreach (var ch in r.ChildElements)
            {
                if (ch is Wp.Text t) sb.Append(t.Text);
                else if (ch is Wp.TabChar) sb.Append("    ");
                else if (ch is Wp.Break) sb.Append('\n');
            }
            if (sb.Length > 0)
                runs.Add(new InlineStyledRun(sb.ToString(), b, it));
        }

        foreach (var child in para.ChildElements)
        {
            if (child is Wp.Run r) CollectRun(r);
            else if (child is Wp.Hyperlink or Wp.SimpleField or Wp.InsertedRun)
                foreach (Wp.Run nr in child.Descendants<Wp.Run>()) CollectRun(nr);
        }
        if (runs.Count == 0 && !string.IsNullOrWhiteSpace(para.InnerText))
            runs.Add(new InlineStyledRun(para.InnerText, forceBold, false));
        return runs;
    }

    private static string GetWordParagraphAlignment(Wp.Paragraph para)
    {
        var jc = para.ParagraphProperties?.Justification?.Val;
        if (jc is null) return "Left";
        if (jc.Value == Wp.JustificationValues.Center) return "Center";
        if (jc.Value == Wp.JustificationValues.Right || jc.Value == Wp.JustificationValues.End) return "Right";
        return "Left";
    }

    private static List<byte[]> ExtractWordParagraphImages(MainDocumentPart mainPart, Wp.Paragraph para)
    {
        var imgs = new List<byte[]>();
        try
        {
            foreach (DW.Blip blip in para.Descendants<DW.Blip>())
            {
                string? relId = blip.Embed?.Value;
                if (string.IsNullOrWhiteSpace(relId)) continue;
                if (mainPart.TryGetPartById(relId, out OpenXmlPart? part) && part is ImagePart imgPart)
                {
                    using Stream s = imgPart.GetStream(FileMode.Open, FileAccess.Read);
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    if (ms.Length > 16) imgs.Add(ms.ToArray());
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OfficeToPdf", "Word embedded image extraction skipped", ex.Message);
        }
        return imgs;
    }

    private static HashSet<uint> BuildExcelDateStyleSet(Ss.Stylesheet? styles)
    {
        var dateStyleIds = new HashSet<uint>();
        if (styles?.CellFormats is null) return dateStyleIds;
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
            bool isDate = (numFmtId is >= 14 and <= 22) || (numFmtId is >= 45 and <= 47);
            if (!isDate && customFormats.TryGetValue(numFmtId, out string? code))
            {
                string low = Regex.Replace(code, "\"[^\"]*\"", "").ToLowerInvariant();
                if ((low.Contains('y') || low.Contains('d')) && low.Contains('m')) isDate = true;
            }
            if (isDate) dateStyleIds.Add(idx);
            idx++;
        }
        return dateStyleIds;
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
        Match fnM = Regex.Match(expr, @"^(SUM|AVERAGE|AVG|MIN|MAX|COUNT)\s*\(([^()]+)\)$", RegexOptions.IgnoreCase);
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

    private static string ReadExcelCellText(Ss.Cell cell, Ss.SharedStringTable? sst, HashSet<uint>? dateStyleIndices = null)
    {
        if (cell.DataType?.Value == Ss.CellValues.SharedString &&
            int.TryParse(cell.CellValue?.Text, out int idx) &&
            sst is not null && idx >= 0 && idx < sst.ChildElements.Count)
        {
            return sst.ChildElements[idx].InnerText ?? string.Empty;
        }
        if (cell.DataType?.Value == Ss.CellValues.InlineString)
            return cell.InlineString?.InnerText ?? string.Empty;
        if (cell.DataType?.Value == Ss.CellValues.Boolean)
            return cell.CellValue?.Text == "1" ? "TRUE" : "FALSE";

        string raw = cell.CellValue?.Text ?? (cell.CellFormula is not null ? string.Empty : (cell.InnerText ?? string.Empty));
        if ((cell.DataType is null || cell.DataType.Value == Ss.CellValues.Number) &&
            double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out double dVal))
        {
            if (dateStyleIndices is not null && cell.StyleIndex is not null && dateStyleIndices.Contains(cell.StyleIndex.Value) && dVal is >= 1.0 and <= 2958465.0)
            {
                try { return WindowsDateTime.FormatDate(DateTime.FromOADate(dVal)); }
                catch (Exception ex) { AppLogger.Warn("OfficeToPdf", "Excel date serial conversion fallback", ex.Message); }
            }
            if (Math.Abs(dVal) >= 1e9 && Math.Abs(dVal - Math.Round(dVal)) < 1e-6)
                return ((long)Math.Round(dVal)).ToString(CultureInfo.InvariantCulture);
            return Math.Round(dVal, 6).ToString("0.######", CultureInfo.InvariantCulture);
        }
        return raw;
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
        private readonly bool _landscape;
        private readonly double _pageW;
        private readonly double _pageH;
        private const double Margin = 42.0;
        private PdfPage? _page;
        private XGraphics? _gfx;
        private double _y;

        public VectorFlowWriter(PdfDocument doc, bool landscape)
        {
            _doc = doc;
            _landscape = landscape;
            _pageW = landscape ? 841.89 : 595.28;
            _pageH = landscape ? 595.28 : 841.89;
        }

        private void StartNewPage()
        {
            _gfx?.Dispose();
            _page = _doc.AddPage();
            _page.Width = XUnit.FromPoint(_pageW);
            _page.Height = XUnit.FromPoint(_pageH);
            _gfx = XGraphics.FromPdfPage(_page);
            _y = Margin;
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

        public void DrawEmbeddedImage(byte[] imageBytes)
        {
            if (imageBytes is not { Length: > 16 }) return;
            if (_page is null || _gfx is null) StartNewPage();
            try
            {
                using var ms = new MemoryStream(imageBytes, writable: false);
                using var xImg = XImage.FromStream(ms);
                double maxW = _pageW - Margin * 2.0;
                double maxH = Math.Min(320.0, (_pageH - Margin * 2.0) * 0.55);
                double ptW = xImg.PointWidth > 1 ? xImg.PointWidth : xImg.PixelWidth * 0.75;
                double ptH = xImg.PointHeight > 1 ? xImg.PointHeight : xImg.PixelHeight * 0.75;
                double scale = Math.Min(1.0, Math.Min(maxW / Math.Max(1.0, ptW), maxH / Math.Max(1.0, ptH)));
                double drawW = Math.Max(20.0, ptW * scale);
                double drawH = Math.Max(16.0, ptH * scale);
                if (_y + drawH > _pageH - Margin) StartNewPage();
                double x = Margin + (maxW - drawW) * 0.5;
                _gfx!.DrawImage(xImg, x, _y, drawW, drawH);
                _y += drawH + 8.0;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("OfficeToPdf", "Embedded image draw skipped", ex.Message);
            }
        }

        public void DrawWrappedParagraph(string text, double fontSize, bool bold, bool isHeading = false, bool monospace = false, string alignment = "Left")
        {
            if (_page is null || _gfx is null) StartNewPage();
            XFont font = MakeFont(text, fontSize, bold, monospace);
            double maxW = _pageW - Margin * 2.0;
            double lineH = fontSize * 1.38;
            if (isHeading && _y > Margin + 4) _y += 6;

            List<string> lines = WrapLines(_gfx!, text, font, maxW);
            XBrush brush = isHeading ? new XSolidBrush(XColor.FromArgb(18, 36, 72)) : new XSolidBrush(XColor.FromArgb(24, 28, 36));
            foreach (string ln in lines)
            {
                if (_y + lineH > _pageH - Margin) StartNewPage();
                double lw = _gfx!.MeasureString(ln, font).Width;
                double dx = alignment == "Center" ? Margin + Math.Max(0, (maxW - lw) * 0.5)
                          : alignment == "Right" ? Margin + Math.Max(0, maxW - lw)
                          : Margin;
                _gfx.DrawString(ln, font, brush, new XPoint(dx, _y + fontSize * 0.85));
                _y += lineH;
            }
            _y += isHeading ? 5.0 : 3.5;
        }

        public void DrawStyledRunsParagraph(IReadOnlyList<InlineStyledRun> runs, double fontSize, bool isHeading = false, string alignment = "Left")
        {
            if (runs.Count == 0) return;
            if (_page is null || _gfx is null) StartNewPage();
            double maxW = _pageW - Margin * 2.0;
            double lineH = fontSize * 1.38;
            if (isHeading && _y > Margin + 4) _y += 6;

            var tokens = new List<(string Text, bool Bold, bool Italic, bool BreakLine)>();
            foreach (InlineStyledRun run in runs)
            {
                string[] parts = run.Text.Replace("\r\n", "\n").Split('\n');
                for (int pi = 0; pi < parts.Length; pi++)
                {
                    if (pi > 0) tokens.Add((string.Empty, run.Bold, run.Italic, true));
                    string clean = new string(parts[pi].Replace("\t", "    ").Where(ch => ch >= 32).ToArray());
                    if (clean.Length == 0) continue;
                    foreach (Match m in Regex.Matches(clean, @"\S+|\s+"))
                        tokens.Add((m.Value, run.Bold, run.Italic, false));
                }
            }

            var lines = new List<List<(string Text, XFont Font, double Width)>>();
            var curLine = new List<(string Text, XFont Font, double Width)>();
            double curW = 0.0;

            void FlushLine()
            {
                while (curLine.Count > 0 && string.IsNullOrWhiteSpace(curLine[^1].Text))
                    curLine.RemoveAt(curLine.Count - 1);
                if (curLine.Count > 0) lines.Add(curLine);
                curLine = [];
                curW = 0.0;
            }

            foreach (var tok in tokens)
            {
                if (tok.BreakLine) { FlushLine(); continue; }
                if (curLine.Count == 0 && string.IsNullOrWhiteSpace(tok.Text)) continue;
                XFont f = MakeFont(tok.Text, fontSize, tok.Bold, monospace: false, italic: tok.Italic);
                double tw = _gfx!.MeasureString(tok.Text, f).Width;
                if (curLine.Count > 0 && curW + tw > maxW && !string.IsNullOrWhiteSpace(tok.Text))
                    FlushLine();
                if (curLine.Count == 0 && string.IsNullOrWhiteSpace(tok.Text)) continue;
                if (tw > maxW && tok.Text.Length > 1 && !string.IsNullOrWhiteSpace(tok.Text))
                {
                    foreach (string chunk in BreakOverlongToken(_gfx!, tok.Text, f, maxW))
                    {
                        double cw = _gfx!.MeasureString(chunk, f).Width;
                        if (curLine.Count > 0 && curW + cw > maxW) FlushLine();
                        curLine.Add((chunk, f, cw));
                        curW += cw;
                    }
                    continue;
                }
                curLine.Add((tok.Text, f, tw));
                curW += tw;
            }
            FlushLine();

            XBrush brush = isHeading ? new XSolidBrush(XColor.FromArgb(18, 36, 72)) : new XSolidBrush(XColor.FromArgb(24, 28, 36));
            foreach (var ln in lines)
            {
                if (_y + lineH > _pageH - Margin) StartNewPage();
                double totalW = ln.Sum(seg => seg.Width);
                double x = alignment == "Center" ? Margin + Math.Max(0, (maxW - totalW) * 0.5)
                         : alignment == "Right" ? Margin + Math.Max(0, maxW - totalW)
                         : Margin;
                double baseline = _y + fontSize * 0.85;
                foreach (var seg in ln)
                {
                    _gfx!.DrawString(seg.Text, seg.Font, brush, new XPoint(x, baseline));
                    x += seg.Width;
                }
                _y += lineH;
            }
            _y += isHeading ? 5.0 : 3.5;
        }

        public void DrawMergedTable(List<List<MergedTableCell>> rows, bool firstRowHeader)
        {
            if (rows.Count == 0) return;
            if (_page is null || _gfx is null) StartNewPage();

            int cols = rows.Max(r => r.Sum(c => Math.Max(1, c.ColSpan)));
            if (cols <= 0) return;

            double tableW = _pageW - Margin * 2.0;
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

            for (int rIdx = 0; rIdx < rows.Count; rIdx++)
            {
                bool isHdr = firstRowHeader && rIdx == 0;
                var row = rows[rIdx];
                var wrapped = new List<(int StartCol, int Span, double Width, List<string> Lines, MergedTableCell Cell)>(row.Count);
                int colCursor = 0, maxLines = 1;

                foreach (MergedTableCell cell in row)
                {
                    int sp = Math.Clamp(cell.ColSpan, 1, Math.Max(1, cols - colCursor));
                    double spanW = 0;
                    for (int k = 0; k < sp && colCursor + k < cols; k++) spanW += colW[colCursor + k];
                    XFont f = MakeFont(cell.Text, fontSize, isHdr, monospace: false);
                    List<string> wLines = WrapLines(_gfx!, cell.Text, f, Math.Max(16.0, spanW - cellPadX * 2.0));
                    maxLines = Math.Max(maxLines, Math.Min(6, Math.Max(1, wLines.Count)));
                    wrapped.Add((colCursor, sp, spanW, wLines, cell));
                    colCursor += sp;
                }

                double lineH = fontSize * 1.28;
                double rowH = maxLines * lineH + cellPadY * 2.0;
                if (_y + rowH > _pageH - Margin) StartNewPage();

                double x = Margin;
                foreach (var (_, _, spanW, wLines, cell) in wrapped)
                {
                    var cellRect = new XRect(x, _y, spanW, rowH);
                    if (isHdr) _gfx!.DrawRectangle(hdrBg, cellRect);
                    else if (rIdx % 2 == 0) _gfx!.DrawRectangle(altBg, cellRect);

                    // Draw outer borders cleanly; omit top border on vertical-merge continuations
                    _gfx!.DrawLine(gridPen, x, _y, x, _y + rowH);
                    _gfx.DrawLine(gridPen, x + spanW, _y, x + spanW, _y + rowH);
                    _gfx.DrawLine(gridPen, x, _y + rowH, x + spanW, _y + rowH);
                    if (!cell.IsVerticalContinuation)
                        _gfx.DrawLine(gridPen, x, _y, x + spanW, _y);

                    if (!cell.IsVerticalContinuation && !string.IsNullOrEmpty(cell.Text))
                    {
                        XFont f = MakeFont(cell.Text, fontSize, isHdr, monospace: false);
                        double cy = _y + cellPadY + fontSize * 0.84;
                        foreach (string ln in wLines.Take(6))
                        {
                            _gfx.DrawString(ln, f, textBrush, new XPoint(x + cellPadX, cy));
                            cy += lineH;
                        }
                    }
                    x += spanW;
                }
                _y += rowH;
            }
            _y += 8.0;
        }

        public void DrawTable(List<List<string>> rows, bool firstRowHeader, bool rightAlignNumbers = false)
        {
            if (rows.Count == 0) return;
            if (_page is null || _gfx is null) StartNewPage();

            int cols = rows.Max(r => r.Count);
            if (cols <= 0) return;

            double tableW = _pageW - Margin * 2.0;
            double fontSize = cols >= 9 ? 7.5 : cols >= 7 ? 8.3 : 9.0;
            double cellPadX = 4.5, cellPadY = 3.5;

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
            double[] colW = weights.Select(w => Math.Max(28.0, tableW * (w / wSum))).ToArray();
            double actualSum = colW.Sum();
            if (actualSum > tableW)
                for (int c = 0; c < cols; c++) colW[c] *= tableW / actualSum;

            var gridPen = new XPen(XColor.FromArgb(195, 203, 214), 0.6);
            var hdrBg = new XSolidBrush(XColor.FromArgb(236, 241, 248));
            var altBg = new XSolidBrush(XColor.FromArgb(250, 251, 253));
            var textBrush = new XSolidBrush(XColor.FromArgb(22, 26, 34));

            for (int rIdx = 0; rIdx < rows.Count; rIdx++)
            {
                bool isHdr = firstRowHeader && rIdx == 0;
                List<string> row = rows[rIdx];
                var wrappedCols = new List<List<string>>(cols);
                int maxLines = 1;

                for (int c = 0; c < cols; c++)
                {
                    string val = c < row.Count ? row[c] : string.Empty;
                    XFont f = MakeFont(val, fontSize, isHdr, monospace: false);
                    List<string> wLines = WrapLines(_gfx!, val, f, Math.Max(16.0, colW[c] - cellPadX * 2.0));
                    maxLines = Math.Max(maxLines, Math.Min(6, Math.Max(1, wLines.Count)));
                    wrappedCols.Add(wLines);
                }

                double lineH = fontSize * 1.28;
                double rowH = maxLines * lineH + cellPadY * 2.0;
                if (_y + rowH > _pageH - Margin) StartNewPage();

                double x = Margin;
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
                    foreach (string ln in wrappedCols[c].Take(6))
                    {
                        double tx = x + cellPadX;
                        if (isNum)
                        {
                            double tw = _gfx.MeasureString(ln, f).Width;
                            tx = Math.Max(x + cellPadX, x + colW[c] - cellPadX - tw);
                        }
                        _gfx.DrawString(ln, f, textBrush, new XPoint(tx, cy));
                        cy += lineH;
                    }
                    x += colW[c];
                }
                _y += rowH;
            }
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
                    if (gfx.MeasureString(token.Substring(pos, mid), font).Width <= maxW) { best = mid; lo = mid + 1; }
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
            string clean = new string(text.Replace("\t", "    ").Where(ch => ch >= 32).ToArray());
            if (string.IsNullOrEmpty(clean)) { result.Add(string.Empty); return result; }
            string[] words = clean.Split(' ');
            var cur = new StringBuilder();
            foreach (string w in words)
            {
                if (w.Length > 1 && gfx.MeasureString(w, font).Width > maxW)
                {
                    if (cur.Length > 0) { result.Add(cur.ToString()); cur.Clear(); }
                    result.AddRange(BreakOverlongToken(gfx, w, font, maxW));
                    continue;
                }
                string candidate = cur.Length == 0 ? w : $"{cur} {w}";
                if (gfx.MeasureString(candidate, font).Width <= maxW || cur.Length == 0)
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
}

// ===========================================================================
// Offline Office / Web -> PDF Converter Dialog
// ===========================================================================
public sealed class OfficeToPdfDialog : FluentWindow
{
    private readonly List<string> _files = [];
    private readonly ListBox _listBox;
    private readonly ComboBox _orientCombo;
    private readonly CheckBox _chkOpenAfter;
    private readonly TextBlock _statusText;
    private readonly Button _convertBtn;
    private readonly CancellationTokenSource _dlgCts = new();
    private bool _isClosed;
    private bool _isConverting;

    public List<string> GeneratedPdfPaths { get; } = [];
    public bool OpenAfterConvert => _chkOpenAfter.IsChecked == true;

    public OfficeToPdfDialog()
    {
        Grid body = DialogChrome.CreateShell(this, "Office & Web to PDF (100% Offline)", 720, 560, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var filesGrid = new Grid();
        filesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        filesGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var topBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var addBtn = new Button { Content = "+ Add Word / Excel / PPTX / MD / HTML...", Padding = new Thickness(12, 6, 12, 6), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 4) };
        addBtn.Click += (_, _) => AddFiles();
        var removeBtn = new Button { Content = "Remove", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 4), ToolTip = "Remove selected file (Del)" };
        var clearBtn = new Button { Content = "Clear List", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 4) };
        clearBtn.Click += (_, _) => { _files.Clear(); RefreshList(); };
        topBar.Children.Add(addBtn);
        topBar.Children.Add(removeBtn);
        topBar.Children.Add(clearBtn);
        Grid.SetRow(topBar, 0);
        filesGrid.Children.Add(topBar);

        _listBox = new ListBox { Tag = "Add Word, Excel, PowerPoint, Markdown, HTML, CSV, or Text files to convert offline" };
        void RemoveSelectedFile()
        {
            int idx = _listBox.SelectedIndex;
            if (idx >= 0 && idx < _files.Count) { _files.RemoveAt(idx); RefreshList(); }
        }
        removeBtn.Click += (_, _) => RemoveSelectedFile();
        _listBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Delete) { e.Handled = true; RemoveSelectedFile(); } };
        Grid.SetRow(_listBox, 1);
        filesGrid.Children.Add(_listBox);

        Border filesCard = DialogChrome.SectionCard(
            "1. Source Files",
            "100% offline conversion — no Word, Excel, or cloud required",
            filesGrid);
        Grid.SetRow(filesCard, 0);
        body.Children.Add(filesCard);

        var opts = new StackPanel();
        var orientRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var lbl = new TextBlock { Text = "Page Orientation:", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 10, 0) };
        DockPanel.SetDock(lbl, Dock.Left);
        _orientCombo = new ComboBox { FontSize = 12 };
        _orientCombo.Items.Add("Auto (Portrait for Word/Text, Landscape for wide Excel tables)");
        _orientCombo.Items.Add("Portrait ISO A4");
        _orientCombo.Items.Add("Landscape ISO A4");
        _orientCombo.SelectedIndex = 0;
        orientRow.Children.Add(lbl);
        orientRow.Children.Add(_orientCombo);
        opts.Children.Add(orientRow);

        _chkOpenAfter = new CheckBox { Content = "Open converted PDF(s) in KoraKagaz immediately", IsChecked = true, FontSize = 12 };
        opts.Children.Add(_chkOpenAfter);

        Border optsCard = DialogChrome.SectionCard("2. Page Setup", null, opts, margin: new Thickness(0, 0, 0, 2));
        Grid.SetRow(optsCard, 1);
        body.Children.Add(optsCard);

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        _convertBtn = new Button { Content = "Convert to PDF...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold, IsEnabled = false };
        _convertBtn.Click += async (_, _) => await RunConvertAsync();

        _statusText = new TextBlock
        {
            Text = "Add .docx, .xlsx, .pptx, .md, .html, .csv, or .txt files to convert offline.",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 12, 0)
        };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");

        Border actionBar = DialogChrome.CreateActionBar([_statusText], [cancelBtn, _convertBtn]);
        Grid.SetRow(actionBar, 2);
        body.Children.Add(actionBar);
        Closed += (_, _) => { _isClosed = true; _dlgCts.Cancel(); _dlgCts.Dispose(); };
    }

    private void AddFiles()
    {
        var ofd = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "Office, Slides, Markdown & Web Files|*.docx;*.xlsx;*.pptx;*.md;*.html;*.htm;*.csv;*.txt|PowerPoint (*.pptx)|*.pptx|Word (*.docx)|*.docx|Excel (*.xlsx)|*.xlsx|Web / Markdown / Text|*.html;*.htm;*.md;*.csv;*.txt"
        };
        DialogPathMemory.ApplyOpenDirectory(ofd);
        if (ofd.ShowDialog(this) != true) return;
        if (ofd.FileNames.Length > 0) DialogPathMemory.RememberOpenPath(ofd.FileNames[0]);
        foreach (string f in ofd.FileNames)
            if (!_files.Contains(f, StringComparer.OrdinalIgnoreCase)) _files.Add(f);
        RefreshList();
    }

    private void RefreshList()
    {
        _listBox.Items.Clear();
        foreach (string f in _files)
            _listBox.Items.Add($"{Path.GetFileName(f)}   ({Path.GetExtension(f).ToUpperInvariant()})");
        _convertBtn.IsEnabled = _files.Count > 0;
        _statusText.Text = _files.Count == 0 ? "Add files to convert offline." : $"{_files.Count} file(s) ready for offline PDF conversion.";
    }

    private async Task RunConvertAsync()
    {
        if (_isConverting || _files.Count == 0) return;
        string? outDir = null;
        if (_files.Count == 1)
        {
            var sfd = new SaveFileDialog
            {
                FileName = Path.GetFileNameWithoutExtension(_files[0]) + ".pdf",
                Filter = "PDF Document (*.pdf)|*.pdf"
            };
            DialogPathMemory.ApplySaveDirectory(sfd, _files[0]);
            if (sfd.ShowDialog(this) != true) return;
            DialogPathMemory.RememberSavePath(sfd.FileName);
            await ConvertBatchAsync([( _files[0], sfd.FileName )]);
            return;
        }

        var fbd = new OpenFolderDialog { Title = "Choose Output Folder for Converted PDFs" };
        DialogPathMemory.ApplyOutputFolder(fbd);
        if (fbd.ShowDialog(this) != true) return;
        DialogPathMemory.RememberOutputFolder(fbd.FolderName);
        outDir = fbd.FolderName;
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pairs = new List<(string Src, string Dst)>(_files.Count);
        foreach (string f in _files)
        {
            string baseName = Path.GetFileNameWithoutExtension(f);
            string cand = Path.Combine(outDir, baseName + ".pdf");
            int n = 2;
            while (!usedNames.Add(cand))
                cand = Path.Combine(outDir, $"{baseName} ({n++}).pdf");
            pairs.Add((f, cand));
        }
        await ConvertBatchAsync(pairs);
    }

    private async Task ConvertBatchAsync(List<(string Src, string Dst)> pairs)
    {
        OfficePdfOrientation orient = _orientCombo.SelectedIndex switch
        {
            1 => OfficePdfOrientation.PortraitA4,
            2 => OfficePdfOrientation.LandscapeA4,
            _ => OfficePdfOrientation.Auto
        };
        _isConverting = true;
        _convertBtn.IsEnabled = false;
        GeneratedPdfPaths.Clear();
        int failed = 0;

        try
        {
        CancellationToken ct = _dlgCts.Token;
        for (int i = 0; i < pairs.Count; i++)
        {
            if (_isClosed || ct.IsCancellationRequested) return;
            var (src, dst) = pairs[i];
            _statusText.Text = $"Converting {i + 1}/{pairs.Count}: {Path.GetFileName(src)}...";
            try
            {
                await Task.Run(() =>
                {
                    byte[] pdfBytes = OfficeToPdfService.ConvertFileToPdf(src, orient);
                    PdfOperations.SaveAtomic(dst, pdfBytes);
                }, ct);
                GeneratedPdfPaths.Add(dst);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                failed++;
                AppLogger.Error("Convert", $"Office->PDF failed on {src}", ex);
            }
        }

        if (_isClosed) return;
        if (GeneratedPdfPaths.Count > 0 && failed == 0)
        {
            DialogResult = true;
        }
        else
        {
            MessageBox.Show(this, $"Converted {GeneratedPdfPaths.Count} file(s); {failed} failed (check Audit Log for details).", "Office to PDF", MessageBoxButton.OK, MessageBoxImage.Information);
            if (!_isClosed && GeneratedPdfPaths.Count > 0) DialogResult = true;
        }
        }
        finally
        {
            _isConverting = false;
            if (!_isClosed) _convertBtn.IsEnabled = _files.Count > 0;
        }
    }

}
