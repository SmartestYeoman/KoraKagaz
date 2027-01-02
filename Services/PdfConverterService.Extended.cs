using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using Rect = System.Windows.Rect;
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
        CancellationToken ct = default,
        ICollection<int>? stayedPictures = null)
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
            using (var drawings = new PdfOperations.PageDrawings(engine.RawBytes, password))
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

                    SlidePart slidePart = presPart.AddNewPart<SlidePart>();
                    slidePart.AddPart(blankLayout);
                    var shapeTree = CreateEmptySlideShapeTree();
                    // One file has one slide size; a page of another size is fitted into it
                    double scale = Math.Min(slideCx / PtToEmu / Math.Max(1.0, pageSize.WidthPt), slideCy / PtToEmu / Math.Max(1.0, pageSize.HeightPt));
                    var slide = new Slide(slidePart, shapeTree, scale, (slideCx / PtToEmu - pageSize.WidthPt * scale) / 2, (slideCy / PtToEmu - pageSize.HeightPt * scale) / 2);
                    List<PageEmbeddedImage> pictures = PicturesOf(engine, drawings, p, ref blocks, looks: true);
                    NotePicture(stayedPictures, engine, p, blocks);
                    FillSlide(slide, blocks, pictures, pageSize.HeightPt);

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

    private static P.Picture BuildPptxPicture(SlidePart slidePart, byte[] file, uint shapeId, long x, long y, long cx, long cy)
    {
        ImagePart imgPart = slidePart.AddImagePart(PdfiumPicture.IsJpeg(file) ? ImagePartType.Jpeg : ImagePartType.Png);
        using (var ms = new MemoryStream(file))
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
        CancellationToken ct = default,
        ICollection<int>? stayedPictures = null)
    {
        string? outDir = Path.GetDirectoryName(outputHtmlPath);
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        string title = Path.GetFileNameWithoutExtension(outputHtmlPath);
        string? assetDir = embedImagesBase64 ? null : Path.Combine(outDir ?? ".", title + "_assets");
        string html = await ConvertPdfToHtmlStringAsync(pdfBytes, password, title, pageIndices, useOcrForScanned, embedImagesBase64, assetDir, progress, ct, stayedPictures).ConfigureAwait(false);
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
        CancellationToken ct = default,
        ICollection<int>? stayedPictures = null)
    {
        await Threads.OffTheWindow();
        if (pdfBytes is null || pdfBytes.Length == 0 || pageIndices.Count == 0)
            throw new InvalidOperationException("No PDF pages provided for HTML export.");

        var sw = Stopwatch.StartNew();
        using var engine = OpenForReading(pdfBytes, "html_src.pdf", password, pageIndices);

        using var drawings = new PdfOperations.PageDrawings(engine.RawBytes, password);
        var pagesData = new List<(int PageIndex, PdfPageSize Size, List<PageBlock> Blocks)>();
        var pictures = new Dictionary<int, List<PageEmbeddedImage>>();

        for (int idx = 0; idx < pageIndices.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            int p = pageIndices[idx];
            if (p < 0 || p >= engine.PageCount) continue;
            progress?.Report($"Analyzing page {p + 1} for HTML ({idx + 1}/{pageIndices.Count})...");

            List<PageBlock> blocks = await AnalyzePageStructureAsync(engine, p, useOcrForScanned, ct).ConfigureAwait(false);
            pictures[p] = PicturesOf(engine, drawings, p, ref blocks, looks: true);
            NotePicture(stayedPictures, engine, p, blocks);
            pagesData.Add((p, engine.PageSizes[p], blocks));
        }

        double medianBodyPt = EstimateBodyFontSizePt(pagesData, 10.5);
        string safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Document" : title);
        var sb = new StringBuilder(16384);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine($"<html lang=\"{(pagesData.Any(d => LinesOf(d.Blocks).Any(l => l.Runs.Exists(r => PdfOperations.ContainsIndic(r.Text)))) ? "hi" : "en")}\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\">");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.AppendLine($"  <title>{safeTitle}</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine(WebStyle);
        foreach (var (w, h) in pagesData.Select(d => ((int)Math.Round(d.Size.WidthPt), (int)Math.Round(d.Size.HeightPt))).Distinct())
            sb.AppendLine($"@page p{w}x{h} {{ size: {w}pt {h}pt; margin: 0; }}");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");

        int imgSeq = 0;
        string Source(int page, PageEmbeddedImage image)
        {
            imgSeq++;
            if (embedImagesBase64 || string.IsNullOrEmpty(externalAssetDir)) return $"data:{image.MediaType};base64," + Convert.ToBase64String(image.FileBytes);
            Directory.CreateDirectory(externalAssetDir);
            string file = $"p{page + 1}_img{imgSeq}.{image.Extension}";
            SafeFile.WriteBytes(Path.Combine(externalAssetDir, file), image.FileBytes);
            return $"{Uri.EscapeDataString(Path.GetFileName(externalAssetDir))}/{file}";
        }
        foreach (var (p, sz, blocks) in pagesData)
            AppendWebPage(sb, p, sz, blocks, pictures[p], medianBodyPt, i => Source(p, i), i => engine.Seals.FirstOrDefault(s => ReferenceEquals(s.Look, i)).Text is { Length: > 0 } seal ? seal : $"Picture on page {p + 1}");

        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        AppLogger.Action("Convert", $"Exported {pagesData.Count} page(s) as a web page in {sw.ElapsedMilliseconds}ms");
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

        using var drawings = new PdfOperations.PageDrawings(engine.RawBytes, password);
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
                // Charts and drawn logos count as pictures; rules and coloured grounds say nothing without the page
                Rect[] words = [.. blocks.OfType<LinePageBlock>().Select(l => new Rect(l.Line.Left, sz.HeightPt - l.Line.Top, Math.Max(1, l.Line.Right - l.Line.Left), l.Line.Height))];
                List<PageEmbeddedImage> imgs = PicturesOf(engine, drawings, p, ref blocks);
                imgs = [.. imgs.Where(i => !i.IsDrawing || i.Right - i.Left > 40 && i.Top - i.Bottom > 40
                    && LooksOf(i, [.. words.Where(w => w.Left < i.Right && w.Right > i.Left && w.Top < sz.HeightPt - i.Bottom && w.Bottom > sz.HeightPt - i.Top).Select(w => new Rect(w.X - i.Left, w.Y - (sz.HeightPt - i.Top), w.Width, w.Height))]) is not (true, true))];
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
                    if (!string.IsNullOrEmpty(externalAssetDir) && ib.Image.FileBytes.Length > 0)
                    {
                        imgSeq++;
                        Directory.CreateDirectory(externalAssetDir);
                        string imgFile = $"p{p + 1}_img{imgSeq}.{ib.Image.Extension}";
                        SafeFile.WriteBytes(Path.Combine(externalAssetDir, imgFile), ib.Image.FileBytes);
                        sb.AppendLine($"![Page {p + 1} Figure {imgSeq}]({Uri.EscapeDataString(Path.GetFileName(externalAssetDir))}/{imgFile})");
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
                    else if (IsListLine(plain))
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
                    else if (IsListLine(plain))
                    {
                        sb.AppendLine("- " + plain[1..].TrimStart());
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

    /// <summary>A dash before a number is a minus, not the sign of a list.</summary>
    private static bool IsListLine(string line) =>
        line.Length > 2 && line[1] == ' ' && (line[0] is '•' or '▪' || line[0] is '–' or '-' && !System.Text.RegularExpressions.Regex.IsMatch(line, @"^.\s+(₹|Rs\.?|INR|\$)?\s*[\d.,]+"));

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
                    if (VisualLine.SpaceBetween(runs[ri - 1], runs[ri]))
                        sb.Append(' ');
                }
                string txt = runs[ri].Text;
                if (!stripped)
                {
                    txt = txt.TrimStart();
                    if (txt.Length == 0) continue;
                    if (txt[0] is '•' or '▪' or '–' or '-') txt = txt[1..].TrimStart(); // only the sign of the list: "• -45,000" keeps its minus
                    stripped = true;
                    if (txt.Length == 0) continue;
                }
                string core = txt.Trim();
                if (core.Length == 0) { sb.Append(txt); continue; }
                string lead = txt[..txt.IndexOf(core, StringComparison.Ordinal)];
                string trail = txt[(txt.IndexOf(core, StringComparison.Ordinal) + core.Length)..];
                sb.Append(lead);
                if (runs[ri].IsStruck) core = $"~~{core}~~";
                if (runs[ri].Url is { } url) core = $"[{core}]({url})";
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
