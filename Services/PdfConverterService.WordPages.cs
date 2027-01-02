using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using W = DocumentFormat.OpenXml.Wordprocessing;
using WPS = DocumentFormat.OpenXml.Office2010.Word.DrawingShape;

namespace KoraKagaz;

/// <summary>
/// Builds a Word page that stands where the PDF page stood: every PDF page is a section with its own size and margins, every line
/// sits at its height, wide gaps are tab stops, columns are Word columns, pictures are anchored at their place. The text stays normal,
/// flowing Word text; nothing is put into text boxes. All measures are points from the top left corner of the page.
/// </summary>
public static partial class PdfConverterService
{
    /// <summary>With an exact line height Word puts four fifths above the baseline.</summary>
    private const double AboveBaseline = 0.8;
    /// <summary>Room on the right so that rounding never pushes the last word of a line onto the next one.</summary>
    private const double RightSlack = 4;
    private const double Tiny = 1;
    /// <summary>The same for text over several lines, where a wide reserve would let one word too many onto a line.</summary>
    private const double ParagraphSlack = 1.2;
    /// <summary>Word adds the thickness of the rule above a table row to the height of that row.</summary>
    private static double[] RowRules(DetectedTable table)
    {
        var thickest = new double[table.RowCount + 1];
        void Take(int row, CellRule? rule)
        {
            if (rule is { } r && row >= 0 && row < thickest.Length) thickest[row] = Math.Max(thickest[row], Math.Clamp(Math.Round(r.Thickness * 8), 2, 48) / 8 * (r.Double ? 3 : 1));
        }
        foreach (TableCellData cell in table.Cells)
        {
            if (cell.IsMergedContinuation) continue;
            Take(cell.Row, cell.Rules?.Top);
            Take(cell.Row + cell.RowSpan, cell.Rules?.Bottom);
        }
        return thickest;
    }
    /// <summary>How far a line may reach over the edge of its cell before Word starts a new line, which would make the row higher.</summary>
    private const double CellReserve = 15;

    private sealed class WordPage(double width, double height, double left, double right)
    {
        public readonly double Width = width, Height = height, Left = left, Right = right;
        public readonly List<OpenXmlElement> Parts = [];
        /// <summary>What stands beside the running text, with its place on the page.</summary>
        public readonly List<(List<OpenXmlElement> What, double X, double Y, double Width, double Height)> Beside = [];
        public double Cursor;
        public double AreaLeft = left, AreaRight = right;
        /// <summary>Notes a web address in the file and gives the name to refer to it by.</summary>
        public Func<string, string>? LinkTo;
        /// <summary>Below 1 when the page would not fit otherwise.</summary>
        public double Squeeze = 1;
        /// <summary>The height taken by lines, for working out <see cref="Squeeze"/>.</summary>
        public double LineHeights;
    }

    private static string Twips(double pt) => ((int)Math.Round(pt * 20)).ToString(CultureInfo.InvariantCulture);

    private static double BaselineFromTop(VisualLine line, double pageHeight)
    {
        StyledTextSpan main = line.Runs.MaxBy(r => r.Text.Length * r.FontSizePt)!;
        double b = double.IsNaN(main.BaselineY) || main.BaselineY < line.Bottom - 2 || main.BaselineY > line.Top ? line.Bottom + main.FontSizePt * 0.02 : main.BaselineY;
        return pageHeight - b;
    }

    private static double SizeOf(VisualLine line) => line.Runs.Max(r => r.FontSizePt);

    /// <summary>One page. The last paragraph carries the section, that is size, margins and columns.</summary>
    private static List<OpenXmlElement> BuildWordPage(MainDocumentPart mainPart, List<PageBlock> blocks, List<PageEmbeddedImage> images, PdfPageSize size, WordTableStyle tableStyle, Func<string, string> linkTo, ref uint nextId)
    {
        double w = size.WidthPt, h = size.HeightPt;
        List<StyledTextSpan> turned = [.. blocks.OfType<LinePageBlock>().SelectMany(b => b.Turned).Where(s => !PdfEngine.BarCodeFont().IsMatch(s.FontName))];
        blocks = [.. blocks.Where(b => b is not LinePageBlock { Turned.Count: > 0 } and not LinePageBlock { IsSeal: true } && !(b is LinePageBlock l && l.Line.Runs.All(r => PdfEngine.BarCodeFont().IsMatch(r.FontName))))];
        double left = blocks.Count == 0 ? 54 : Math.Clamp(blocks.Min(LeftOf), 0, w * 0.45);
        double right = blocks.Count == 0 ? w - 54 : Math.Clamp(blocks.Max(RightOf) + RightSlack, w * 0.55, w);
        double squeeze = 1;
        WordPage page;
        for (int attempt = 0; ; attempt++)
        {
            page = new WordPage(w, h, left, right) { Squeeze = squeeze, LinkTo = linkTo };
            Fill(page, blocks, tableStyle);
            double over = page.Cursor - (h - 3);
            if (over <= 0 || attempt == 3 || page.LineHeights < 1) break;
            squeeze = Math.Max(0.6, squeeze * (1 - over / page.LineHeights) - 0.01);
        }

        if (images.Count + turned.Count + page.Beside.Count > 0)
        {
            var holder = Small();
            foreach (PageEmbeddedImage img in images)
                holder.Append(new W.Run(Anchored(mainPart, img, h, !img.OnTop && (img.IsScrap || blocks.Any(b => LeftOf(b) < img.Right - 2 && RightOf(b) > img.Left + 2 && b.BottomY < img.Top - 2 && b.TopY > img.Bottom + 2)), nextId++)));
            foreach (StyledTextSpan s in turned) holder.Append(new W.Run(TurnedText(s, h, nextId++)));
            foreach (var (what, x, y, width, height) in page.Beside) holder.Append(new W.Run(TextBox(what, x, y, width, height, 0, behind: false, nextId++)));
            page.Parts.Insert(0, holder);
        }
        return page.Parts;
    }

