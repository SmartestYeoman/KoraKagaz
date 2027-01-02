using System.IO;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace KoraKagaz;

/// <summary>A slide that looks like the page: every paragraph, table and picture stands where the PDF has it, as text that can be edited.</summary>
public static partial class PdfConverterService
{
    /// <summary>With an exact line height PowerPoint puts four fifths above the line the letters stand on.</summary>
    private const double SlideAbove = 0.8;

    private sealed class Slide(SlidePart part, P.ShapeTree tree, double scale, double offX, double offY)
    {
        private uint _next = 2;
        private readonly Dictionary<string, string> _links = [];
        public readonly double Scale = scale;
        public SlidePart Part => part;
        public uint NextId() => _next++;
        public long X(double pt) => Emu(offX + pt * Scale);
        public long Y(double pt) => Emu(offY + pt * Scale);
        public long Long(double pt) => Math.Max(1, Emu(pt * Scale));
        public int Size(double pt) => Math.Clamp((int)Math.Round(pt * Scale * 100), 100, 400000);
        public void Add(OpenXmlElement shape) => tree.Append(shape);
        public string Link(string url) => _links.TryGetValue(url, out string? id) ? id : _links[url] = part.AddHyperlinkRelationship(new Uri(url), true).Id;
    }

    private static void FillSlide(Slide slide, List<PageBlock> blocks, List<PageEmbeddedImage> pictures, double pageHeight)
    {
        void Put(bool onTop)
        {
            foreach (PageEmbeddedImage img in pictures.Where(i => i.FileBytes.Length > 0 && i.OnTop == onTop))
                slide.Add(BuildPptxPicture(slide.Part, img.FileBytes, slide.NextId(), slide.X(img.Left), slide.Y(pageHeight - img.Top), slide.Long(img.Right - img.Left), slide.Long(img.Top - img.Bottom)));
        }
        Put(onTop: false);
        // A watermark stands behind the text, or it would cover it
        foreach (StyledTextSpan s in TurnedOn(blocks))
        {
            (double x, double y, double wide, double high) = TurnedBox(s, pageHeight);
            slide.Add(TextShape(slide, x, y, wide, high, [SlideParagraph(slide, RunsOf([s with { Left = 0, Right = wide }], spread: false), high, W.JustificationValues.Center, onDark: true)], wraps: false, s.Turn));
        }
        foreach (var (table, text) in Placed(blocks, pageHeight))
        {
            if (table is not null) slide.Add(SlideTable(slide, table, pageHeight));
            else if (text!.Lines.Count == 1) AddLine(slide, text);
            else AddParagraph(slide, text);
        }
        Put(onTop: true);
    }

    /// <summary>One line; its parts on both sides of a wide gap each get a box of their own.</summary>
    private static void AddLine(Slide slide, PlacedText text)
    {
        List<StyledTextSpan> runs = text.Lines[0].Line.Runs;
        for (int from = 0; from < runs.Count;)
        {
            int to = from + 1;
            while (to < runs.Count && !IsWideGap(runs[to - 1], runs[to])) to++;
            List<StyledTextSpan> part = runs.GetRange(from, to - from);
            from = to;
            double size = part.Max(r => r.FontSizePt), pitch = size * 1.2, left = part.Min(r => r.Left), right = part.Max(r => r.Right);
            // Each part stands on its own height; the whole line may be a tall title with two small lines beside it
            double stands = text.Base[0] + (LineOf(runs) - LineOf(part));
            slide.Add(TextShape(slide, left, stands - pitch * SlideAbove, right - left, pitch, [SlideParagraph(slide, RunsOf(part), pitch, text.Align, text.OnDark)], wraps: false));
        }
    }

    /// <summary>PowerPoint sets letters below 10 points up to 1.4 percent wider than the font says, 0.8 on average (measured with 164 letters of Arial).</summary>
    private const double WiderInPowerPoint = 0.008;

