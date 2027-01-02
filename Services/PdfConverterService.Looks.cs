namespace KoraKagaz;

/// <summary>What a page looks like besides its words, for exports that are to look the same.</summary>
public static partial class PdfConverterService
{
    /// <summary>
    /// The page in reading order when its text runs in columns, else null. A headline, a table or a line of text that reaches over the gap between the columns
    /// parts the page: what is above it is read first, column by column, then it, then what is below.
    /// </summary>
    private static List<PageBlock>? InColumns(List<PageBlock> tables, List<StyledTextSpan> free, PageVectorGraphics vectors, double pageWidth)
    {
        var narrow = free.Where(s => s.Right - s.Left <= pageWidth * 0.56).Select(s => (s.Left, s.Right, s.Top, s.Bottom)).ToList();
        List<(double Left, double Right)> columns = DetectHorizontalColumns(narrow, pageWidth, mayCross: Math.Clamp(narrow.Count * 15 / 100, 1, 4));
        if (columns.Count < 2) columns = TightColumns(narrow, pageWidth);
        if (columns.Count is < 2 or > 3) return null;
        double[] gaps = [.. columns.Skip(1).Select(c => c.Left)];
        bool Across(double left, double right) => right - left > pageWidth * 0.56 || gaps.Any(x => left < x - 4 && right > x + 4);
        int ColumnOf(double left, double right) => 1 + gaps.Count(x => (left + right) / 2 >= x);

        // Whole lines decide, since one line can be many pieces
        var inColumn = new List<PageBlock>();
        var across = new List<PageBlock>();
        LinePageBlock Block(VisualLine l, int column) => new(l, FindCoveringFillHex(vectors.FillRects, l.Left, l.Right, l.Bottom, l.Top, minCoverage: 0.7)) { Column = column };
        var wide = free.Where(s => Across(s.Left, s.Right)).ToList();
        across.AddRange(GroupSpansIntoVisualLines(wide).Select(l => Block(l, 0)));
        // Bold or coloured words of a line that reaches across belong to it
        var rest = new List<StyledTextSpan>();
        foreach (StyledTextSpan s in free.Except(wide, ReferenceEqualityComparer.Instance).Cast<StyledTextSpan>())
        {
            int at = across.FindIndex(b => Math.Abs(((LinePageBlock)b).Line.Runs[0].EffectiveBaselineY - s.EffectiveBaselineY) < 1.5 && ((LinePageBlock)b).Line is var l && s.Left - l.Right < s.FontSizePt * 1.2 && l.Left - s.Right < s.FontSizePt * 1.2);
            if (at < 0) { rest.Add(s); continue; }
            across[at] = Block(GroupSpansIntoVisualLines([.. ((LinePageBlock)across[at]).Line.Runs, s])[0], 0);
        }
        int prose = 0;
        for (int c = 1; c <= columns.Count; c++)
        {
            List<VisualLine> lines = GroupSpansIntoVisualLines([.. rest.Where(s => ColumnOf(s.Left, s.Right) == c)]);
            if (lines.Count(l => l.PlainText.Trim() is var t && t.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 3 && !IsSummableNumeric(t)) >= 3) prose++;
            inColumn.AddRange(lines.Select(l => Block(l, c)));
        }
        if (prose < 2) return null;
        foreach (PageBlock t in tables)
        {
            DetectedTable table = ((TablePageBlock)t).Table;
            if (Across(table.LeftX, table.RightX)) across.Add(t); else inColumn.Add(t with { Column = ColumnOf(table.LeftX, table.RightX) });
        }

        var ordered = new List<PageBlock>();
        across.Sort((a, b) => b.TopY.CompareTo(a.TopY));
        foreach (PageBlock? part in across.Cast<PageBlock?>().Append(null))
        {
            List<PageBlock> above = part is null ? inColumn : [.. inColumn.Where(b => (b.TopY + b.BottomY) / 2 > (part.TopY + part.BottomY) / 2)];
            ordered.AddRange(above.OrderBy(b => b.Column).ThenByDescending(b => b.TopY));
            inColumn = [.. inColumn.Except(above)];
            if (part is not null) ordered.Add(part);
        }
        return ordered;
    }

