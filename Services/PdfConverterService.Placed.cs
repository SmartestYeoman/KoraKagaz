using System.Globalization;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace KoraKagaz;

/// <summary>What stands where on a page, shared by the exports that place everything themselves: slides and web pages. Points from the top left corner.</summary>
public static partial class PdfConverterService
{
    /// <summary>Lines that belong together. <paramref name="Base"/>: the height every line stands on.</summary>
    private sealed record PlacedText(List<LinePageBlock> Lines, double Left, double Right, double[] Base, double Size, bool Justified, W.JustificationValues Align)
    {
        /// <summary>From one line to the next.</summary>
        public double Pitch => Lines.Count > 1 ? Math.Max(Size * 0.8, (Base[^1] - Base[0]) / (Lines.Count - 1)) : Size * 1.2;
        public bool OnDark { get; init; }

        /// <summary>Two lines and nothing else as wide near them: nobody can tell whether the first was full or just ended, so it ends where it ended.</summary>
        public bool Alone { get; init; }

        /// <summary>Room to the right that lets no line take up a word of the next one, though every line has a little more than it needs.</summary>
        public double Slack
        {
            get
            {
                double slack = 8;
                for (int i = 1; i < Lines.Count && !Justified; i++)
                    if (!EndsBefore(i)) slack = Math.Min(slack, (Lines[i - 1].Line.Right + Needs(i) - Right) / 2);
                return Justified ? ParagraphSlack : Math.Max(ParagraphSlack, slack);
            }
        }

        private double Needs(int line)
        {
            StyledTextSpan last = Lines[line - 1].Line.Runs[^1], next = Lines[line].Line.Runs[0];
            return (next.Right - next.Left) * next.Text.Split(' ', 2)[0].Length / Math.Max(1, next.Text.Length) + last.FontSizePt * 0.25;
        }

        /// <summary>The line was ended on purpose: the next word would still have had room. A little less counts too, since Word presses the spaces of a full line together.</summary>
        public bool EndsBefore(int line) => Alone || Right + ParagraphSlack - Lines[line - 1].Line.Right > Needs(line) * 0.7;
    }

    /// <summary>The page in reading order: tables as they are, lines gathered into paragraphs. Text on its side is left to <see cref="TurnedOn"/>.</summary>
    private static IEnumerable<(DetectedTable? Table, PlacedText? Text)> Placed(List<PageBlock> blocks, double pageHeight)
    {
        blocks = [.. blocks.Where(b => b is TablePageBlock || b is LinePageBlock { Turned.Count: 0, IsSeal: false } l && l.Line.Runs.Count > 0 && !l.Line.Runs.All(r => PdfEngine.BarCodeFont().IsMatch(r.FontName)))];
        for (int from = 0; from < blocks.Count;)
        {
            int to = from;
            while (to < blocks.Count && blocks[to].Column == blocks[from].Column) to++;
            List<PageBlock> part = blocks.GetRange(from, to - from);
            from = to;
            double left = part.Min(LeftOf), right = part.Max(RightOf), gap = ComputeMedianBlockGap(part);
            for (int i = 0; i < part.Count;)
            {
                if (part[i] is TablePageBlock t) { i++; yield return (t.Table, null); continue; }
                var lines = new List<LinePageBlock> { (LinePageBlock)part[i++] };
                while (i < part.Count && part[i] is LinePageBlock next && !HasWideGap(lines[^1].Line) && !HasWideGap(next.Line) && CanReflowIntoParagraph(lines[^1], next, left, lines.Max(l => l.Line.Right), gap)) { lines.Add(next); i++; }
                double l0 = lines.Min(l => l.Line.Left), r0 = lines.Max(l => l.Line.Right);
                // The longest of two lines always reaches its own edge, so two lines are measured against the column
                bool alone = lines.Count == 2 && !part.Any(b => !lines.Contains(b) && RightOf(b) > r0 - 3 * SizeOf(lines[0].Line));
                bool justified = lines.Count > 1 && !alone && IsJustifiedParagraph(lines, lines.Count > 2 ? r0 : right);
                yield return (null, new PlacedText(lines, l0, r0, [.. lines.Select(l => BaselineFromTop(l.Line, pageHeight))], lines.Max(l => SizeOf(l.Line)), justified,
                    justified ? W.JustificationValues.Both : lines.Count > 1 ? W.JustificationValues.Left : DetectLineAlignment(lines[0].Line, left, right)) { OnDark = IsBanner(lines[0], out _), Alone = alone });
            }
        }
    }