    private static void AddParagraph(Slide slide, PlacedText text)
    {
        double pitch = text.Pitch, first = text.Lines[0].Line.Left, rest = text.Lines.Skip(1).Min(l => l.Line.Left);
        var all = new List<OpenXmlElement>();
        for (int i = 0; i < text.Lines.Count; i++)
        {
            List<StyledTextSpan> runs = text.Lines[i].Line.Runs;
            if (i > 0)
            {
                StyledTextSpan last = text.Lines[i - 1].Line.Runs[^1];
                if (text.EndsBefore(i)) all.Add(new A.Break(RunStyle(slide, "", Plain(last), 0, 0, text.OnDark)));
                else if (!last.Text.EndsWith('-')) all.Add(SlideRun(slide, new PlacedRun(" ", Plain(last), 0, 0, 0), text.OnDark));
            }
            // Both edges even: the spaces grow by themselves. Only letters wider than those of the PDF must move closer, or the text takes more lines than it has.
            var placed = RunsOf(runs, spread: !text.Justified);
            double wider = text.Size < 10 ? WiderInPowerPoint * text.Size / 2 : 0; // for one letter
            if (text.Justified && RunsOf(runs) is var exact && exact.Count == placed.Count) placed = [.. placed.Select((r, n) => r with { Spread = Math.Min(0, exact[n].Spread - wider) })];
            else placed = [.. placed.Select(r => r.Spread == 0 ? r : r with { Spread = r.Spread - wider })];
            all.AddRange(placed.Select(r => SlideRun(slide, r, text.OnDark)));
        }
        A.Paragraph p = SlideParagraph(slide, [], pitch, text.Align, text.OnDark);
        A.ParagraphProperties how = p.GetFirstChild<A.ParagraphProperties>()!;
        how.LeftMargin = (int)Emu((rest - text.Left) * slide.Scale);
        how.Indent = (int)Emu((first - rest) * slide.Scale);
        foreach (OpenXmlElement e in all) p.InsertBefore(e, p.LastChild);
        bool flows = Enumerable.Range(1, text.Lines.Count - 1).Any(i => !text.EndsBefore(i));
        slide.Add(TextShape(slide, text.Left, text.Base[0] - pitch * SlideAbove, text.Right - text.Left + text.Slack, pitch * text.Lines.Count, [p], wraps: flows));
    }

    private static A.Paragraph SlideParagraph(Slide slide, List<PlacedRun> runs, double pitch, W.JustificationValues align, bool onDark, double before = 0, double origin = 0, double start = 0)
    {
        var how = new A.ParagraphProperties
        {
            Alignment = align == W.JustificationValues.Center ? A.TextAlignmentTypeValues.Center : align == W.JustificationValues.Right ? A.TextAlignmentTypeValues.Right
                : align == W.JustificationValues.Both ? A.TextAlignmentTypeValues.Justified : A.TextAlignmentTypeValues.Left
        };
        how.Append(new A.LineSpacing(new A.SpacingPoints { Val = slide.Size(pitch) }));
        if (before > 0.05) how.Append(new A.SpaceBefore(new A.SpacingPoints { Val = Math.Clamp((int)Math.Round(before * slide.Scale * 100), 0, 158400) }));
        how.Append(new A.NoBullet());
        if (runs.Any(r => r.Hole > 0))
        {
            var stops = new A.TabStopList();
            foreach (PlacedRun r in runs.Where(r => r.Hole > 0 && r.Style.Left > origin)) stops.Append(new A.TabStop { Position = (int)Emu((r.Style.Left - origin) * slide.Scale), Alignment = A.TextTabAlignmentValues.Left });
            how.Append(stops);
        }
        var p = new A.Paragraph(how);
        foreach (PlacedRun r in runs) p.Append(SlideRun(slide, r.Hole > 0 ? r with { Text = "\t" + r.Text } : r, onDark));
        p.Append(new A.EndParagraphRunProperties { Language = "en-US", FontSize = 100 });
        return p;
    }

    private static A.Run SlideRun(Slide slide, PlacedRun r, bool onDark) => new(RunStyle(slide, r.Text, r.Style, r.Spread, r.Rise, onDark), new A.Text(IsBullet(r.Style, r.Text) ? BulletSign : SanitizeXml(r.Text)));

    private static bool IsBullet(StyledTextSpan style, string text) => text.Length > 0 && WordFont(style.FontName, text) == "Symbol";