    /// <summary>
    /// Small print is often set in columns with hardly any space between them. There the lines tell: many begin at exactly the same place, those before it are
    /// nearly as wide as their column, and none runs over it.
    /// </summary>
    private static List<(double Left, double Right)> TightColumns(List<(double Left, double Right, double Top, double Bottom)> lines, double pageWidth)
    {
        if (lines.Count < 30) return [];
        double left = lines.Min(l => l.Left);
        var starts = new List<double> { left };
        foreach (var same in lines.GroupBy(l => Math.Round(l.Left)).Where(g => g.Count() >= 10).OrderBy(g => g.Key))
        {
            double x = same.Min(l => l.Left);
            if (x - starts[^1] < pageWidth * 0.2 || pageWidth - x < pageWidth * 0.14) continue;
            if (lines.Count(l => l.Left < x - 4 && l.Right > x + 1) > lines.Count / 50) continue;
            var before = lines.Where(l => l.Left >= starts[^1] - 2 && l.Right <= x + 1).ToList();
            if (before.Count < 10 || before.Count(l => l.Right - l.Left > 0.7 * (x - starts[^1])) < before.Count * 0.6) continue;
            starts.Add(x);
        }
        if (starts.Count < 2) return [];
        return [.. starts.Select((x, i) => (i == 0 ? 0 : x - 1, i + 1 < starts.Count ? starts[i + 1] - 1 : pageWidth))];
    }

    /// <summary>
    /// The first or last row of a table is often a bar of colour with borders in the same colour, which nobody can see. The lines of the columns run into it,
    /// and its words stand in those columns, so its edges count as rules.
    /// </summary>
    private static List<VectorHLine> ColouredRows(List<VectorVLine> columns, List<VectorFillRect> fills, List<StyledTextSpan> spans)
    {
        var found = new List<VectorHLine>();
        double[] xs = ClusterCoords([.. columns.Select(v => v.X)], tolerance: 2.2, descending: false);
        if (xs.Length < 3) return found;
        double left = xs[0], right = xs[^1];
        foreach (bool above in new[] { true, false })
        {
            double end = above ? columns.Max(v => v.Y2) : columns.Min(v => v.Y1);
            if (ClusterCoords([.. columns.Where(v => Math.Abs((above ? v.Y2 : v.Y1) - end) < 1.5).Select(v => v.X)], tolerance: 2.2, descending: false).Length < 3) continue;
            foreach (var colour in fills.Where(f => f.Right > left - 3 && f.Left < right + 3 && f.Left > left - 4 && f.Right < right + 4 && (above ? f.Bottom > end - 1.5 && f.Bottom < end + 3.5 : f.Top < end + 1.5 && f.Top > end - 3.5)).GroupBy(f => f.FillHex))
            {
                double top = colour.Max(f => f.Top), bottom = colour.Min(f => f.Bottom), covered = 0, reach = left;
                foreach (VectorFillRect f in colour.OrderBy(f => f.Left)) { covered += Math.Max(0, f.Right - Math.Max(reach, f.Left)); reach = Math.Max(reach, f.Right); }
                if (covered < 0.9 * (right - left) || top - bottom is < 7 or > 60 || IsNearWhiteHex(colour.Key)) continue;
                int inColumns = spans.Where(s => (s.Top + s.Bottom) / 2 < top && (s.Top + s.Bottom) / 2 > bottom && s.Left > left - 3 && s.Right < right + 3).Select(s => Array.FindLastIndex(xs, x => x <= (s.Left + s.Right) / 2)).Distinct().Count();
                if (inColumns < 2) continue;
                found.Add(new VectorHLine(left, right, top, 0.1, colour.Key));
                found.Add(new VectorHLine(left, right, bottom, 0.1, colour.Key));
                // The columns go on through the bar, except where a title runs across them
                columns.AddRange(xs.Where(x => x < left + 3 || x > right - 3 || !spans.Exists(s => (s.Top + s.Bottom) / 2 < top && (s.Top + s.Bottom) / 2 > bottom && s.Left < x - 1 && s.Right > x + 1)).Select(x => new VectorVLine(x, bottom - 1, top + 1, 0.1, colour.Key)));
                break;
            }
        }
        return found;
    }

    /// <summary>Two edges that stand closer than any text could count as one, in the middle between them.</summary>
    private static double[] WithoutSlits(double[] edges)
    {
        var kept = new List<double>();
        for (int i = 0; i < edges.Length; i++)
        {
            if (i + 1 < edges.Length && Math.Abs(edges[i + 1] - edges[i]) < 4.5) { kept.Add((edges[i] + edges[i + 1]) / 2); i++; }
            else kept.Add(edges[i]);
        }
        return [.. kept];
    }