    private static double LeftOf(PageBlock b) => b switch { TablePageBlock t => t.Table.LeftX, LinePageBlock l => l.Line.Left, _ => 54 };
    private static double RightOf(PageBlock b) => b switch { TablePageBlock t => t.Table.RightX, LinePageBlock l => l.Line.Right, _ => 0 };

    private static void Fill(WordPage page, List<PageBlock> blocks, WordTableStyle tableStyle)
    {
        double top = blocks.Count == 0 ? 54 : Math.Clamp(page.Height - blocks.Max(b => b.TopY) - 4, 0, page.Height * 0.8);
        page.Cursor = top;
        int at = 0;
        bool first = true;
        while (at < blocks.Count)
        {
            int column = blocks[at].Column;
            int end = at;
            if (column == 0)
            {
                while (end < blocks.Count && blocks[end].Column == 0) end++;
                Flow(page, blocks.GetRange(at, end - at), tableStyle);
                if (end < blocks.Count) { page.Parts.Add(SectionEnd(page, top, first, null)); first = false; }
            }
            else
            {
                while (end < blocks.Count && blocks[end].Column != 0) end++;
                var groups = blocks.GetRange(at, end - at).GroupBy(b => b.Column).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
                double start = Math.Max(page.Cursor, page.Height - blocks.GetRange(at, end - at).Max(b => b.TopY) - 4), low = start;
                if (start > page.Cursor + Tiny && page.Parts.Count > 0 && !first) page.Parts.Insert(page.Parts.Count - 1, Gap(start - page.Cursor)); // above the columns, or only the first would be lower
                else if (first) top = start;
                var places = new List<(double L, double R)>();
                for (int g = 0; g < groups.Count; g++)
                {
                    double l = g == 0 ? page.Left : places[^1].R + 6, r = g == groups.Count - 1 ? page.Right : (groups[g].Max(RightOf) + groups[g + 1].Min(LeftOf)) / 2 - 3;
                    if (g > 0) l = Math.Max(l, groups[g].Min(LeftOf) - 0.5);
                    places.Add((l, Math.Max(l + 20, r)));
                }
                for (int g = 0; g < groups.Count; g++)
                {
                    page.Cursor = start;
                    (page.AreaLeft, page.AreaRight) = places[g];
                    if (g > 0)
                    {
                        var turn = Small();
                        turn.Append(new W.Run(new W.Break { Type = W.BreakValues.Column }));
                        page.Parts.Add(turn);
                        page.Cursor += Tiny;
                    }
                    Flow(page, groups[g], tableStyle);
                    low = Math.Max(low, page.Cursor);
                }
                page.Cursor = low;
                (page.AreaLeft, page.AreaRight) = (page.Left, page.Right);
                page.Parts.Add(SectionEnd(page, top, first, places));
                first = false;
            }
            at = end;
        }
        if (page.Parts.Count == 0 || page.Parts[^1] is not W.Paragraph { ParagraphProperties.SectionProperties: not null }) page.Parts.Add(SectionEnd(page, top, first, null));
    }