    private static List<StyledTextSpan> TurnedOn(List<PageBlock> blocks) => [.. blocks.OfType<LinePageBlock>().SelectMany(b => b.Turned).Where(s => !PdfEngine.BarCodeFont().IsMatch(s.FontName))];

    /// <summary>Everything on the page that is no text and no table: pictures, and what is drawn. Drawn things come first, they lie behind.</summary>
    /// <param name="looks">The page is to look as it does in the PDF. A scan that was read badly then stays the picture it is. Without it the words matter more, as in a spreadsheet.</param>
    private static List<PageEmbeddedImage> PicturesOf(PdfEngine engine, PdfOperations.PageDrawings drawings, int page, ref List<PageBlock> blocks, bool looks = false)
    {
        // Only what was read from the picture may stand in for it. A page number typed onto a scan does not.
        string read = string.Join(' ', LinesOf(blocks).SelectMany(l => l.Runs).Where(r => r.Lean is not null).Select(r => r.Text));
        bool scan = looks && read.Length > 0 && engine.IsScan(page), unread = scan && (TextQualitySanitizer.PlainWordShare(read, 5) < 0.75 || Jumble([.. LinesOf(blocks).Select(l => l.Runs)]) > 0.06);
        List<PageEmbeddedImage> images = AsSeen(engine, page, engine.GetPageEmbeddedImages(page, skipFullPageBackdrop: read.Length > 0 && !unread));
        if (!unread)
        {
            List<PageBlock> all = blocks;
            blocks = PartScan(engine, page, blocks, images, out bool left);
            if (unread = scan && left) (blocks, images) = (all, AsSeen(engine, page, engine.GetPageEmbeddedImages(page, skipFullPageBackdrop: false)));
        }
        if (unread)
        {
            AppLogger.Info("Convert", $"Page {page + 1} stays a picture: too little of it could be read");
            // What was typed onto it, such as a page number, is no part of the picture
            blocks = [.. blocks.SelectMany(b => !LinesOf([b]).SelectMany(l => l.Runs).Any(r => r.Lean is not null) ? [b]
                : LinesOf([b]).Select(l => l.Runs.FindAll(r => r.Lean is null)).Where(typed => typed.Count > 0).SelectMany(typed => GroupSpansIntoVisualLines(typed)).Select(l => (PageBlock)new LinePageBlock(l, null)))];
        }
        PdfPageSize size = engine.PageSizes[page];
        PageCoordMap map = engine.GetPageCoordMap(page, Math.Max(1.0, size.WidthPt), Math.Max(1.0, size.HeightPt), 0);
        var (marks, tables, rules, fills) = DrawnByWord(blocks, size.HeightPt);
        // In a spreadsheet pictures lie over the cells, so what stands behind a table is left out there
        List<PageEmbeddedImage> drawn = looks && map.IsValid ? drawings.Get(page, marks, tables, rules, fills, map.PdfRectToDip) : drawings.Get(page, [.. marks, .. tables], [], [], [], _ => System.Windows.Rect.Empty);
        return [.. drawn, .. images, .. engine.Seals.Where(s => s.Page == page).Select(s => s.Look)];
    }