    /// <summary>
    /// A title bar, an address and a list below each other have rules one under the other as well, but they are not one table. Where nothing stands between
    /// two rules, or text with a wide blank above and below it, one table ends and the next begins.
    /// </summary>
    private static IEnumerable<List<VectorHLine>> WhereTablesEnd(List<VectorHLine> rules, List<StyledTextSpan> spans, HashSet<int> taken)
    {
        double left = rules.Min(h => h.X1), right = rules.Max(h => h.X2);
        double[] ys = ClusterCoords([.. rules.Select(h => h.Y)], tolerance: 2.2, descending: true);
        var bands = new List<(double Top, double Bottom, double Above, double Below, double Line)>();
        for (int i = 0; i + 1 < ys.Length; i++)
        {
            StyledTextSpan[] on = [.. spans.Where((s, n) => !taken.Contains(n) && (s.Left + s.Right) / 2 >= left - 4 && (s.Left + s.Right) / 2 <= right + 4 && (s.Top + s.Bottom) / 2 < ys[i] && (s.Top + s.Bottom) / 2 > ys[i + 1])];
            bands.Add(on.Length == 0 ? (ys[i], ys[i + 1], double.MaxValue, double.MaxValue, 10)
                : (ys[i], ys[i + 1], ys[i] - on.Max(s => s.Top), on.Min(s => s.Bottom) - ys[i + 1], on.Average(s => Math.Max(6, s.Top - s.Bottom))));
        }
        double[] usual = [.. bands.Where(b => b.Above < double.MaxValue).Select(b => Math.Max(b.Above, b.Below) / b.Line).Order()];
        double blank = usual.Length == 0 ? 0 : usual[usual.Length / 2];
        double from = ys[0] + 3;
        foreach (var b in bands)
        {
            bool empty = b.Above == double.MaxValue;
            if (empty ? b.Top - b.Bottom < b.Line * 2 : b.Above < b.Line * 1.2 || b.Below < b.Line * 1.2 || Math.Min(b.Above, b.Below) / b.Line < blank * 1.8) continue;
            yield return [.. rules.Where(h => h.Y <= from && h.Y >= b.Top - 2.3)];
            from = b.Bottom + 2.3;
        }
        yield return from > ys[0] ? rules : [.. rules.Where(h => h.Y <= from)];
    }

    /// <summary>The rules that are really drawn round every cell, and the colour really laid behind it. A program that opens the export then draws these and no others.</summary>
    private static DetectedTable WithDrawnRules(DetectedTable table, PageVectorGraphics page)
    {
        double[] ys = RowTops(table);
        // Rules lie on the edge of a cell or a little beside it
        const double near = 2.6;
        VectorHLine[] flat = [.. page.HLines.Where(h => h.Y <= table.TopY + near && h.Y >= table.BottomY - near && h.X2 > table.LeftX && h.X1 < table.RightX)];
        VectorVLine[] upright = [.. page.VLines.Where(v => v.X >= table.LeftX - near && v.X <= table.RightX + near && v.Y2 > table.BottomY && v.Y1 < table.TopY)];

        static CellRule? Best(IEnumerable<(double At, double From, double To, double Thickness, string Hex)> near, double from, double to)
        {
            // Pieces of one rule count together
            var places = near.Select(r => (r.At, Long: Math.Min(r.To, to) - Math.Max(r.From, from), r.Thickness, r.Hex)).Where(r => r.Long > 0)
                .GroupBy(r => Math.Round(r.At * 2)).Select(g => (At: g.Average(r => r.At), Long: g.Sum(r => r.Long), Thickness: g.Max(r => r.Thickness), g.MaxBy(r => r.Long).Hex))
                .Where(r => r.Long >= (to - from) * 0.48).OrderBy(r => r.At).ToList();
            if (places.Count == 0) return null;
            var widest = places.MaxBy(r => r.Thickness);
            bool twice = places.Count > 1 && places[^1].At - places[0].At > Math.Max(0.9, widest.Thickness * 1.2);
            return new CellRule(widest.Hex, widest.Thickness, twice);
        }

        var cells = (TableCellData[,])table.Cells.Clone();
        for (int r = 0; r < table.RowCount; r++)
            for (int c = 0; c < table.ColCount; c++)
            {
                TableCellData cell = cells[r, c];
                if (cell.IsMergedContinuation) continue;
                double top = ys[r], bottom = ys[Math.Min(r + cell.RowSpan, table.RowCount)], left = table.ColXs[c], right = table.ColXs[Math.Min(c + cell.ColSpan, table.ColCount)];
                CellRule? Flat(double y) => Best(flat.Where(h => Math.Abs(h.Y - y) <= near).Select(h => (h.Y, h.X1, h.X2, h.Thickness, h.ColorHex)), left, right);
                CellRule? Upright(double x) => Best(upright.Where(v => Math.Abs(v.X - x) <= near).Select(v => (v.X, v.Y1, v.Y2, v.Thickness, v.ColorHex)), bottom, top);
                var rules = new CellRules(Flat(top), Flat(bottom), Upright(left), Upright(right));
                cells[r, c] = cell with
                {
                    Rules = rules,
                    HasTopBorder = rules.Top is not null, HasBottomBorder = rules.Bottom is not null, HasLeftBorder = rules.Left is not null, HasRightBorder = rules.Right is not null,
                    FillHex = FindCoveringFillHex(page.FillRects, left, right, bottom, top, 0.55) ?? cell.FillHex
                };
            }
        return table with { Cells = cells };
    }
}