    /// <summary>Lines and tables of one column, from top to bottom.</summary>
    private static void Flow(WordPage page, List<PageBlock> blocks, WordTableStyle tableStyle)
    {
        double gap = ComputeMedianBlockGap(blocks);
        for (int i = 0; i < blocks.Count;)
        {
            if (blocks[i] is TablePageBlock t)
            {
                double y = page.Height - t.TopY;
                if (y < page.Cursor - 6)
                {
                    double areaLeft = page.AreaLeft, heights = page.LineHeights;
                    page.AreaLeft = t.Table.LeftX;
                    (W.Table inBox, double boxHeight) = PlacedTable(t.Table, page, tableStyle);
                    (page.AreaLeft, page.LineHeights) = (areaLeft, heights);
                    page.Beside.Add(([inBox, Small()], t.Table.LeftX, y, t.Table.RightX - t.Table.LeftX + 2, boxHeight + 3));
                    i++;
                    continue;
                }
                if (y - page.Cursor >= Tiny) { page.Parts.Add(Gap(y - page.Cursor)); page.Cursor = y; }
                else if (page.Parts.Count > 0 && page.Parts[^1] is W.Table) { page.Parts.Add(Small()); page.Cursor += Tiny; }
                (W.Table table, double height) = PlacedTable(t.Table, page, tableStyle);
                page.Parts.Add(table);
                page.Cursor += height;
                i++;
                continue;
            }
            if (blocks[i] is not LinePageBlock) { i++; continue; }

            var lines = new List<LinePageBlock> { (LinePageBlock)blocks[i++] };
            while (i < blocks.Count && blocks[i] is LinePageBlock next && !HasWideGap(lines[^1].Line) && !HasWideGap(next.Line)
                && CanReflowIntoParagraph(lines[^1], next, page.AreaLeft, lines.Max(l => l.Line.Right), gap)) { lines.Add(next); i++; }

            double nextBase = i < blocks.Count ? blocks[i] is LinePageBlock nl ? BaselineFromTop(nl.Line, page.Height) : page.Height - blocks[i].TopY : double.MaxValue;
            double widest = lines.Max(l => l.Line.Right);
            AddParagraph(page, lines, nextBase, lines.Count == 2 && !blocks.Any(b => !lines.Contains(b) && RightOf(b) > widest - 3 * SizeOf(lines[0].Line)));
        }
    }

    private static bool HasWideGap(VisualLine line)
    {
        for (int i = 1; i < line.Runs.Count; i++) if (IsWideGap(line.Runs[i - 1], line.Runs[i])) return true;
        return false;
    }

    private static bool IsWideGap(StyledTextSpan a, StyledTextSpan b) => a.Window != b.Window || b.Left - a.Right > Math.Max(7, Math.Max(a.FontSizePt, b.FontSizePt) * 1.1);

    private static void AddParagraph(WordPage page, List<LinePageBlock> lines, double nextBase, bool alone = false)
    {
        double firstBase = BaselineFromTop(lines[0].Line, page.Height), lastBase = BaselineFromTop(lines[^1].Line, page.Height), font = lines.Max(l => SizeOf(l.Line));
        double pitch = lines.Count > 1 ? Math.Max(font * 0.8, (lastBase - firstBase) / (lines.Count - 1)) : font * 1.2;
        if (lines.Count == 1 && nextBase > lastBase) pitch = Math.Clamp(nextBase - lastBase, font * 0.95, pitch);
        pitch *= page.Squeeze;
        double y = firstBase - pitch * AboveBaseline;

        // Beside something that already stands there: a text box with a fixed place, so that the rest of the page does not move
        bool beside = y < page.Cursor - Math.Max(4, pitch * 0.4);
        double wasL = page.AreaLeft, wasR = page.AreaRight, wasCursor = page.Cursor;
        if (beside) (page.AreaLeft, page.AreaRight, page.Cursor) = (lines.Min(l => l.Line.Left), lines.Max(l => l.Line.Right) + RightSlack, y);

        double before = Math.Max(0, y - page.Cursor);
        page.Cursor += before + pitch * lines.Count;
        page.LineHeights += pitch * lines.Count;

        bool dark = IsBanner(lines[0], out _);
        double left = lines.Min(l => l.Line.Left), right = lines.Max(l => l.Line.Right);
        W.JustificationValues align = lines.Count >= 2 ? !alone && IsJustifiedParagraph(lines, lines.Count > 2 ? right : page.AreaRight - RightSlack) ? W.JustificationValues.Both : W.JustificationValues.Left
            : HasWideGap(lines[0].Line) ? W.JustificationValues.Left : DetectLineAlignment(lines[0].Line, page.AreaLeft, page.AreaRight - RightSlack);

        var text = new PlacedText(lines, left, right, [], font, align == W.JustificationValues.Both, align) { Alone = alone || lines.Count == 2 && align == W.JustificationValues.Left && right < page.AreaRight - RightSlack - 3 * font };

        // Order fixed by the format: tabs, spacing, indentation, alignment
        var p = new W.ParagraphProperties();
        if (lines.Count == 1 && Tabs(lines[0].Line.Runs, page.AreaLeft) is { } tabs) p.Append(tabs);
        p.Append(Exact(before, pitch));

        double firstLeft = lines[0].Line.Left, restLeft = lines.Count > 1 ? lines.Skip(1).Min(l => l.Line.Left) : firstLeft;
        double indLeft = Math.Max(0, restLeft - page.AreaLeft), firstDiff = firstLeft - restLeft, indRight = Math.Max(-8, page.AreaRight - right - text.Slack);
        var ind = new W.Indentation();
        if (align == W.JustificationValues.Center)
        {
            double shift = (left - page.AreaLeft) - (page.AreaRight - right);
            if (shift > 0) ind.Left = Twips(shift); else ind.Right = Twips(-shift);
        }
        else if (align == W.JustificationValues.Right) ind.Right = Twips(Math.Max(0, page.AreaRight - right));
        else
        {
            ind.Left = Twips(indLeft);
            // A single line needs no right edge; it must never wrap
            if (lines.Count == 1 || text.Alone) ind.Right = Twips(-CellReserve);
            else if (Math.Abs(indRight) > 0.1) ind.Right = Twips(indRight);
            if (firstDiff > 1) ind.FirstLine = Twips(firstDiff); else if (firstDiff < -1) ind.Hanging = Twips(-firstDiff);
        }
        p.Append(ind);
        p.Append(new W.Justification { Val = align });

        var para = new W.Paragraph(p);
        for (int i = 0; i < lines.Count; i++)
        {
            List<StyledTextSpan> runs = lines[i].Line.Runs;
            if (i > 0)
            {
                StyledTextSpan last = lines[i - 1].Line.Runs[^1];
                if (text.EndsBefore(i)) para.Append(new W.Run(new W.Break()));
                else if (!last.Text.EndsWith('-')) para.Append(CreateWordRun(" ", last, dark));
            }
            AppendRuns(para, runs, page.AreaLeft, dark, page.LinkTo);
        }
        if (!beside) { page.Parts.Add(para); return; }
        page.LineHeights -= pitch * lines.Count;
        page.Beside.Add(([para], page.AreaLeft, y, page.AreaRight - page.AreaLeft, pitch * lines.Count + 1));
        (page.AreaLeft, page.AreaRight, page.Cursor) = (wasL, wasR, wasCursor);
    }