    private static A.RunProperties RunStyle(Slide slide, string text, StyledTextSpan style, double spread, double rise, bool onDark)
    {
        string font = WordFont(style.FontName, text);
        var how = new A.RunProperties
        {
            Language = "en-US", FontSize = slide.Size(style.FontSizePt), Bold = style.IsBold, Italic = style.IsItalic,
            Underline = style.IsUnderline ? A.TextUnderlineValues.Single : A.TextUnderlineValues.None, Strike = style.IsStruck ? A.TextStrikeValues.SingleStrike : A.TextStrikeValues.NoStrike, Dirty = false
        };
        if (Math.Abs(spread) >= 0.005) how.Spacing = (int)Math.Round(spread * slide.Scale * 100);
        if (rise != 0)
        {
            // PowerPoint sets raised letters at two thirds of their size
            double whole = style.FontSizePt * 1.5;
            how.FontSize = slide.Size(whole);
            how.Baseline = (int)Math.Round(rise / whole * 100000);
        }
        how.Append(new A.SolidFill(new A.RgbColorModelHex { Val = InkOf(style, onDark) }));
        if (style.Behind is { } behind) how.Append(new A.Highlight(new A.RgbColorModelHex { Val = behind.Hex }));
        bool sign = font is "Symbol" || font.Contains("dings", StringComparison.OrdinalIgnoreCase);
        how.Append(sign ? new A.LatinFont { Typeface = font, PitchFamily = 18, CharacterSet = 2 } : new A.LatinFont { Typeface = font });
        how.Append(new A.ComplexScriptFont { Typeface = PdfOperations.ContainsIndic(text) && font == "Arial" ? "Nirmala UI" : font });
        if (sign) how.Append(new A.SymbolFont { Typeface = font, PitchFamily = 18, CharacterSet = 2 });
        if (style.Url is { } url)
        {
            // Without this note PowerPoint shows every link in one colour of its own
            var own = new A.HyperlinkExtension { Uri = "{A12FA001-AC4F-418D-AE19-62706E023703}" };
            own.Append(new OpenXmlUnknownElement("ahyp", "hlinkClr", "http://schemas.microsoft.com/office/drawing/2018/hyperlinkcolor"));
            own.LastChild!.SetAttribute(new OpenXmlAttribute("val", "", "tx"));
            how.Append(new A.HyperlinkOnClick(new A.HyperlinkExtensionList(own)) { Id = slide.Link(url) });
        }
        return how;
    }