    /// <summary>
    /// How much of the text that was read from a page would lie over other text or off its line. On 60 real scans clean print had up to 0.03;
    /// handwriting, warped photocopies and stamp papers had 0.06 to 1, and their copies could not be read any more.
    /// </summary>
    internal static double Jumble(IReadOnlyList<List<StyledTextSpan>> lines)
    {
        var boxes = lines.SelectMany(l => l).Where(r => r.Lean is not null).Select(r => (L: r.Left, R: r.Right, B: r.EffectiveBaselineY, T: r.EffectiveBaselineY + r.FontSizePt * 0.7)).ToList();
        double all = 0, over = 0, long_ = 0, off = 0;
        for (int i = 0; i < boxes.Count; i++)
        {
            var a = boxes[i];
            double area = (a.R - a.L) * (a.T - a.B), hit = 0;
            for (int j = 0; j < boxes.Count; j++)
                if (j != i) hit += Math.Max(0, Math.Min(a.R, boxes[j].R) - Math.Max(a.L, boxes[j].L)) * Math.Max(0, Math.Min(a.T, boxes[j].T) - Math.Max(a.B, boxes[j].B));
            all += area;
            over += Math.Min(area, hit);
        }
        foreach (List<StyledTextSpan> line in lines)
        {
            double at = LineOf(line);
            foreach (StyledTextSpan r in line.Where(r => r.Lean is not null))
            {
                long_ += r.Right - r.Left;
                if (Math.Abs(r.EffectiveBaselineY - at) > 0.25 * r.FontSizePt) off += r.Right - r.Left;
            }
        }
        return all <= 0 || long_ <= 0 ? 0 : over / all + off / long_;
    }

    private static void NotePicture(ICollection<int>? stayedPictures, PdfEngine engine, int page, List<PageBlock> blocks)
    {
        if (stayedPictures is not null && engine.IsScan(page) && !LinesOf(blocks).SelectMany(l => l.Runs).Any(r => r.Lean is not null)) stayedPictures.Add(page);
    }

    /// <summary>What to tell about scanned pages that are still pictures in the new file, or nothing.</summary>
    public static string AboutPictures(int stayed, bool recognised) => stayed == 0 ? "" : recognised
        ? $"{Words.N(stayed, "page")} could not be read well enough and stayed {(stayed == 1 ? "a picture" : "pictures")}."
        : $"{Words.N(stayed, "scanned page")} stayed {(stayed == 1 ? "a picture" : "pictures")}. Turn on text recognition to be able to edit clear print.";

    /// <summary>A piece of a line, ready to be written: how much further apart its letters stand than the font sets them, and the space before it.</summary>
    private readonly record struct PlacedRun(string Text, StyledTextSpan Style, double Spread, double Rise, double Hole);

    /// <summary>
    /// The pieces of a line with the spaces between them. Each piece is as wide as on the page whatever font stands in: the letters move by hundredths of a point.
    /// A wide gap comes back as a hole.
    /// </summary>
    private static List<PlacedRun> RunsOf(List<StyledTextSpan> runs, bool spread = true)
    {
        double line = LineOf(runs);
        var placed = new List<PlacedRun>();
        // "1.    Count": more than a space, less than a column. The gap itself grows, not the letters after it.
        bool Roomy(StyledTextSpan a, StyledTextSpan b) => b.Left - a.Right > 0.55 * Math.Max(a.FontSizePt, b.FontSizePt);
        double Spread(string text, StyledTextSpan style, double wide) => !spread || PdfOperations.ContainsIndic(text) || NaturalWidth(text, style, style.FontSizePt) is not { } natural || natural < 1 ? 0
            : (wide - natural) / text.Length is var each && Math.Abs(each) < style.FontSizePt * 0.25 ? each : 0;
        for (int i = 0; i < runs.Count; i++)
        {
            StyledTextSpan r = runs[i];
            string text = r.Text;
            double from = r.Left, hole = 0;
            if (i > 0)
            {
                StyledTextSpan before = runs[i - 1];
                if (IsWideGap(before, r)) hole = Math.Max(0, r.Left - before.Right);
                else if (VisualLine.SpaceBetween(before, r))
                {
                    if (Roomy(before, r))
                    {
                        StyledTextSpan gap = SpaceIsPlain(before, r) ? Plain(before) : before;
                        // Where nothing can be moved by points, more than one space does it
                        if (!spread) { placed.Add(new PlacedRun(new string(' ', Math.Max(1, (int)Math.Round((r.Left - before.Right) / (NaturalWidth(" ", gap, gap.FontSizePt) ?? gap.FontSizePt * 0.25)))), gap, 0, 0, 0)); }
                        else
                        placed.Add(new PlacedRun(" ", gap, r.Left - before.Right - (NaturalWidth(" ", gap, gap.FontSizePt) ?? gap.FontSizePt * 0.25), 0, 0));
                    }
                    else if (SpaceIsPlain(before, r)) placed.Add(new PlacedRun(" ", Plain(before), Spread(" ", before, r.Left - before.Right), 0, 0));
                    else (text, from) = (" " + text, before.Right);
                }
            }
            placed.Add(new PlacedRun(text, r, Spread(text, r, r.Right - from), r.EffectiveBaselineY - line is var rise && Math.Abs(rise) >= 0.5 ? rise : 0, hole));
        }
        return placed;
    }

