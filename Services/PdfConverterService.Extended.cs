using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace KoraKagaz;

public static partial class PdfConverterService
{
    private const double PtToEmu = 12700.0;

    // =======================================================================
    // 1. PDF -> PowerPoint (.pptx) — Strict ECMA-376 DrawingML / PresentationML
    // =======================================================================

    public static async Task ExportToPowerPointAsync(
        byte[] pdfBytes,
        string? password,
        string outputPptxPath,
        IReadOnlyList<int> pageIndices,
        bool useOcrForScanned,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await Threads.OffTheWindow();
        if (pdfBytes is null || pdfBytes.Length == 0 || pageIndices.Count == 0)
            throw new InvalidOperationException("No PDF pages provided for PowerPoint export.");

        var sw = Stopwatch.StartNew();
        string? outDir = Path.GetDirectoryName(outputPptxPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        string tmpPptx = $"{outputPptxPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            using (var engine = OpenForReading(pdfBytes, "pptx_src.pdf", password, pageIndices))
            using (PresentationDocument presDoc = PresentationDocument.Create(tmpPptx, PresentationDocumentType.Presentation))
            {
                int firstValid = pageIndices.FirstOrDefault(p => p >= 0 && p < engine.PageCount, -1);
                PdfPageSize firstSz = firstValid >= 0 ? engine.PageSizes[firstValid] : new PdfPageSize(720.0, 540.0);
                int slideCx = Math.Clamp((int)Math.Round(firstSz.WidthPt * PtToEmu), 914400, 51206400);
                int slideCy = Math.Clamp((int)Math.Round(firstSz.HeightPt * PtToEmu), 914400, 51206400);

                (PresentationPart presPart, SlideLayoutPart blankLayout) = InitializePresentationParts(presDoc, slideCx, slideCy);
                P.SlideIdList slideIdList = presPart.Presentation!.SlideIdList!;

                uint nextSlideId = 256U;
                int exportedCount = 0;

                for (int idx = 0; idx < pageIndices.Count; idx++)
                {
                    ct.ThrowIfCancellationRequested();
                    int p = pageIndices[idx];
                    if (p < 0 || p >= engine.PageCount) continue;

                    progress?.Report($"Converting page {p + 1} to PowerPoint ({idx + 1}/{pageIndices.Count})...");
                    PdfPageSize pageSize = engine.PageSizes[p];
                    List<PageBlock> blocks = await AnalyzePageStructureAsync(engine, p, useOcrForScanned, ct).ConfigureAwait(false);
                    List<PageEmbeddedImage> pageImages = engine.GetPageEmbeddedImages(p, skipFullPageBackdrop: blocks.Count > 0);
                    foreach (PageEmbeddedImage img in pageImages.OrderByDescending(i => i.Top))
                    {
                        int insIdx = blocks.FindIndex(b => b.TopY < img.Top);
                        if (insIdx < 0) blocks.Add(new ImagePageBlock(img));
                        else blocks.Insert(insIdx, new ImagePageBlock(img));
                    }

                    SlidePart slidePart = presPart.AddNewPart<SlidePart>();
                    slidePart.AddPart(blankLayout);
                    var shapeTree = CreateEmptySlideShapeTree();
                    uint nextShapeId = 2U;

                    double scaleX = (slideCx / PtToEmu) / Math.Max(1.0, pageSize.WidthPt);
                    double scaleY = (slideCy / PtToEmu) / Math.Max(1.0, pageSize.HeightPt);
                    double uniformScale = Math.Min(scaleX, scaleY);
                    double offXPt = ((slideCx / PtToEmu) - pageSize.WidthPt * uniformScale) * 0.5;
                    double offYPt = ((slideCy / PtToEmu) - pageSize.HeightPt * uniformScale) * 0.5;

                    long ToSlideX(double pdfX) => Math.Clamp((long)Math.Round((offXPt + pdfX * uniformScale) * PtToEmu), 0L, slideCx);
                    long ToSlideY(double pdfTopY) => Math.Clamp((long)Math.Round((offYPt + (pageSize.HeightPt - pdfTopY) * uniformScale) * PtToEmu), 0L, slideCy);
                    long ToSlideSpan(double ptSpan) => Math.Max(12700L, (long)Math.Round(ptSpan * uniformScale * PtToEmu));

                    double pageMinL = blocks.Count > 0 ? blocks.Min(b => b switch { TablePageBlock tb => tb.Table.LeftX, LinePageBlock lb => lb.Line.Left, ImagePageBlock ib => ib.Image.Left, _ => 36.0 }) : 36.0;
                    double pageMaxR = blocks.Count > 0 ? blocks.Max(b => b switch { TablePageBlock tb => tb.Table.RightX, LinePageBlock lb => lb.Line.Right, ImagePageBlock ib => ib.Image.Right, _ => pageSize.WidthPt - 36.0 }) : pageSize.WidthPt - 36.0;
                    double medianGap = ComputeMedianBlockGap(blocks);

                    int bi = 0;
                    while (bi < blocks.Count)
                    {
                        if (blocks[bi] is ImagePageBlock ib)
                        {
                            long ix = ToSlideX(ib.Image.Left);
                            long iy = ToSlideY(ib.Image.Top);
                            long icx = Math.Min(slideCx - ix, ToSlideSpan(Math.Max(12.0, ib.Image.Right - ib.Image.Left)));
                            long icy = Math.Min(slideCy - iy, ToSlideSpan(Math.Max(12.0, ib.Image.Top - ib.Image.Bottom)));
                            if (icx > 12700 && icy > 12700 && ib.Image.PngBytes.Length > 0)
                                shapeTree.Append(BuildPptxPicture(slidePart, ib.Image.PngBytes, nextShapeId++, ix, iy, icx, icy));
                            bi++;
                        }
                        else if (blocks[bi] is TablePageBlock tb)
                        {
                            long tx = ToSlideX(tb.Table.LeftX);
                            long ty = ToSlideY(tb.Table.TopY);
                            long tcx = Math.Min(slideCx - tx, ToSlideSpan(Math.Max(40.0, tb.Table.RightX - tb.Table.LeftX)));
                            long tcy = Math.Min(slideCy - ty, ToSlideSpan(Math.Max(20.0, tb.Table.TopY - tb.Table.BottomY)));
                            shapeTree.Append(BuildPptxTableFrame(tb.Table, nextShapeId++, tx, ty, tcx, tcy, uniformScale));
                            bi++;
                        }
                        else if (blocks[bi] is LinePageBlock firstLb)
                        {
                            var paraLines = new List<LinePageBlock> { firstLb };
                            int bj = bi + 1;
                            while (bj < blocks.Count && blocks[bj] is LinePageBlock nextLb &&
                                   CanReflowIntoParagraph(paraLines[^1], nextLb, pageMinL, pageMaxR, medianGap))
                            {
                                paraLines.Add(nextLb);
                                bj++;
                            }

                            double minL = paraLines.Min(x => x.Line.Left);
                            double maxR = paraLines.Max(x => x.Line.Right);
                            double maxT = paraLines.Max(x => x.Line.Top);
                            double minB = paraLines.Min(x => x.Line.Bottom);
                            string? bannerHex = paraLines[0].BannerFillHex;
                            if (!string.IsNullOrEmpty(bannerHex))
                            {
                                minL = Math.Min(minL, pageMinL);
                                maxR = Math.Max(maxR, pageMaxR);
                            }

                            double padX = string.IsNullOrEmpty(bannerHex) ? 4.0 : 8.0;
                            double padY = string.IsNullOrEmpty(bannerHex) ? 2.5 : 5.0;
                            long sx = ToSlideX(Math.Max(0, minL - padX));
                            long sy = ToSlideY(Math.Min(pageSize.HeightPt, maxT + padY));
                            long scx = Math.Min(slideCx - sx, ToSlideSpan(Math.Max(36.0, (maxR - minL) + padX * 2.5)));
                            long scy = Math.Min(slideCy - sy, ToSlideSpan(Math.Max(14.0, (maxT - minB) + padY * 2.4)));

                            shapeTree.Append(BuildPptxTextShape(paraLines, bannerHex, pageMinL, pageMaxR, nextShapeId++, sx, sy, scx, scy, uniformScale));
                            bi = bj;
                        }
                        else
                        {
                            bi++;
                        }
                    }

                    slidePart.Slide = new P.Slide(new P.CommonSlideData(shapeTree));
                    slidePart.Slide.Save();

                    string relId = presPart.GetIdOfPart(slidePart);
                    slideIdList.Append(new P.SlideId { Id = nextSlideId++, RelationshipId = relId });
                    exportedCount++;
                }

                if (exportedCount == 0)
                {
                    SlidePart emptySlide = presPart.AddNewPart<SlidePart>();
                    emptySlide.AddPart(blankLayout);
                    emptySlide.Slide = new P.Slide(new P.CommonSlideData(CreateEmptySlideShapeTree()));
                    emptySlide.Slide.Save();
                    slideIdList.Append(new P.SlideId { Id = nextSlideId, RelationshipId = presPart.GetIdOfPart(emptySlide) });
                }

                presPart.Presentation!.Save();
            }

            SafeFile.CommitTempFile(tmpPptx, outputPptxPath);
            AppLogger.Action("Convert", $"Exported {pageIndices.Count} page(s) to PowerPoint '{outputPptxPath}' in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            SafeFile.TryDelete(tmpPptx, "Convert");
        }
    }

    private static (PresentationPart PresPart, SlideLayoutPart BlankLayout) InitializePresentationParts(PresentationDocument presDoc, int slideCx, int slideCy)
    {
        PresentationPart presPart = presDoc.AddPresentationPart();
        SlideMasterPart masterPart = presPart.AddNewPart<SlideMasterPart>();
        SlideLayoutPart layoutPart = masterPart.AddNewPart<SlideLayoutPart>();
        ThemePart themePart = masterPart.AddNewPart<ThemePart>();

        themePart.Theme = BuildMinimalOfficeTheme();
        themePart.Theme.Save();

        layoutPart.SlideLayout = new P.SlideLayout(
            new P.CommonSlideData(CreateEmptySlideShapeTree()))
        { Type = P.SlideLayoutValues.Blank };
        layoutPart.AddPart(masterPart);
        layoutPart.SlideLayout.Save();

        masterPart.SlideMaster = new P.SlideMaster(
            new P.CommonSlideData(CreateEmptySlideShapeTree()),
            new P.ColorMap
            {
                Background1 = A.ColorSchemeIndexValues.Light1,
                Text1 = A.ColorSchemeIndexValues.Dark1,
                Background2 = A.ColorSchemeIndexValues.Light2,
                Text2 = A.ColorSchemeIndexValues.Dark2,
                Accent1 = A.ColorSchemeIndexValues.Accent1,
                Accent2 = A.ColorSchemeIndexValues.Accent2,
                Accent3 = A.ColorSchemeIndexValues.Accent3,
                Accent4 = A.ColorSchemeIndexValues.Accent4,
                Accent5 = A.ColorSchemeIndexValues.Accent5,
                Accent6 = A.ColorSchemeIndexValues.Accent6,
                Hyperlink = A.ColorSchemeIndexValues.Hyperlink,
                FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink
            },
            new P.SlideLayoutIdList(
                new P.SlideLayoutId { Id = 2147483649U, RelationshipId = masterPart.GetIdOfPart(layoutPart) }));
        masterPart.SlideMaster.Save();

        presPart.Presentation = new P.Presentation(
            new P.SlideMasterIdList(
                new P.SlideMasterId { Id = 2147483648U, RelationshipId = presPart.GetIdOfPart(masterPart) }),
            new P.SlideIdList(),
            new P.SlideSize { Cx = slideCx, Cy = slideCy, Type = P.SlideSizeValues.Custom },
            new P.NotesSize { Cx = 6858000L, Cy = 9144000L },
            new P.DefaultTextStyle());
        presPart.Presentation.Save();

        return (presPart, layoutPart);
    }

    private static P.ShapeTree CreateEmptySlideShapeTree() =>
        new(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                new P.NonVisualGroupShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties(new A.TransformGroup(
                new A.Offset { X = 0L, Y = 0L },
                new A.Extents { Cx = 0L, Cy = 0L },
                new A.ChildOffset { X = 0L, Y = 0L },
                new A.ChildExtents { Cx = 0L, Cy = 0L })));

    private static A.Theme BuildMinimalOfficeTheme() =>
        new(
            new A.ThemeElements(
                new A.ColorScheme(
                    new A.Dark1Color(new A.SystemColor { Val = A.SystemColorValues.WindowText, LastColor = "000000" }),
                    new A.Light1Color(new A.SystemColor { Val = A.SystemColorValues.Window, LastColor = "FFFFFF" }),
                    new A.Dark2Color(new A.RgbColorModelHex { Val = "1F2937" }),
                    new A.Light2Color(new A.RgbColorModelHex { Val = "F3F4F6" }),
                    new A.Accent1Color(new A.RgbColorModelHex { Val = "1E3A8A" }),
                    new A.Accent2Color(new A.RgbColorModelHex { Val = "DC2638" }),
                    new A.Accent3Color(new A.RgbColorModelHex { Val = "059669" }),
                    new A.Accent4Color(new A.RgbColorModelHex { Val = "D97706" }),
                    new A.Accent5Color(new A.RgbColorModelHex { Val = "2563EB" }),
                    new A.Accent6Color(new A.RgbColorModelHex { Val = "7C3AED" }),
                    new A.Hyperlink(new A.RgbColorModelHex { Val = "2563EB" }),
                    new A.FollowedHyperlinkColor(new A.RgbColorModelHex { Val = "6D28D9" }))
                { Name = "KoraKagaz" },
                new A.FontScheme(
                    new A.MajorFont(
                        new A.LatinFont { Typeface = "Segoe UI" },
                        new A.EastAsianFont { Typeface = "" },
                        new A.ComplexScriptFont { Typeface = "Nirmala UI" }),
                    new A.MinorFont(
                        new A.LatinFont { Typeface = "Segoe UI" },
                        new A.EastAsianFont { Typeface = "" },
                        new A.ComplexScriptFont { Typeface = "Nirmala UI" }))
                { Name = "KoraKagaz" },
                new A.FormatScheme(
                    new A.FillStyleList(
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor }),
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor }),
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })),
                    new A.LineStyleList(
                        new A.Outline(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })) { Width = 9525 },
                        new A.Outline(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })) { Width = 19050 },
                        new A.Outline(new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })) { Width = 28575 }),
                    new A.EffectStyleList(
                        new A.EffectStyle(new A.EffectList()),
                        new A.EffectStyle(new A.EffectList()),
                        new A.EffectStyle(new A.EffectList())),
                    new A.BackgroundFillStyleList(
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor }),
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor }),
                        new A.SolidFill(new A.SchemeColor { Val = A.SchemeColorValues.PhColor })))
                { Name = "KoraKagaz" }))
        { Name = "KoraKagaz Theme" };

    private static P.Shape BuildPptxTextShape(
        List<LinePageBlock> paraLines,
        string? bannerHex,
        double pageMinL,
        double pageMaxR,
        uint shapeId,
        long x, long y, long cx, long cy,
        double scale)
    {
        bool allowWhite = !string.IsNullOrEmpty(bannerHex) && IsDarkHex(bannerHex);
        var spPr = new P.ShapeProperties(
            new A.Transform2D(
                new A.Offset { X = x, Y = y },
                new A.Extents { Cx = cx, Cy = cy }),
            new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle });
        if (!string.IsNullOrEmpty(bannerHex))
            spPr.Append(new A.SolidFill(new A.RgbColorModelHex { Val = bannerHex.ToUpperInvariant() }));
        else
            spPr.Append(new A.NoFill());

        W.JustificationValues wAlign = DetectLineAlignment(paraLines[0].Line, pageMinL, pageMaxR);
        A.TextAlignmentTypeValues aAlign = wAlign == W.JustificationValues.Center ? A.TextAlignmentTypeValues.Center
            : wAlign == W.JustificationValues.Right ? A.TextAlignmentTypeValues.Right
            : A.TextAlignmentTypeValues.Left;

        var para = new A.Paragraph(new A.ParagraphProperties { Alignment = aAlign });
        for (int li = 0; li < paraLines.Count; li++)
        {
            if (li > 0)
            {
                StyledTextSpan refSpan = paraLines[li - 1].Line.Runs.LastOrDefault() ?? paraLines[li].Line.Runs[0];
                para.Append(CreateDrawingRun(" ", refSpan, scale, allowWhite));
            }
            AppendDrawingRuns(para, paraLines[li].Line.Runs, scale, allowWhite);
        }
        para.Append(new A.EndParagraphRunProperties { Language = "en-US" });

        var textBody = new P.TextBody(
            new A.BodyProperties
            {
                Wrap = A.TextWrappingValues.Square,
                LeftInset = 36000,
                RightInset = 36000,
                TopInset = 14000,
                BottomInset = 14000
            },
            new A.ListStyle(),
            para);

        return new P.Shape(
            new P.NonVisualShapeProperties(
                new P.NonVisualDrawingProperties { Id = shapeId, Name = $"TextBox_{shapeId}" },
                new P.NonVisualShapeDrawingProperties { TextBox = true },
                new P.ApplicationNonVisualDrawingProperties()),
            spPr,
            textBody);
    }

    private static P.Picture BuildPptxPicture(SlidePart slidePart, byte[] pngBytes, uint shapeId, long x, long y, long cx, long cy)
    {
        ImagePart imgPart = slidePart.AddImagePart(ImagePartType.Png);
        using (var ms = new MemoryStream(pngBytes))
            imgPart.FeedData(ms);
        string relId = slidePart.GetIdOfPart(imgPart);

        return new P.Picture(
            new P.NonVisualPictureProperties(
                new P.NonVisualDrawingProperties { Id = shapeId, Name = $"Picture_{shapeId}" },
                new P.NonVisualPictureDrawingProperties(new A.PictureLocks { NoChangeAspect = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.BlipFill(
                new A.Blip { Embed = relId },
                new A.Stretch(new A.FillRectangle())),
            new P.ShapeProperties(
                new A.Transform2D(
                    new A.Offset { X = x, Y = y },
                    new A.Extents { Cx = cx, Cy = cy }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));
    }

    private static P.GraphicFrame BuildPptxTableFrame(DetectedTable table, uint shapeId, long x, long y, long cx, long cy, double scale)
    {
        var aTable = new A.Table(
            new A.TableProperties { FirstRow = true, BandRow = true });

        var grid = new A.TableGrid();
        double rawTotalW = Math.Max(1.0, table.ColXs[^1] - table.ColXs[0]);
        for (int c = 0; c < table.ColCount; c++)
        {
            double frac = Math.Max(0.03, (table.ColXs[c + 1] - table.ColXs[c]) / rawTotalW);
            long colW = Math.Max(127000L, (long)Math.Round(cx * frac));
            grid.Append(new A.GridColumn { Width = colW });
        }
        aTable.Append(grid);

        string borderHex = string.IsNullOrEmpty(table.BorderColorHex) ? "94A3B8" : table.BorderColorHex.ToUpperInvariant();
        int borderEmu = Math.Clamp((int)Math.Round(Math.Max(0.5, table.BorderThicknessPt) * PtToEmu), 6350, 25400);

        for (int r = 0; r < table.RowCount; r++)
        {
            double rowPt = Math.Max(14.0, table.RowYs[r] - table.RowYs[r + 1]);
            long rowH = Math.Max(180000L, (long)Math.Round(rowPt * scale * PtToEmu));
            var tr = new A.TableRow { Height = rowH };

            for (int c = 0; c < table.ColCount; c++)
            {
                TableCellData cell = table.Cells[r, c];
                var tc = new A.TableCell();
                if (cell.IsMergedContinuation)
                {
                    if (c > 0 && !table.Cells[r, c - 1].IsMergedContinuation && table.Cells[r, c - 1].ColSpan > 1)
                        tc.HorizontalMerge = true;
                    else if (r > 0 && table.Cells[r - 1, c].RowSpan > 1)
                        tc.VerticalMerge = true;
                    else
                        tc.HorizontalMerge = true;
                }
                else
                {
                    if (cell.ColSpan > 1) tc.GridSpan = cell.ColSpan;
                    if (cell.RowSpan > 1) tc.RowSpan = cell.RowSpan;
                }

                string? fillHex = !string.IsNullOrEmpty(cell.FillHex) ? cell.FillHex.ToUpperInvariant() : null;
                bool allowWhite = fillHex is not null && IsDarkHex(fillHex);

                var txBody = new A.TextBody(
                    new A.BodyProperties { Wrap = A.TextWrappingValues.Square },
                    new A.ListStyle());

                if (cell.IsMergedContinuation || cell.Lines.Count == 0)
                {
                    txBody.Append(new A.Paragraph(new A.EndParagraphRunProperties { Language = "en-US" }));
                }
                else
                {
                    W.JustificationValues wAlign = DetectTableCellAlignment(cell.Lines, table.ColXs[c], table.ColXs[Math.Min(table.ColXs.Length - 1, c + Math.Max(1, cell.ColSpan))]);
                    A.TextAlignmentTypeValues aAlign = wAlign == W.JustificationValues.Center ? A.TextAlignmentTypeValues.Center
                        : wAlign == W.JustificationValues.Right ? A.TextAlignmentTypeValues.Right
                        : A.TextAlignmentTypeValues.Left;
                    foreach (VisualLine vl in cell.Lines)
                    {
                        var ap = new A.Paragraph(new A.ParagraphProperties { Alignment = aAlign });
                        AppendDrawingRuns(ap, vl.Runs, scale, allowWhite);
                        ap.Append(new A.EndParagraphRunProperties { Language = "en-US" });
                        txBody.Append(ap);
                    }
                }

                var tcPr = new A.TableCellProperties
                {
                    LeftMargin = 45720,
                    RightMargin = 45720,
                    TopMargin = 22860,
                    BottomMargin = 22860,
                    Anchor = A.TextAnchoringTypeValues.Center
                };
                static T MakeBorder<T>(int widthEmu, string hex, bool visible) where T : A.LinePropertiesType, new()
                {
                    var b = new T { Width = widthEmu };
                    if (visible) b.Append(new A.SolidFill(new A.RgbColorModelHex { Val = hex }));
                    else b.Append(new A.NoFill());
                    return b;
                }
                bool drawB = table.IsVectorBordered || cell.HasLeftBorder || cell.HasRightBorder || cell.HasTopBorder || cell.HasBottomBorder;
                tcPr.Append(MakeBorder<A.LeftBorderLineProperties>(borderEmu, borderHex, drawB && (cell.HasLeftBorder || table.IsVectorBordered)));
                tcPr.Append(MakeBorder<A.RightBorderLineProperties>(borderEmu, borderHex, drawB && (cell.HasRightBorder || table.IsVectorBordered)));
                tcPr.Append(MakeBorder<A.TopBorderLineProperties>(borderEmu, borderHex, drawB && (cell.HasTopBorder || table.IsVectorBordered)));
                tcPr.Append(MakeBorder<A.BottomBorderLineProperties>(borderEmu, borderHex, drawB && (cell.HasBottomBorder || table.IsVectorBordered)));
                if (fillHex is not null)
                    tcPr.Append(new A.SolidFill(new A.RgbColorModelHex { Val = fillHex }));

                tc.Append(txBody);
                tc.Append(tcPr);
                tr.Append(tc);
            }
            aTable.Append(tr);
        }

        return new P.GraphicFrame(
            new P.NonVisualGraphicFrameProperties(
                new P.NonVisualDrawingProperties { Id = shapeId, Name = $"Table_{shapeId}" },
                new P.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoGrouping = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.Transform(
                new A.Offset { X = x, Y = y },
                new A.Extents { Cx = cx, Cy = cy }),
            new A.Graphic(
                new A.GraphicData(aTable) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/table" }));
    }

    private static void AppendDrawingRuns(A.Paragraph para, List<StyledTextSpan> runs, double scale, bool allowWhite)
    {
        for (int i = 0; i < runs.Count; i++)
        {
            if (i > 0)
            {
                double gap = runs[i].Left - runs[i - 1].Right;
                double spThresh = Math.Max(runs[i].FontSizePt * 0.16, 1.4);
                if (gap > spThresh && !runs[i - 1].Text.EndsWith(' ') && !runs[i].Text.StartsWith(' '))
                    para.Append(CreateDrawingRun(" ", runs[i], scale, allowWhite));
            }
            para.Append(CreateDrawingRun(runs[i].Text, runs[i], scale, allowWhite));
        }
    }

    private static A.Run CreateDrawingRun(string text, StyledTextSpan style, double scale, bool allowWhite)
    {
        string clean = SanitizeXml(text);
        int fontSize100 = Math.Clamp((int)Math.Round(style.FontSizePt * scale * 100.0), 600, 9600);
        string colorHex = string.IsNullOrWhiteSpace(style.ColorHex) ? "111827" : style.ColorHex.TrimStart('#').ToUpperInvariant();
        if (colorHex.Length != 6 || (!allowWhite && IsNearWhiteHex(colorHex)))
            colorHex = allowWhite ? "FFFFFF" : "111827";

        string fontName = string.IsNullOrWhiteSpace(style.FontName) ? "Segoe UI" : style.FontName;
        var rPr = new A.RunProperties
        {
            Language = "en-US",
            FontSize = fontSize100,
            Bold = style.IsBold,
            Italic = style.IsItalic,
            Underline = style.IsUnderline ? A.TextUnderlineValues.Single : A.TextUnderlineValues.None,
            Dirty = false
        };
        rPr.Append(new A.SolidFill(new A.RgbColorModelHex { Val = colorHex }));
        rPr.Append(new A.LatinFont { Typeface = fontName });
        rPr.Append(new A.ComplexScriptFont { Typeface = PdfOperations.ContainsIndic(clean) ? "Nirmala UI" : fontName });

        return new A.Run(rPr, new A.Text(clean));
    }

    // =======================================================================
    // 2. PDF -> HTML5 (.html) — Semantic Responsive Layout + Exact Font Sizes
    // =======================================================================

    public static async Task ExportToHtmlAsync(
        byte[] pdfBytes,
        string? password,
        string outputHtmlPath,
        IReadOnlyList<int> pageIndices,
        bool useOcrForScanned,
        bool embedImagesBase64 = true,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        string? outDir = Path.GetDirectoryName(outputHtmlPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        string title = Path.GetFileNameWithoutExtension(outputHtmlPath);
        string? assetDir = embedImagesBase64 ? null : Path.Combine(outDir ?? ".", title + "_assets");
        string html = await ConvertPdfToHtmlStringAsync(pdfBytes, password, title, pageIndices, useOcrForScanned, embedImagesBase64, assetDir, progress, ct).ConfigureAwait(false);
        await SafeFile.WriteTextAsync(outputHtmlPath, html, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct: ct).ConfigureAwait(false);
    }

    public static async Task<string> ConvertPdfToHtmlStringAsync(
        byte[] pdfBytes,
        string? password,
        string title,
        IReadOnlyList<int> pageIndices,
        bool useOcrForScanned,
        bool embedImagesBase64 = true,
        string? externalAssetDir = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await Threads.OffTheWindow();
        if (pdfBytes is null || pdfBytes.Length == 0 || pageIndices.Count == 0)
            throw new InvalidOperationException("No PDF pages provided for HTML export.");

        var sw = Stopwatch.StartNew();
        using var engine = OpenForReading(pdfBytes, "html_src.pdf", password, pageIndices);

        var pagesData = new List<(int PageIndex, PdfPageSize Size, List<PageBlock> Blocks)>();

        for (int idx = 0; idx < pageIndices.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            int p = pageIndices[idx];
            if (p < 0 || p >= engine.PageCount) continue;
            progress?.Report($"Analyzing page {p + 1} for HTML ({idx + 1}/{pageIndices.Count})...");

            PdfPageSize sz = engine.PageSizes[p];
            List<PageBlock> blocks = await AnalyzePageStructureAsync(engine, p, useOcrForScanned, ct).ConfigureAwait(false);
            List<PageEmbeddedImage> imgs = engine.GetPageEmbeddedImages(p, skipFullPageBackdrop: blocks.Count > 0);
            foreach (PageEmbeddedImage img in imgs.OrderByDescending(i => i.Top))
            {
                int ins = blocks.FindIndex(b => b.TopY < img.Top);
                if (ins < 0) blocks.Add(new ImagePageBlock(img));
                else blocks.Insert(ins, new ImagePageBlock(img));
            }
            pagesData.Add((p, sz, blocks));
        }

        double medianBodyPt = EstimateBodyFontSizePt(pagesData, 10.5);
        string safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Document" : title);
        var sb = new StringBuilder(16384);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\">");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.AppendLine($"  <title>{safeTitle}</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine("    :root { --page-bg: #ffffff; --canvas-bg: #f3f4f6; --ink: #111827; --border: #cbd5e1; }");
        sb.AppendLine("    * { box-sizing: border-box; }");
        sb.AppendLine("    body { margin: 0; padding: 24px 16px; background: var(--canvas-bg); color: var(--ink); font-family: 'Segoe UI', 'Nirmala UI', Arial, sans-serif; line-height: 1.45; }");
        sb.AppendLine("    .kk-page { max-width: 860px; margin: 0 auto 24px; padding: 40px 44px; background: var(--page-bg); border: 1px solid #e2e8f0; border-radius: 6px; box-shadow: 0 2px 10px rgba(0,0,0,0.05); }");
        sb.AppendLine("    .kk-banner { padding: 8px 12px; border-radius: 4px; margin: 8px 0 12px; }");
        sb.AppendLine("    .kk-p { margin: 0 0 8px; }");
        sb.AppendLine("    h1, h2, h3 { margin: 14px 0 8px; line-height: 1.25; }");
        sb.AppendLine("    table.kk-tbl { width: 100%; border-collapse: collapse; margin: 10px 0 14px; }");
        sb.AppendLine("    table.kk-tbl td, table.kk-tbl th { padding: 5px 8px; vertical-align: middle; }");
        sb.AppendLine("    .kk-img { display: block; max-width: 100%; height: auto; margin: 10px auto; }");
        sb.AppendLine("    @media print { body { background: #fff; padding: 0; } .kk-page { box-shadow: none; border: none; margin: 0; page-break-after: always; } }");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");

        int imgSeq = 0;
        foreach (var (p, sz, blocks) in pagesData)
        {
            sb.AppendLine($"  <section class=\"kk-page\" data-page=\"{p + 1}\">");
            if (blocks.Count == 0)
            {
                sb.AppendLine($"    <p class=\"kk-p\" style=\"color:#64748b;font-size:9.5pt;\">[Page {p + 1} — no text detected]</p>");
                sb.AppendLine("  </section>");
                continue;
            }

            double pageMinL = blocks.Min(b => b switch { TablePageBlock tb => tb.Table.LeftX, LinePageBlock lb => lb.Line.Left, ImagePageBlock ib => ib.Image.Left, _ => 36.0 });
            double pageMaxR = blocks.Max(b => b switch { TablePageBlock tb => tb.Table.RightX, LinePageBlock lb => lb.Line.Right, ImagePageBlock ib => ib.Image.Right, _ => sz.WidthPt - 36.0 });
            double medianGap = ComputeMedianBlockGap(blocks);

            int bi = 0;
            while (bi < blocks.Count)
            {
                if (blocks[bi] is ImagePageBlock ib)
                {
                    if (ib.Image.PngBytes.Length > 0)
                    {
                        imgSeq++;
                        string src;
                        if (embedImagesBase64 || string.IsNullOrEmpty(externalAssetDir))
                        {
                            src = "data:image/png;base64," + Convert.ToBase64String(ib.Image.PngBytes);
                        }
                        else
                        {
                            Directory.CreateDirectory(externalAssetDir);
                            string imgFile = $"p{p + 1}_img{imgSeq}.png";
                            SafeFile.WriteBytes(Path.Combine(externalAssetDir, imgFile), ib.Image.PngBytes);
                            src = $"{Path.GetFileName(externalAssetDir)}/{imgFile}";
                        }
                        int wPx = Math.Clamp((int)Math.Round((ib.Image.Right - ib.Image.Left) * 1.33), 32, 780);
                        sb.AppendLine($"    <img class=\"kk-img\" src=\"{src}\" width=\"{wPx}\" alt=\"Page {p + 1} Figure {imgSeq}\" />");
                    }
                    bi++;
                }
                else if (blocks[bi] is TablePageBlock tb)
                {
                    AppendHtmlTable(sb, tb.Table);
                    bi++;
                }
                else if (blocks[bi] is LinePageBlock firstLb)
                {
                    var paraLines = new List<LinePageBlock> { firstLb };
                    int bj = bi + 1;
                    while (bj < blocks.Count && blocks[bj] is LinePageBlock nextLb &&
                           CanReflowIntoParagraph(paraLines[^1], nextLb, pageMinL, pageMaxR, medianGap))
                    {
                        paraLines.Add(nextLb);
                        bj++;
                    }

                    string? bannerHex = paraLines[0].BannerFillHex;
                    bool allowWhite = !string.IsNullOrEmpty(bannerHex) && IsDarkHex(bannerHex);
                    double avgPt = paraLines.SelectMany(x => x.Line.Runs).DefaultIfEmpty().Average(r => r?.FontSizePt ?? medianBodyPt);
                    bool allBold = paraLines.SelectMany(x => x.Line.Runs).All(r => r.IsBold || string.IsNullOrWhiteSpace(r.Text));
                    W.JustificationValues align = DetectLineAlignment(paraLines[0].Line, pageMinL, pageMaxR);
                    string alignCss = align == W.JustificationValues.Center ? "center" : align == W.JustificationValues.Right ? "right" : "left";

                    string tag = DetermineHtmlHeadingTag(avgPt, medianBodyPt, allBold, paraLines.Count);
                    var styleCss = new StringBuilder();
                    styleCss.Append($"text-align:{alignCss};");
                    if (!string.IsNullOrEmpty(bannerHex))
                        styleCss.Append($"background-color:#{bannerHex};");

                    string cls = !string.IsNullOrEmpty(bannerHex) ? "kk-banner" : "kk-p";
                    sb.Append($"    <{tag} class=\"{cls}\" style=\"{styleCss}\">");
                    for (int li = 0; li < paraLines.Count; li++)
                    {
                        if (li > 0) sb.Append(' ');
                        AppendHtmlLineRuns(sb, paraLines[li].Line.Runs, allowWhite);
                    }
                    sb.AppendLine($"</{tag}>");
                    bi = bj;
                }
                else
                {
                    bi++;
                }
            }

            sb.AppendLine("  </section>");
        }

        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        AppLogger.Action("Convert", $"Exported {pagesData.Count} page(s) to semantic HTML5 in {sw.ElapsedMilliseconds}ms");
        return sb.ToString();
    }

    private static string DetermineHtmlHeadingTag(double avgPt, double medianBodyPt, bool allBold, int lineCount)
    {
        if (lineCount > 2) return "p";
        if (avgPt >= medianBodyPt * 1.45) return "h1";
        if (avgPt >= medianBodyPt * 1.22 || (allBold && avgPt >= medianBodyPt * 1.12)) return "h2";
        if (allBold && avgPt >= medianBodyPt * 1.02) return "h3";
        return "p";
    }

    private static void AppendHtmlLineRuns(StringBuilder sb, List<StyledTextSpan> runs, bool allowWhite)
    {
        for (int i = 0; i < runs.Count; i++)
        {
            if (i > 0)
            {
                double gap = runs[i].Left - runs[i - 1].Right;
                double spThresh = Math.Max(runs[i].FontSizePt * 0.16, 1.4);
                if (gap > spThresh && !runs[i - 1].Text.EndsWith(' ') && !runs[i].Text.StartsWith(' '))
                    sb.Append(' ');
            }
            StyledTextSpan r = runs[i];
            string color = string.IsNullOrWhiteSpace(r.ColorHex) ? "111827" : r.ColorHex.TrimStart('#').ToUpperInvariant();
            if (color.Length != 6 || (!allowWhite && IsNearWhiteHex(color)))
                color = allowWhite ? "FFFFFF" : "111827";

            var st = new StringBuilder();
            st.Append(CultureInfo.InvariantCulture, $"font-size:{Math.Clamp(r.FontSizePt, 6.5, 48.0):0.#}pt;color:#{color};");
            if (r.IsBold) st.Append("font-weight:700;");
            if (r.IsItalic) st.Append("font-style:italic;");
            if (r.IsUnderline) st.Append("text-decoration:underline;");
            if (!string.IsNullOrWhiteSpace(r.FontName))
            {
                string safeFont = WebUtility.HtmlEncode(r.FontName.Replace("'", ""));
                st.Append($"font-family:'{safeFont}',sans-serif;");
            }
            sb.Append($"<span style=\"{st}\">{WebUtility.HtmlEncode(r.Text)}</span>");
        }
    }

    private static void AppendHtmlTable(StringBuilder sb, DetectedTable table)
    {
        string borderHex = string.IsNullOrEmpty(table.BorderColorHex) ? "CBD5E1" : table.BorderColorHex.ToUpperInvariant();
        sb.AppendLine("    <table class=\"kk-tbl\">");
        for (int r = 0; r < table.RowCount; r++)
        {
            sb.AppendLine("      <tr>");
            for (int c = 0; c < table.ColCount; c++)
            {
                TableCellData cell = table.Cells[r, c];
                if (cell.IsMergedContinuation) continue;
                string tag = r == 0 ? "th" : "td";
                var attrs = new StringBuilder();
                if (cell.ColSpan > 1) attrs.Append($" colspan=\"{cell.ColSpan}\"");
                if (cell.RowSpan > 1) attrs.Append($" rowspan=\"{cell.RowSpan}\"");

                string? fillHex = !string.IsNullOrEmpty(cell.FillHex) ? cell.FillHex.ToUpperInvariant() : null;
                bool allowWhite = fillHex is not null && IsDarkHex(fillHex);
                W.JustificationValues align = DetectTableCellAlignment(cell.Lines, table.ColXs[c], table.ColXs[Math.Min(table.ColXs.Length - 1, c + Math.Max(1, cell.ColSpan))]);
                string alignCss = align == W.JustificationValues.Center ? "center" : align == W.JustificationValues.Right ? "right" : "left";

                var css = new StringBuilder($"text-align:{alignCss};");
                if (table.IsVectorBordered || cell.HasTopBorder || cell.HasBottomBorder || cell.HasLeftBorder || cell.HasRightBorder)
                    css.Append($"border:1px solid #{borderHex};");
                else
                    css.Append("border-bottom:1px solid #e2e8f0;");
                if (fillHex is not null) css.Append($"background-color:#{fillHex};");

                sb.Append($"        <{tag}{attrs} style=\"{css}\">");
                for (int li = 0; li < cell.Lines.Count; li++)
                {
                    if (li > 0) sb.Append("<br/>");
                    AppendHtmlLineRuns(sb, cell.Lines[li].Runs, allowWhite);
                }
                sb.AppendLine($"</{tag}>");
            }
            sb.AppendLine("      </tr>");
        }
        sb.AppendLine("    </table>");
    }

    // =======================================================================
    // 3. PDF -> Markdown (.md) — Heading Hierarchy, Inline Styles & GFM Tables
    // =======================================================================

    public static async Task ExportToMarkdownAsync(
        byte[] pdfBytes,
        string? password,
        string outputMdPath,
        IReadOnlyList<int> pageIndices,
        bool useOcrForScanned,
        bool extractImagesNextToMd = false,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        string? outDir = Path.GetDirectoryName(outputMdPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        string stem = Path.GetFileNameWithoutExtension(outputMdPath);
        string? assetDir = extractImagesNextToMd ? Path.Combine(outDir ?? ".", stem + "_assets") : null;

        string md = await ConvertPdfToMarkdownStringAsync(pdfBytes, password, pageIndices, useOcrForScanned, assetDir, progress, ct).ConfigureAwait(false);
        await SafeFile.WriteTextAsync(outputMdPath, md, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct: ct).ConfigureAwait(false);
    }

    public static async Task<string> ConvertPdfToMarkdownStringAsync(
        byte[] pdfBytes,
        string? password,
        IReadOnlyList<int> pageIndices,
        bool useOcrForScanned,
        string? externalAssetDir = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await Threads.OffTheWindow();
        if (pdfBytes is null || pdfBytes.Length == 0 || pageIndices.Count == 0)
            throw new InvalidOperationException("No PDF pages provided for Markdown export.");

        var sw = Stopwatch.StartNew();
        using var engine = OpenForReading(pdfBytes, "md_src.pdf", password, pageIndices);

        var pagesData = new List<(int PageIndex, PdfPageSize Size, List<PageBlock> Blocks)>();

        for (int idx = 0; idx < pageIndices.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            int p = pageIndices[idx];
            if (p < 0 || p >= engine.PageCount) continue;
            progress?.Report($"Analyzing page {p + 1} for Markdown ({idx + 1}/{pageIndices.Count})...");

            PdfPageSize sz = engine.PageSizes[p];
            List<PageBlock> blocks = await AnalyzePageStructureAsync(engine, p, useOcrForScanned, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(externalAssetDir))
            {
                List<PageEmbeddedImage> imgs = engine.GetPageEmbeddedImages(p, skipFullPageBackdrop: blocks.Count > 0);
                foreach (PageEmbeddedImage img in imgs.OrderByDescending(i => i.Top))
                {
                    int ins = blocks.FindIndex(b => b.TopY < img.Top);
                    if (ins < 0) blocks.Add(new ImagePageBlock(img));
                    else blocks.Insert(ins, new ImagePageBlock(img));
                }
            }
            pagesData.Add((p, sz, blocks));
        }

        double medianBodyPt = EstimateBodyFontSizePt(pagesData, 10.5);
        var sb = new StringBuilder(8192);
        int imgSeq = 0;

        for (int pi = 0; pi < pagesData.Count; pi++)
        {
            var (p, sz, blocks) = pagesData[pi];
            if (pi > 0)
            {
                sb.AppendLine();
                sb.AppendLine("---");
                sb.AppendLine();
            }

            if (blocks.Count == 0)
            {
                sb.AppendLine($"<!-- Page {p + 1}: no text detected -->");
                continue;
            }

            double pageMinL = blocks.Min(b => b switch { TablePageBlock tb => tb.Table.LeftX, LinePageBlock lb => lb.Line.Left, ImagePageBlock ib => ib.Image.Left, _ => 36.0 });
            double pageMaxR = blocks.Max(b => b switch { TablePageBlock tb => tb.Table.RightX, LinePageBlock lb => lb.Line.Right, ImagePageBlock ib => ib.Image.Right, _ => sz.WidthPt - 36.0 });
            double medianGap = ComputeMedianBlockGap(blocks);

            int bi = 0;
            while (bi < blocks.Count)
            {
                if (blocks[bi] is ImagePageBlock ib)
                {
                    if (!string.IsNullOrEmpty(externalAssetDir) && ib.Image.PngBytes.Length > 0)
                    {
                        imgSeq++;
                        Directory.CreateDirectory(externalAssetDir);
                        string imgFile = $"p{p + 1}_img{imgSeq}.png";
                        SafeFile.WriteBytes(Path.Combine(externalAssetDir, imgFile), ib.Image.PngBytes);
                        sb.AppendLine($"![Page {p + 1} Figure {imgSeq}]({Path.GetFileName(externalAssetDir)}/{imgFile})");
                        sb.AppendLine();
                    }
                    bi++;
                }
                else if (blocks[bi] is TablePageBlock tb)
                {
                    AppendMarkdownTable(sb, tb.Table);
                    sb.AppendLine();
                    bi++;
                }
                else if (blocks[bi] is LinePageBlock firstLb)
                {
                    var paraLines = new List<LinePageBlock> { firstLb };
                    int bj = bi + 1;
                    while (bj < blocks.Count && blocks[bj] is LinePageBlock nextLb &&
                           CanReflowIntoParagraph(paraLines[^1], nextLb, pageMinL, pageMaxR, medianGap))
                    {
                        paraLines.Add(nextLb);
                        bj++;
                    }

                    double avgPt = paraLines.SelectMany(x => x.Line.Runs).DefaultIfEmpty().Average(r => r?.FontSizePt ?? medianBodyPt);
                    bool allBold = paraLines.SelectMany(x => x.Line.Runs).All(r => r.IsBold || string.IsNullOrWhiteSpace(r.Text));
                    string plain = string.Join(" ", paraLines.Select(x => x.Line.PlainText)).Trim();
                    if (string.IsNullOrEmpty(plain)) { bi = bj; continue; }

                    string? headingPrefix = null;
                    if (paraLines.Count <= 2)
                    {
                        if (avgPt >= medianBodyPt * 1.45) headingPrefix = "# ";
                        else if (avgPt >= medianBodyPt * 1.22 || (!string.IsNullOrEmpty(paraLines[0].BannerFillHex) && allBold)) headingPrefix = "## ";
                        else if (allBold && avgPt >= medianBodyPt * 1.05 && plain.Length <= 110) headingPrefix = "### ";
                    }

                    if (headingPrefix is not null)
                    {
                        sb.AppendLine(headingPrefix + plain);
                        sb.AppendLine();
                    }
                    else if (plain.StartsWith("• ", StringComparison.Ordinal) || plain.StartsWith("▪ ", StringComparison.Ordinal) || plain.StartsWith("– ", StringComparison.Ordinal))
                    {
                        sb.AppendLine("- " + FormatMarkdownLineRuns(paraLines, stripLeadingBullet: true));
                    }
                    else
                    {
                        sb.AppendLine(FormatMarkdownLineRuns(paraLines, stripLeadingBullet: false));
                        sb.AppendLine();
                    }
                    bi = bj;
                }
                else
                {
                    bi++;
                }
            }
        }

        AppLogger.Action("Convert", $"Exported {pagesData.Count} page(s) to Markdown in {sw.ElapsedMilliseconds}ms");
        return sb.ToString().TrimEnd() + "\n";
    }

    /// <summary>
    /// Renders pre-analyzed page blocks into token-efficient compact Markdown for the AI Privacy Firewall and Local MCP Server
    /// (preserving headings, pipe tables, lists, and reflowed paragraphs while summarizing non-text visual figures).
    /// </summary>
    internal static string RenderPageBlocksToCompactMarkdown(
        PdfPageSize sz,
        List<PageBlock> blocks,
        double medianBodyPt = 10.5,
        int visualFigureCount = 0,
        string? visualFigureSummary = null,
        int pageNumber1Based = 1)
    {
        var sb = new StringBuilder(2048);
        if (blocks.Count > 0)
        {
            double pageMinL = blocks.Min(b => b switch { TablePageBlock tb => tb.Table.LeftX, LinePageBlock lb => lb.Line.Left, ImagePageBlock ib => ib.Image.Left, _ => 36.0 });
            double pageMaxR = blocks.Max(b => b switch { TablePageBlock tb => tb.Table.RightX, LinePageBlock lb => lb.Line.Right, ImagePageBlock ib => ib.Image.Right, _ => sz.WidthPt - 36.0 });
            double medianGap = ComputeMedianBlockGap(blocks);

            int bi = 0;
            while (bi < blocks.Count)
            {
                if (blocks[bi] is TablePageBlock tb)
                {
                    AppendCompactTable(sb, tb.Table);
                    sb.AppendLine();
                    bi++;
                }
                else if (blocks[bi] is LinePageBlock firstLb)
                {
                    var paraLines = new List<LinePageBlock> { firstLb };
                    int bj = bi + 1;
                    while (bj < blocks.Count && blocks[bj] is LinePageBlock nextLb &&
                           CanReflowIntoParagraph(paraLines[^1], nextLb, pageMinL, pageMaxR, medianGap))
                    {
                        paraLines.Add(nextLb);
                        bj++;
                    }

                    double avgPt = paraLines.SelectMany(x => x.Line.Runs).DefaultIfEmpty().Average(r => r?.FontSizePt ?? medianBodyPt);
                    bool allBold = paraLines.SelectMany(x => x.Line.Runs).All(r => r.IsBold || string.IsNullOrWhiteSpace(r.Text));
                    string plain = TextQualitySanitizer.SanitizeForConsumption(string.Join(" ", paraLines.Select(x => x.Line.PlainText)), healLineHyphens: true);
                    if (string.IsNullOrEmpty(plain)) { bi = bj; continue; }

                    string? headingPrefix = null;
                    if (paraLines.Count <= 2)
                    {
                        if (avgPt >= medianBodyPt * 1.45) headingPrefix = "# ";
                        else if (avgPt >= medianBodyPt * 1.22 || (!string.IsNullOrEmpty(paraLines[0].BannerFillHex) && allBold)) headingPrefix = "## ";
                        else if (allBold && avgPt >= medianBodyPt * 1.05 && plain.Length <= 110) headingPrefix = "### ";
                    }

                    if (headingPrefix is not null)
                    {
                        sb.AppendLine(headingPrefix + plain);
                        sb.AppendLine();
                    }
                    else if (plain.StartsWith("• ", StringComparison.Ordinal) || plain.StartsWith("▪ ", StringComparison.Ordinal) || plain.StartsWith("– ", StringComparison.Ordinal) || plain.StartsWith("- ", StringComparison.Ordinal))
                    {
                        sb.AppendLine("- " + plain.TrimStart('•', '▪', '–', '-', ' '));
                    }
                    else
                    {
                        sb.AppendLine(plain);
                        sb.AppendLine();
                    }
                    bi = bj;
                }
                else
                {
                    bi++;
                }
            }
        }

        if (visualFigureCount > 0)
        {
            string dimNote = string.IsNullOrWhiteSpace(visualFigureSummary) ? string.Empty : $" ({visualFigureSummary})";
            sb.AppendLine($"> [Embedded Visual: {Words.N(visualFigureCount, "picture")}{dimNote}]");
        }

        return TextQualitySanitizer.SanitizeForConsumption(sb.ToString(), healLineHyphens: true);
    }

    private static string FormatMarkdownLineRuns(List<LinePageBlock> paraLines, bool stripLeadingBullet)
    {
        var sb = new StringBuilder();
        bool stripped = !stripLeadingBullet;
        for (int li = 0; li < paraLines.Count; li++)
        {
            if (li > 0 && sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            List<StyledTextSpan> runs = paraLines[li].Line.Runs;
            for (int ri = 0; ri < runs.Count; ri++)
            {
                if (ri > 0)
                {
                    double gap = runs[ri].Left - runs[ri - 1].Right;
                    double spThresh = Math.Max(runs[ri].FontSizePt * 0.16, 1.4);
                    if (gap > spThresh && sb.Length > 0 && sb[^1] != ' ' && !runs[ri].Text.StartsWith(' '))
                        sb.Append(' ');
                }
                string txt = runs[ri].Text;
                if (!stripped)
                {
                    txt = txt.TrimStart('•', '▪', '–', ' ', '\t');
                    stripped = true;
                    if (txt.Length == 0) continue;
                }
                string core = txt.Trim();
                if (core.Length == 0) { sb.Append(txt); continue; }
                string lead = txt[..txt.IndexOf(core, StringComparison.Ordinal)];
                string trail = txt[(txt.IndexOf(core, StringComparison.Ordinal) + core.Length)..];
                sb.Append(lead);
                if (runs[ri].IsBold && runs[ri].IsItalic) sb.Append($"***{core}***");
                else if (runs[ri].IsBold) sb.Append($"**{core}**");
                else if (runs[ri].IsItalic) sb.Append($"*{core}*");
                else sb.Append(core);
                sb.Append(trail);
            }
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// A table for AI use: no padding, and columns and rows without any text are left out. They cost tokens and say nothing.
    /// </summary>
    internal static void AppendCompactTable(StringBuilder sb, DetectedTable table)
    {
        string Text(int r, int c) => table.Cells[r, c] is { IsMergedContinuation: false } cell
            ? System.Text.RegularExpressions.Regex.Replace(cell.SingleLineText, @"\s+", " ").Trim().Replace("|", "\\|") : string.Empty;
        List<int> cols = [.. Enumerable.Range(0, table.ColCount).Where(c => Enumerable.Range(0, table.RowCount).Any(r => Text(r, c).Length > 0))];
        if (cols.Count == 0) return;
        bool first = true;
        for (int r = 0; r < table.RowCount; r++)
        {
            string row = "|" + string.Concat(cols.Select(c => Text(r, c) + "|"));
            if (row.Length == cols.Count + 1) continue;
            sb.AppendLine(row);
            if (first) sb.Append('|').AppendLine(string.Concat(Enumerable.Repeat("-|", cols.Count)));
            first = false;
        }
    }

    private static void AppendMarkdownTable(StringBuilder sb, DetectedTable table)
    {
        if (table.RowCount == 0 || table.ColCount == 0) return;
        static string EscCell(string s) => (s ?? string.Empty).Replace("|", "\\|").Replace("\r", "").Replace("\n", "<br/>").Trim();

        for (int r = 0; r < table.RowCount; r++)
        {
            sb.Append('|');
            for (int c = 0; c < table.ColCount; c++)
            {
                TableCellData cell = table.Cells[r, c];
                string val = cell.IsMergedContinuation ? string.Empty : EscCell(cell.SingleLineText);
                sb.Append(' ').Append(val).Append(" |");
            }
            sb.AppendLine();

            if (r == 0)
            {
                sb.Append('|');
                for (int c = 0; c < table.ColCount; c++)
                {
                    W.JustificationValues al = table.RowCount > 1
                        ? DetectTableCellAlignment(table.Cells[1, c].Lines, table.ColXs[c], table.ColXs[Math.Min(table.ColXs.Length - 1, c + 1)])
                        : W.JustificationValues.Left;
                    sb.Append(al == W.JustificationValues.Right ? " ---: |" : al == W.JustificationValues.Center ? " :---: |" : " --- |");
                }
                sb.AppendLine();
            }
        }
    }

    /// <summary>
    /// Estimates the document's baseline body font size using character-weighted font-size buckets across
    /// both paragraph lines and table cells, preventing 1-2 line pages or title-heavy layouts from treating
    /// headings as body text.
    /// </summary>
    private static double EstimateBodyFontSizePt(
        IReadOnlyList<(int PageIndex, PdfPageSize Size, List<PageBlock> Blocks)> pagesData,
        double fallback)
    {
        var buckets = new Dictionary<int, int>(); // key = (int)Math.Round(pt * 2.0) => 0.5pt resolution
        int totalChars = 0;
        int bodyRangeChars = 0;

        void AccumulateRuns(IReadOnlyList<StyledTextSpan> runs)
        {
            foreach (StyledTextSpan r in runs)
            {
                int len = r.Text.Trim().Length;
                if (len <= 0 || r.FontSizePt < 5.0 || r.FontSizePt > 96.0) continue;
                int key = (int)Math.Round(r.FontSizePt * 2.0);
                buckets[key] = buckets.GetValueOrDefault(key) + len;
                totalChars += len;
                if (r.FontSizePt is >= 7.5 and <= 13.5)
                    bodyRangeChars += len;
            }
        }

        foreach (var (_, _, blocks) in pagesData)
        {
            foreach (PageBlock b in blocks)
            {
                if (b is LinePageBlock lb)
                {
                    AccumulateRuns(lb.Line.Runs);
                }
                else if (b is TablePageBlock tb)
                {
                    for (int r = 0; r < tb.Table.RowCount; r++)
                    {
                        for (int c = 0; c < tb.Table.ColCount; c++)
                        {
                            TableCellData cell = tb.Table.Cells[r, c];
                            if (cell.IsMergedContinuation) continue;
                            foreach (VisualLine vl in cell.Lines)
                                AccumulateRuns(vl.Runs);
                        }
                    }
                }
            }
        }

        if (totalChars == 0 || buckets.Count == 0) return fallback;

        // Prefer the dominant body-range font size (7.5..13.5 pt) whenever body text exists
        if (bodyRangeChars >= Math.Max(6, totalChars / 5))
        {
            int bestKey = -1, bestWeight = -1;
            foreach (var kv in buckets)
            {
                double pt = kv.Key * 0.5;
                if (pt < 7.5 || pt > 13.5) continue;
                if (kv.Value > bestWeight || (kv.Value == bestWeight && kv.Key < bestKey))
                {
                    bestWeight = kv.Value;
                    bestKey = kv.Key;
                }
            }
            if (bestKey > 0) return bestKey * 0.5;
        }

        // Fallback: character-weighted lower median, capped at 12pt so cover-page titles still classify as headings
        int target = (totalChars - 1) / 2;
        int acc = 0;
        foreach (var kv in buckets.OrderBy(k => k.Key))
        {
            acc += kv.Value;
            if (acc > target)
                return Math.Min(12.0, kv.Key * 0.5);
        }
        return fallback;
    }
}