    /// <summary>The height most letters of a line stand on. Small raised or lowered ones stand off it.</summary>
    private static double LineOf(List<StyledTextSpan> runs) => runs.MaxBy(r => r.Text.Length * r.FontSizePt)!.EffectiveBaselineY;

    private static bool SpaceIsPlain(StyledTextSpan before, StyledTextSpan next) =>
        before.IsUnderline != next.IsUnderline || before.IsStruck != next.IsStruck || before.Behind?.Hex != next.Behind?.Hex || before.Url != next.Url;

    private static StyledTextSpan Plain(StyledTextSpan s) => s with { IsUnderline = false, IsStruck = false, Behind = null, Url = null };

    private static T WordRule<T>(CellRule? rule) where T : W.BorderType, new() => rule is not { } r ? new T { Val = W.BorderValues.None }
        : new T { Val = r.Double ? W.BorderValues.Double : W.BorderValues.Single, Size = (uint)Math.Clamp(Math.Round(r.Thickness * 8), 2, 48), Color = r.Hex };

    private static bool IsBanner(LinePageBlock line, out string? fill)
    {
        fill = line.BannerFillHex;
        if (fill is null && line.Line.Runs.All(r => IsNearWhiteHex(r.ColorHex))) fill = "1F3864";
        return fill is not null && IsDarkHex(fill);
    }

    private static W.SpacingBetweenLines Exact(double before, double height) => new() { Before = Twips(before), After = "0", Line = Twips(height), LineRule = W.LineSpacingRuleValues.Exact };

    private static W.Paragraph Small() => new(new W.ParagraphProperties(Exact(0, Tiny)));

    /// <summary>Empty space of a given height.</summary>
    private static W.Paragraph Gap(double pt) => new(new W.ParagraphProperties(Exact(Math.Max(0, pt - Tiny), Tiny)));

    private static W.Tabs? Tabs(List<StyledTextSpan> runs, double origin)
    {
        var stops = new List<OpenXmlElement>();
        for (int i = 1; i < runs.Count; i++)
            if (IsWideGap(runs[i - 1], runs[i]) && runs[i].Left - origin > 1) stops.Add(new W.TabStop { Val = W.TabStopValues.Left, Position = (int)Math.Round((runs[i].Left - origin) * 20) });
        return stops.Count == 0 ? null : new W.Tabs(stops);
    }

    /// <summary>Text with tabs for wide gaps. Each piece is stretched by a few percent so that it is as wide as in the PDF, whatever font Word uses.</summary>
    private static void AppendRuns(W.Paragraph para, List<StyledTextSpan> runs, double origin, bool allowWhite, Func<string, string>? linkTo = null)
    {
        double line = LineOf(runs);
        for (int i = 0; i < runs.Count; i++)
        {
            StyledTextSpan r = runs[i];
            double from = r.Left;
            string text = r.Text;
            if (i > 0)
            {
                StyledTextSpan prev = runs[i - 1];
                if (IsWideGap(prev, r) && r.Left - origin > 1) para.Append(new W.Run(new W.TabChar()));
                else if (VisualLine.SpaceBetween(prev, r))
                {
                    // The space before underlined or marked words is neither
                    if (SpaceIsPlain(prev, r)) para.Append(CreateWordRun(" ", Plain(prev), allowWhite));
                    else (text, from) = (" " + text, prev.Right);
                }
            }
            double pt = Math.Round(ClampedSize(r) * 2) / 2;
            int width = 100;
            if (text.Length > 1 && NaturalWidth(text, r, pt) is > 1 and double natural)
            {
                int percent = (int)Math.Round((r.Right - from) / natural * 100);
                if (percent is > 50 and < 200) width = percent;
            }
            W.Run run = CreateWordRun(text, r, allowWhite, r.EffectiveBaselineY - line, width);
            if (r.Url is not null && linkTo is not null) para.Append(new W.Hyperlink(run) { Id = linkTo(r.Url) }); else para.Append(run);
        }
    }