    private static P.Shape TextShape(Slide slide, double x, double y, double wide, double high, List<A.Paragraph> what, bool wraps, double turn = 0)
    {
        uint id = slide.NextId();
        var body = new P.TextBody(new A.BodyProperties(new A.NoAutoFit()) { Wrap = wraps ? A.TextWrappingValues.Square : A.TextWrappingValues.None, LeftInset = 0, TopInset = 0, RightInset = 0, BottomInset = 0, Anchor = A.TextAnchoringTypeValues.Top }, new A.ListStyle());
        foreach (A.Paragraph p in what) body.Append(p);
        var place = new A.Transform2D(new A.Offset { X = slide.X(x), Y = slide.Y(y) }, new A.Extents { Cx = slide.Long(wide), Cy = slide.Long(high) });
        if (turn != 0) place.Rotation = (int)Math.Round(turn * 60000) % 21600000;
        return new P.Shape(
            new P.NonVisualShapeProperties(new P.NonVisualDrawingProperties { Id = id, Name = $"Text {id}" }, new P.NonVisualShapeDrawingProperties { TextBox = true }, new P.ApplicationNonVisualDrawingProperties()),
            new P.ShapeProperties(place, new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }, new A.NoFill()), body);
    }

    /// <summary>The lines of a cell. PowerPoint needs half a point more than they are high and would make the row higher for it.</summary>
    private static List<(double Before, double Pitch)> SlideCellLines(TableCellData cell, double[] ys, double pageHeight)
    {
        List<(double Before, double Pitch)> lines = CellLines(cell, ys, pageHeight, 0);
        double room = ys[cell.Row] - ys[Math.Min(cell.Row + cell.RowSpan, ys.Length - 1)] - 0.6, over = lines.Sum(l => l.Before + l.Pitch) - room;
        if (over <= 0 || room < 2) return lines;
        if (lines[0].Before >= over) { lines[0] = (lines[0].Before - over, lines[0].Pitch); return lines; }
        double part = room / (room + over);
        return [.. lines.Select(l => (l.Before * part, l.Pitch * part))];
    }

    /// <summary>
    /// Where the text of a cell hangs, and the space above and below it. PowerPoint makes the first row of a cell over several rows at least as high
    /// as that space, which pushed the rest of the table down: such a cell hangs where it needs the least.
    /// </summary>
    private static (A.TextAnchoringTypeValues Hangs, double Top, double Bottom) HangsIn(TableCellData cell, double[] ys, List<(double Before, double Pitch)> lines)
    {
        double top = lines[0].Before;
        if (cell.RowSpan < 2) return (A.TextAnchoringTypeValues.Top, top, 0);
        double free = Math.Max(0, ys[cell.Row] - ys[Math.Min(cell.Row + cell.RowSpan, ys.Length - 1)] - lines.Sum(l => l.Before + l.Pitch) + top);
        int end = Math.Min(cell.Row + cell.RowSpan, ys.Length - 1);
        double first = Math.Max(0, ys[cell.Row] - ys[cell.Row + 1] - 2), last = Math.Max(0, ys[end - 1] - ys[end] - 2), off = 2 * top - free, below = Math.Max(0, free - top);
        if (top <= first && top <= Math.Abs(off)) return (A.TextAnchoringTypeValues.Top, top, 0);
        if (Math.Abs(off) <= below) return (A.TextAnchoringTypeValues.Center, Math.Min(first, Math.Max(0, off)), Math.Min(last, Math.Max(0, -off)));
        return below < top ? (A.TextAnchoringTypeValues.Bottom, 0, Math.Min(last, below)) : (A.TextAnchoringTypeValues.Top, Math.Min(first, top), 0);
    }

    /// <summary>A line that reaches the edge of its cell breaks in PowerPoint when it is a hair too wide, and the row grows: its letters stand a little closer.</summary>
    private static List<PlacedRun> KeptOnOneLine(List<PlacedRun> runs, W.JustificationValues align, VisualLine line, double left, double right)
    {
        double spare = align == W.JustificationValues.Right ? line.Left - left : align == W.JustificationValues.Left || align == W.JustificationValues.Both ? right - line.Right : 2 * Math.Min(line.Left - left, right - line.Right);
        int letters = runs.Sum(r => r.Text.Length);
        double wanted = 1.5 + (line.Right - line.Left) * 0.014; // long lines are off by more
        if (spare >= wanted || letters < 2) return runs;
        double closer = (wanted - Math.Max(0, spare)) / letters;
        return [.. runs.Select(r => r with { Spread = r.Spread - Math.Min(closer, r.Style.FontSizePt * 0.04) })];
    }

    private static P.GraphicFrame SlideTable(Slide slide, DetectedTable table, double pageHeight)
    {
        table = WithRoomForNotes(table);
        double[] ys = RowTops(table);
        var made = new A.Table(new A.TableProperties());
        var grid = new A.TableGrid();
        for (int c = 0; c < table.ColCount; c++) grid.Append(new A.GridColumn { Width = slide.Long(table.ColXs[c + 1] - table.ColXs[c]) });
        made.Append(grid);

        static T Rule<T>(Slide slide, CellRule? rule) where T : A.LinePropertiesType, new()
        {
            if (rule is not { } r) return new T { Width = 0, InnerXml = "<a:noFill xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"/>" };
            var line = new T { Width = (int)Math.Clamp(slide.Long(r.Thickness * (r.Double ? 3 : 1)), 3175, 254000), CompoundLineType = r.Double ? A.CompoundLineValues.Double : A.CompoundLineValues.Single };
            line.Append(new A.SolidFill(new A.RgbColorModelHex { Val = r.Hex }));
            return line;
        }

        for (int r = 0; r < table.RowCount; r++)
        {
            var row = new A.TableRow { Height = slide.Long(ys[r] - ys[r + 1]) };
            for (int c = 0; c < table.ColCount; c++)
            {
                TableCellData place = table.Cells[r, c], cell = place.IsMergedContinuation ? OwnerOf(table, r, c) : place;
                var made2 = new A.TableCell();
                if (place.IsMergedContinuation)
                {
                    if (cell.Col < c) made2.HorizontalMerge = true;
                    if (cell.Row < r) made2.VerticalMerge = true;
                }
                if (cell.ColSpan > 1 && cell.Col == c) made2.GridSpan = cell.ColSpan;
                if (cell.RowSpan > 1 && cell.Row == r) made2.RowSpan = cell.RowSpan;

                var body = new A.TextBody(new A.BodyProperties(), new A.ListStyle());
                double left = table.ColXs[cell.Col], right = table.ColXs[Math.Min(table.ColCount, cell.Col + cell.ColSpan)], padLeft = 0, padRight = 0;
                if (place.IsMergedContinuation || cell.Lines.Count == 0) body.Append(new A.Paragraph(new A.EndParagraphRunProperties { Language = "en-US", FontSize = 100 }));
                else
                {
                    W.JustificationValues align = AlignOf(table, cell);
                    if (cell.Lines.Any(l => HasWideGap(l))) align = W.JustificationValues.Left;
                    double from = cell.Lines.Min(l => l.Left), to = cell.Lines.Max(l => l.Right);
                    // PowerPoint also makes the last column of a cell at least as wide as the space to the right of its text, though the cell goes over several: that space belongs to the lines
                    if (align == W.JustificationValues.Right) padRight = Math.Max(0, right - to);
                    else if (align == W.JustificationValues.Left) padLeft = Math.Max(0, from - left);
                    else (padLeft, padRight) = (Math.Max(0, from - left - (right - to)), Math.Max(0, right - to - (from - left)));
                    if (cell.ColSpan > 1 && padRight > right - table.ColXs[Math.Min(table.ColCount, cell.Col + cell.ColSpan) - 1] - 2) (align, padLeft, padRight) = (W.JustificationValues.Left, Math.Max(0, from - left), 0);
                    bool dark = cell.FillHex is { } f && IsDarkHex(f);
                    List<(double Before, double Pitch)> places = SlideCellLines(cell, ys, pageHeight);
                    for (int i = 0; i < cell.Lines.Count; i++)
                    {
                        A.Paragraph p = SlideParagraph(slide, KeptOnOneLine(RunsOf(cell.Lines[i].Runs), align, cell.Lines[i], left, right), places[i].Pitch, align, dark, i == 0 ? 0 : places[i].Before, left);
                        double indent = padLeft + (align == W.JustificationValues.Left && cell.Lines[i].Left - from > 0.5 ? cell.Lines[i].Left - from : 0);
                        if (indent > 0) p.GetFirstChild<A.ParagraphProperties>()!.LeftMargin = (int)Emu(indent * slide.Scale);
                        body.Append(p);
                    }
                }
                (A.TextAnchoringTypeValues hangs, double top, double bottom) = place.IsMergedContinuation || cell.Lines.Count == 0 ? (A.TextAnchoringTypeValues.Top, 0, 0) : HangsIn(cell, ys, SlideCellLines(cell, ys, pageHeight));
                var how = new A.TableCellProperties { LeftMargin = 0, RightMargin = (int)Emu(padRight * slide.Scale), TopMargin = (int)Emu(top * slide.Scale), BottomMargin = (int)Emu(bottom * slide.Scale), Anchor = hangs, HorizontalOverflow = A.TextHorizontalOverflowValues.Overflow };
                how.Append(Rule<A.LeftBorderLineProperties>(slide, cell.Rules?.Left), Rule<A.RightBorderLineProperties>(slide, cell.Rules?.Right), Rule<A.TopBorderLineProperties>(slide, cell.Rules?.Top), Rule<A.BottomBorderLineProperties>(slide, cell.Rules?.Bottom));
                if (cell.FillHex is { } fill) how.Append(new A.SolidFill(new A.RgbColorModelHex { Val = fill })); else how.Append(new A.NoFill());
                made2.Append(body, how);
                row.Append(made2);
            }
            made.Append(row);
        }

        uint id = slide.NextId();
        return new P.GraphicFrame(
            new P.NonVisualGraphicFrameProperties(new P.NonVisualDrawingProperties { Id = id, Name = $"Table {id}" }, new P.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoGrouping = true }), new P.ApplicationNonVisualDrawingProperties()),
            new P.Transform(new A.Offset { X = slide.X(table.LeftX), Y = slide.Y(pageHeight - ys[0]) }, new A.Extents { Cx = slide.Long(table.RightX - table.LeftX), Cy = slide.Long(ys[0] - ys[^1]) }),
            new A.Graphic(new A.GraphicData(made) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/table" }));
    }
}