    /// <summary>Dark text on white paper stays readable when the PDF hid white words; on a dark ground white stays white.</summary>
    private static string InkOf(StyledTextSpan style, bool onDark)
    {
        string hex = (style.ColorHex ?? "").TrimStart('#').ToUpperInvariant();
        return hex.Length != 6 ? onDark ? "FFFFFF" : "111827" : !onDark && style.Behind is null && IsNearWhiteHex(hex) ? "1F1F1F" : hex;
    }

    /// <summary>How the lines of a cell stand to its edges.</summary>
    private static W.JustificationValues AlignOf(DetectedTable table, TableCellData cell) =>
        DetectTableCellAlignment(cell.Lines, table.ColXs[cell.Col], table.ColXs[Math.Min(table.ColCount, cell.Col + cell.ColSpan)]);

    /// <summary>
    /// A note that runs over its empty neighbours gets their places, or Word and PowerPoint break it into the width of its own column and the row grows over what follows.
    /// </summary>
    internal static DetectedTable WithRoomForNotes(DetectedTable table)
    {
        TableCellData[,]? cells = null;
        static bool Same(CellRule? a, CellRule? b) => a is null == b is null;
        for (int r = 0; r < table.RowCount; r++)
            for (int c = 0; c < table.ColCount; c++)
            {
                TableCellData cell = (cells ?? table.Cells)[r, c];
                if (cell.IsMergedContinuation || cell.RowSpan != 1 || cell.Lines.Count == 0) continue;
                double reach = cell.Lines.Max(l => l.Right);
                int end = c + cell.ColSpan;
                while (end < table.ColCount && reach > table.ColXs[end] + 2 && table.Cells[r, end] is { IsMergedContinuation: false, RowSpan: 1, ColSpan: 1, Lines.Count: 0 } next
                    && next.Rules?.Left is null && Same(next.Rules?.Top, cell.Rules?.Top) && Same(next.Rules?.Bottom, cell.Rules?.Bottom) && next.FillHex == cell.FillHex) end++;
                if (end == c + cell.ColSpan || (end < table.ColCount && reach > table.ColXs[end] + 2)) continue;
                cells ??= (TableCellData[,])table.Cells.Clone();
                CellRule? right = table.Cells[r, end - 1].Rules?.Right;
                cells[r, c] = cell with { ColSpan = end - c, Rules = cell.Rules is { } own ? own with { Right = right } : null };
                for (int i = c + cell.ColSpan; i < end; i++) cells[r, i] = cells[r, i] with { IsMergedContinuation = true };
            }
        return cells is null ? table : table with { Cells = cells };
    }

    /// <summary>The cell that a merged place belongs to.</summary>
    private static TableCellData OwnerOf(DetectedTable table, int row, int col)
    {
        for (int r = row; r >= 0; r--)
            for (int c = col; c >= 0; c--)
                if (table.Cells[r, c] is { IsMergedContinuation: false } cell && r + cell.RowSpan > row && c + cell.ColSpan > col) return cell;
        return table.Cells[row, col];
    }

    private static string Pt(double value) => Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
}