    /// <summary>A font that is on this PC. Without it Word takes any other, mostly one with serifs, and the page changes its look.</summary>
    private static string WordFont(string? name, string text = "")
    {
        if (string.IsNullOrWhiteSpace(name)) return "Calibri";
        // In these fonts every place holds a sign of its own; a real dot or tick would come out as another one
        if ((name.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase) || name.Contains("dings", StringComparison.OrdinalIgnoreCase)) && text.Length > 0 && !text.Any(c => c is >= '\uE000' and <= '\uF8FF'))
            return text.Trim() is "•" or "·" ? "Symbol" : text.All(c => c < 128) ? "Arial" : "Segoe UI Symbol";
        // Old Hindi fonts put their letters in the places of Latin ones; no other font can stand in
        if (s_installed.Value.Contains(name) || name.StartsWith("Kruti", StringComparison.OrdinalIgnoreCase) || name.StartsWith("DevLys", StringComparison.OrdinalIgnoreCase)) return name;
        bool Has(params string[] parts) => parts.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));
        return Has("Cour", "Mono", "Typewriter") ? "Courier New"
            : Has("Mangal", "Devanagari", "Hindi", "Aparajita", "Kokila", "Utsaah") ? "Nirmala UI"
            : Has("Times", "Serif", "Roman", "Garamond", "Georgia", "Palatino", "Bookman", "Century", "Baskerville", "Caslon", "Minion", "CMR", "SFRM") && !Has("Sans", "Gothic") ? "Times New Roman" : "Arial";
    }

    private static double ClampedSize(StyledTextSpan style) => Math.Clamp(style.FontSizePt, 3, 400);

    private static readonly ConcurrentDictionary<(string Font, bool Bold, bool Italic), GlyphTypeface?> s_faces = new();
    private static readonly Lazy<HashSet<string>> s_installed = new(() => Fonts.SystemFontFamilies.Select(f => f.Source)
        // Windows Presentation counts Arial Black and Arial Narrow as Arial; Office lists them on their own
        .Concat(Fonts.SystemTypefaces.SelectMany(t => t.TryGetGlyphTypeface(out GlyphTypeface g) ? g.Win32FamilyNames.Values : [])).ToHashSet(StringComparer.OrdinalIgnoreCase));

    /// <summary>How wide Word will set the text. Null when the font is not on this PC or lacks a letter.</summary>
    private static double? NaturalWidth(string text, StyledTextSpan style, double pt)
    {
        string font = WordFont(style.FontName, text);
        GlyphTypeface? face = s_faces.GetOrAdd((font, style.IsBold, style.IsItalic), k => s_installed.Value.Contains(k.Font)
            && new Typeface(new FontFamily(k.Font), k.Italic ? FontStyles.Italic : FontStyles.Normal, k.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out GlyphTypeface g) ? g : null);
        if (face is null) return null;
        double sum = 0;
        foreach (System.Text.Rune c in text.EnumerateRunes())
        {
            if (!face.CharacterToGlyphMap.TryGetValue(c.Value, out ushort glyph)) return null;
            sum += face.AdvanceWidths[glyph];
        }
        return sum * pt;
    }

    private static W.Paragraph SectionEnd(WordPage page, double top, bool startsPage, List<(double L, double R)>? columns)
    {
        bool wide = page.Width > page.Height;
        var sect = new W.SectionProperties(
            new W.SectionType { Val = startsPage ? W.SectionMarkValues.NextPage : W.SectionMarkValues.Continuous },
            new W.PageSize { Width = (uint)Math.Round(Math.Clamp(page.Width, 72, 1584) * 20), Height = (uint)Math.Round(Math.Clamp(page.Height, 72, 1584) * 20), Orient = wide ? W.PageOrientationValues.Landscape : W.PageOrientationValues.Portrait },
            new W.PageMargin { Top = (int)Math.Round(top * 20), Bottom = 20, Left = (uint)Math.Round(page.Left * 20), Right = (uint)Math.Round(Math.Max(0, page.Width - page.Right) * 20), Header = 0U, Footer = 0U, Gutter = 0U });
        if (columns is not null)
        {
            var cols = new W.Columns { EqualWidth = false, ColumnCount = (short)columns.Count };
            for (int i = 0; i < columns.Count; i++)
            {
                var c = new W.Column { Width = Twips(columns[i].R - columns[i].L) };
                if (i + 1 < columns.Count) c.Space = Twips(Math.Max(0, columns[i + 1].L - columns[i].R));
                cols.Append(c);
            }
            sect.Append(cols);
        }
        var end = Small();
        end.ParagraphProperties!.Append(sect);
        page.Cursor += Tiny;
        return end;
    }

    /// <summary>Tables with their rules, and lines under words, which Word draws itself. From the top left corner.</summary>
    private static (List<Rect> Marks, List<Rect> Tables, List<Rect> Rules, List<Rect> Fills) DrawnByWord(List<PageBlock> blocks, double pageHeight)
    {
        List<Rect> areas = [], tables = [], rules = [], fills = [];
        foreach (PageBlock b in blocks)
        {
            if (b is TablePageBlock { Table: var t })
            {
                tables.Add(new Rect(t.LeftX - 2, pageHeight - t.TopY - 2, t.RightX - t.LeftX + 4, t.TopY - t.BottomY + 4));
                double[] ys = RowTops(t);
                foreach (TableCellData c in t.Cells)
                {
                    if (c.IsMergedContinuation) continue;
                    const double Near = 2.4;
                    double left = t.ColXs[c.Col], right = t.ColXs[Math.Min(t.ColCount, c.Col + c.ColSpan)], top = pageHeight - ys[c.Row], bottom = pageHeight - ys[Math.Min(ys.Length - 1, c.Row + c.RowSpan)];
                    var cell = new Rect(new Point(left - Near, top - Near), new Point(right + Near, bottom + Near));
                    if (c.FillHex is not null) fills.Add(new Rect(new Point(left, top), new Point(right, bottom)));
                    rules.AddRange([cell with { Height = 2 * Near }, cell with { Width = 2 * Near }, new Rect(cell.Left, bottom - Near, cell.Width, 2 * Near), new Rect(right - Near, cell.Top, 2 * Near, cell.Height)]);
                }
            }
            foreach (StyledTextSpan r in LinesOf([b]).SelectMany(l => l.Runs))
            {
                double onLine = pageHeight - r.EffectiveBaselineY, wide = r.Right - r.Left;
                if (r.IsUnderline) areas.Add(new Rect(r.Left - 1, onLine + 0.4, wide + r.FontSizePt * 0.6 + 2, Math.Max(3, r.FontSizePt * 0.36)));
                if (r.IsStruck) areas.Add(new Rect(r.Left - 1, onLine - r.FontSizePt * 0.48, wide + r.FontSizePt * 0.6 + 2, r.FontSizePt * 0.34));
                if (r.Behind is { } m) areas.Add(new Rect(r.Left - r.FontSizePt * 0.15 - 1, pageHeight - m.Top - 0.7, wide + r.FontSizePt * 0.55 + 2, m.Top - m.Bottom + 1.4));
            }
        }
        return (areas, tables, rules, fills);
    }

    /// <summary>Pictures lie in the file as the page is stored; here they are turned and moved to where they are seen.</summary>
    private static List<PageEmbeddedImage> AsSeen(PdfEngine engine, int pageIndex, List<PageEmbeddedImage> images)
    {
        PdfPageSize size = engine.PageSizes[pageIndex];
        return [.. Upright(engine, pageIndex, images).Select(i => WithinPage(i, size)).OfType<PageEmbeddedImage>()];
    }

    /// <summary>What hangs over the edge of the page is cut off, as it is in the PDF. Word would push the whole picture back onto the page instead.</summary>
    private static PageEmbeddedImage? WithinPage(PageEmbeddedImage i, PdfPageSize size)
    {
        double left = Math.Max(0, i.Left), right = Math.Min(size.WidthPt, i.Right), bottom = Math.Max(0, i.Bottom), top = Math.Min(size.HeightPt, i.Top);
        if (right - left < 1 || top - bottom < 1) return null;
        if (left - i.Left + i.Right - right + bottom - i.Bottom + i.Top - top < 2) return i;
        using var from = new MemoryStream(i.FileBytes);
        BitmapSource whole = BitmapFrame.Create(from, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        double kx = whole.PixelWidth / (i.Right - i.Left), ky = whole.PixelHeight / (i.Top - i.Bottom);
        int x = Math.Min(whole.PixelWidth - 1, (int)((left - i.Left) * kx)), y = Math.Min(whole.PixelHeight - 1, (int)((i.Top - top) * ky));
        var part = new CroppedBitmap(whole, new Int32Rect(x, y, Math.Clamp((int)Math.Round((right - left) * kx), 1, whole.PixelWidth - x), Math.Clamp((int)Math.Round((top - bottom) * ky), 1, whole.PixelHeight - y)));
        return i with { Left = left, Right = right, Top = top, Bottom = bottom, PixelWidth = part.PixelWidth, PixelHeight = part.PixelHeight, FileBytes = PdfiumPicture.Encode(part, null) };
    }

    private static List<PageEmbeddedImage> Upright(PdfEngine engine, int pageIndex, List<PageEmbeddedImage> images)
    {
        PdfPageSize size = engine.PageSizes[pageIndex];
        PageCoordMap map = engine.GetPageCoordMap(pageIndex, Math.Max(1.0, size.WidthPt), Math.Max(1.0, size.HeightPt), 0);
        if (!map.IsValid || images.Count == 0 || !IsRotatedVisualMapping(map, size)) return images;
        Point o = map.PdfToDip(0, 0), x = map.PdfToDip(100, 0);
        int turn = Math.Abs(x.X - o.X) >= Math.Abs(x.Y - o.Y) ? x.X > o.X ? 0 : 180 : x.Y > o.Y ? 90 : 270;
        return [.. images.Select(i =>
        {
            Rect r = map.PdfRectToDip(new PdfRect(i.Left, i.Top, i.Right, i.Bottom));
            var seen = i with { Left = r.Left, Right = r.Right, Top = size.HeightPt - r.Top, Bottom = size.HeightPt - r.Bottom };
            if (turn == 0) return seen;
            using var from = new MemoryStream(i.FileBytes);
            var turned = new TransformedBitmap(BitmapFrame.Create(from, BitmapCreateOptions.None, BitmapCacheOption.OnLoad), new RotateTransform(turn));
            return seen with { PixelWidth = turned.PixelWidth, PixelHeight = turned.PixelHeight, FileBytes = PdfiumPicture.Encode(turned, null) };
        })];
    }

    /// <summary>Slanted or sideways text in a turned text box: a watermark, a note in the margin. It stays text.</summary>
    private static W.Drawing TurnedText(StyledTextSpan s, double pageHeight, uint id)
    {
        (double x, double y, double wide, double high) = TurnedBox(s, pageHeight);
        double length = (wide - 6) / 1.04;
        var p = new W.Paragraph(new W.ParagraphProperties(Exact(0, high), new W.Justification { Val = W.JustificationValues.Center }));
        AppendRuns(p, [s with { Left = 0, Right = length }], 0, allowWhite: true);
        return TextBox([p], x, y, wide, high, s.Turn, behind: true, id);
    }

    /// <summary>The box of such text before it is turned about its middle.</summary>
    private static (double X, double Y, double Width, double Height) TurnedBox(StyledTextSpan s, double pageHeight)
    {
        double rad = s.Turn * Math.PI / 180, sin = Math.Abs(Math.Sin(rad)), cos = Math.Abs(Math.Cos(rad)), w = s.Right - s.Left, h = s.Top - s.Bottom, thick = s.FontSizePt * 0.72;
        double length = Math.Max(s.FontSizePt, cos > sin ? (w - thick * sin) / cos : (h - thick * cos) / sin), high = s.FontSizePt * 1.2, wide = length * 1.04 + 6;
        return ((s.Left + s.Right) / 2 - wide / 2, pageHeight - (s.Top + s.Bottom) / 2 - high / 2, wide, high);
    }

    private static W.Drawing TextBox(List<OpenXmlElement> what, double x, double y, double width, double height, double turn, bool behind, uint id)
    {
        var shape = new WPS.WordprocessingShape(
            new WPS.NonVisualDrawingShapeProperties(new A.ShapeLocks()) { TextBox = true },
            new WPS.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = Emu(width), Cy = Emu(height) }) { Rotation = (int)Math.Round(turn * 60000) % 21600000 },
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }, new A.NoFill(), new A.Outline(new A.NoFill())),
            new WPS.TextBoxInfo2(new W.TextBoxContent(what)),
            new WPS.TextBodyProperties(new A.NoAutoFit()) { LeftInset = 0, TopInset = 0, RightInset = 0, BottomInset = 0, Wrap = A.TextWrappingValues.Square, Anchor = turn == 0 ? A.TextAnchoringTypeValues.Top : A.TextAnchoringTypeValues.Center });
        return Floating(new A.GraphicData(shape) { Uri = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape" }, x, y, width, height, behind, id, $"Text_{id}");
    }

    private static long Emu(double pt) => (long)Math.Round(pt * 12700);

    /// <summary>A picture at its place on the page. It lies behind the text only where text runs over it.</summary>
    private static W.Drawing Anchored(MainDocumentPart mainPart, PageEmbeddedImage img, double pageHeight, bool behind, uint id)
    {
        ImagePart part = mainPart.AddImagePart(PdfiumPicture.IsJpeg(img.FileBytes) ? ImagePartType.Jpeg : ImagePartType.Png);
        using (var ms = new MemoryStream(img.FileBytes)) part.FeedData(ms);
        long cx = Emu(Math.Max(1, img.Right - img.Left)), cy = Emu(Math.Max(1, img.Top - img.Bottom));
        return Floating(new A.GraphicData(new PIC.Picture(
                new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties { Id = id, Name = $"img_{id}.{img.Extension}" }, new PIC.NonVisualPictureDrawingProperties()),
                new PIC.BlipFill(new A.Blip { Embed = mainPart.GetIdOfPart(part) }, new A.Stretch(new A.FillRectangle())),
                new PIC.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = cx, Cy = cy }), new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" },
            img.Left, pageHeight - img.Top, cx / 12700.0, cy / 12700.0, behind, id, $"Image_{id}");
    }

    private static W.Drawing Floating(A.GraphicData what, double x, double y, double width, double height, bool behind, uint id, string name) =>
        new(new DW.Anchor(
            new DW.SimplePosition { X = 0, Y = 0 },
            new DW.HorizontalPosition(new DW.PositionOffset(Emu(x).ToString(CultureInfo.InvariantCulture))) { RelativeFrom = DW.HorizontalRelativePositionValues.Page },
            new DW.VerticalPosition(new DW.PositionOffset(Emu(y).ToString(CultureInfo.InvariantCulture))) { RelativeFrom = DW.VerticalRelativePositionValues.Page },
            new DW.Extent { Cx = Emu(width), Cy = Emu(height) },
            new DW.EffectExtent { LeftEdge = 0, TopEdge = 0, RightEdge = 0, BottomEdge = 0 },
            new DW.WrapNone(),
            new DW.DocProperties { Id = id, Name = name },
            new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
            new A.Graphic(what))
        { DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U, SimplePos = false, RelativeHeight = id, BehindDoc = behind, Locked = false, LayoutInCell = true, AllowOverlap = true });

    /// <summary>Rows are as high and text stands as deep in its cell as in the PDF.</summary>
    private static (W.Table Table, double Height) PlacedTable(DetectedTable table, WordPage page, WordTableStyle style)
    {
        table = WithRoomForNotes(table);
        W.Table t = BuildHighFidelityWordTable(table, (int)Math.Round((page.Width - 4) * 20), style, page);
        t.GetFirstChild<W.TableProperties>()!.InsertAfter(new W.TableIndentation { Width = (int)Math.Round((table.LeftX - page.AreaLeft) * 20), Type = W.TableWidthUnitValues.Dxa }, t.GetFirstChild<W.TableProperties>()!.TableWidth);
        double[] ys = RowTops(table);
        double[] rules = RowRules(table);
        double[] rows = [.. Enumerable.Range(0, table.RowCount).Select(r => Math.Max(1.5, (ys[r] - ys[r + 1]) * page.Squeeze))];
        // Word makes a row higher when its text needs more room than the PDF gave it
        foreach (TableCellData cell in table.Cells.Cast<TableCellData>().Where(c => !c.IsMergedContinuation && c.Lines.Count > 0).OrderBy(c => c.Row + c.RowSpan))
        {
            int last = Math.Min(cell.Row + cell.RowSpan, table.RowCount) - 1;
            double needs = CellLines(cell, ys, page.Height, rules[cell.Row]).Sum(l => l.Before + l.Pitch) * page.Squeeze + rules[cell.Row];
            for (int r = cell.Row; r < last; r++) needs -= rows[r];
            rows[last] = Math.Max(rows[last], needs);
        }
        double height = rows.Sum();
        page.LineHeights += height;
        return (t, height);
    }

    /// <summary>Space above and height of every line in a table cell.</summary>
    private static List<(double Before, double Pitch)> CellLines(TableCellData cell, double[] rowTops, double pageHeight, double rule)
    {
        var found = new List<(double, double)>();
        double depth = rowTops[cell.Row] - rule, room = depth - rowTops[Math.Min(cell.Row + cell.RowSpan, rowTops.Length - 1)];
        for (int i = 0; i < cell.Lines.Count; i++)
        {
            double size = SizeOf(cell.Lines[i]), baseline = pageHeight - BaselineFromTop(cell.Lines[i], pageHeight), pitch = size * 1.15;
            if (i + 1 < cell.Lines.Count && baseline - (pageHeight - BaselineFromTop(cell.Lines[i + 1], pageHeight)) is > 0 and double toNext) pitch = Math.Clamp(toNext, size * 0.9, pitch);
            double before = Math.Clamp(depth - baseline - pitch * AboveBaseline, 0, 400);
            depth -= before + pitch;
            found.Add((before, pitch));
        }
        // A cell filled to the brim must not make its row higher: first the space between the lines goes, then a little of the lines
        double spaces = found.Sum(f => f.Item1), over = spaces + found.Sum(f => f.Item2) - room;
        if (over <= 0) return found;
        double keep = spaces > over ? 1 - over / spaces : 0, shrink = spaces > over ? 1 : Math.Max(0.8, room / (room + over - spaces));
        return [.. found.Select(f => (f.Item1 * keep, f.Item2 * shrink))];
    }

    /// <summary>The upper edges of all rows and the lower edge of the last, from high to low.</summary>
    private static double[] RowTops(DetectedTable table)
    {
        double[] ys = [.. table.RowYs.OrderByDescending(y => y)];
        if (ys.Length == table.RowCount + 1) return ys;
        return [.. Enumerable.Range(0, table.RowCount + 1).Select(i => table.TopY - (table.TopY - table.BottomY) * i / table.RowCount)];
    }

    /// <summary>Word 2013 and later layout. Without this Word shows "Compatibility Mode" and places tables differently.</summary>
    private static void SetModernLayout(MainDocumentPart mainPart)
    {
        mainPart.AddNewPart<DocumentSettingsPart>().Settings = new W.Settings(new W.Compatibility(
            new W.CompatibilitySetting { Name = W.CompatSettingNameValues.CompatibilityMode, Uri = "http://schemas.microsoft.com/office/word", Val = "15" }));
    }
}
