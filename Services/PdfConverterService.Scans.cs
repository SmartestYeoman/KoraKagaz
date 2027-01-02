using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace KoraKagaz;

/// <summary>
/// Text that was read from a picture has places, but no look: its boxes jump up and down, and nobody noted size, font, bold or colour. All of that is taken from the
/// picture here, so that an exported scan looks like the paper and not like a ransom note.
/// </summary>
public static partial class PdfConverterService
{
    /// <summary>Words of a line without a wide gap between them. They get one size and stand on one height.</summary>
    private sealed class ScanPiece(List<StyledTextSpan> runs)
    {
        public readonly List<StyledTextSpan> Runs = runs;
        public readonly bool Indic = runs.Exists(r => PdfOperations.ContainsIndic(r.Text));
        public string Font = "Arial";
        public double Size, Base, Stroke;
        public bool Bold;
        public int Letters => Runs.Sum(r => r.Text.Length);
    }

    private static readonly string[] s_scanFonts = ["Arial", "Times New Roman", "Calibri", "Courier New", "Verdana", "Georgia", "Cambria"];

    private static IEnumerable<VisualLine> LinesOf(IEnumerable<PageBlock> blocks) => blocks.SelectMany(b => b switch
    {
        LinePageBlock l => [l.Line],
        TablePageBlock t => t.Table.Cells.Cast<TableCellData>().SelectMany(c => c.Lines),
        _ => Enumerable.Empty<VisualLine>()
    });

    private static List<PageBlock> WithLookOfScan(PdfEngine engine, int page, List<PageBlock> blocks)
    {
        if (LinesOf(blocks).SelectMany(l => l.Runs).FirstOrDefault(r => r.Lean is not null)?.Lean is not { } lean) return blocks;
        var view = new ScanView(engine, page, lean);
        var pieces = new Dictionary<VisualLine, List<ScanPiece>>(ReferenceEqualityComparer.Instance);
        foreach (VisualLine line in LinesOf(blocks).Where(l => l.Runs.Count > 0 && l.Runs.TrueForAll(r => r.Lean is not null)))
        {
            var parts = new List<ScanPiece>();
            for (int from = 0; from < line.Runs.Count;)
            {
                int to = from + 1;
                while (to < line.Runs.Count && !IsWideGap(line.Runs[to - 1], line.Runs[to])) to++;
                parts.Add(new ScanPiece(line.Runs.GetRange(from, to - from)));
                from = to;
            }
            pieces[line] = parts;
        }
        // Inside a table the cell tells where the words can be: the borders are out of the way, and a box that lies half beside its word finds it
        foreach (DetectedTable t in blocks.OfType<TablePageBlock>().Select(b => b.Table))
        {
            double[] ys = RowTops(t);
            const double Off = 1.4;
            foreach (TableCellData c in t.Cells)
            {
                if (c.IsMergedContinuation) continue;
                double l = t.ColXs[c.Col] + Off, r = t.ColXs[Math.Min(t.ColCount, c.Col + c.ColSpan)] - Off, top = ys[c.Row] - Off, bottom = ys[Math.Min(ys.Length - 1, c.Row + c.RowSpan)] + Off;
                foreach (VisualLine line in c.Lines)
                {
                    if (!pieces.TryGetValue(line, out List<ScanPiece>? parts)) continue;
                    StyledTextSpan first = parts[0].Runs[0], last = parts[^1].Runs[^1];
                    foreach (ScanPiece p in parts)
                        for (int i = 0; i < p.Runs.Count; i++)
                        {
                            StyledTextSpan s = p.Runs[i];
                            double from = Math.Max(l, ReferenceEquals(s, first) ? s.Left - 5 : s.Left), to = Math.Min(r, ReferenceEquals(s, last) ? s.Right + 5 : s.Right);
                            if (to - from < 2) continue;
                            p.Runs[i] = c.Lines.Count == 1 && top - bottom < 4 * s.FontSizePt ? s with { Left = from, Right = to, Top = top, Bottom = bottom } : s with { Left = from, Right = to };
                        }
                }
            }
        }
        // The boxes are often wider and higher than the words, or cover half of the next line
        foreach (ScanPiece p in pieces.Values.SelectMany(x => x))
            for (int i = 0; i < p.Runs.Count; i++) p.Runs[i] = view.Tight(p.Runs[i]);
        List<ScanPiece> all = [.. pieces.Values.SelectMany(p => p)];
        if (all.Count == 0) return blocks;

        string font = GuessFont(all);
        foreach (ScanPiece p in all)
        {
            p.Font = p.Indic ? "Nirmala UI" : font;
            p.Size = SizeByWidth(p) ?? p.Runs.Max(r => r.FontSizePt);
            double bottom = p.Runs.Min(r => r.Bottom), top = p.Runs.Max(r => r.Top);
            p.Base = view.BaseOf([.. p.Runs.Select(r => (r.Left, r.Right))], bottom, top) ?? p.Runs.Select(r => r.EffectiveBaselineY).Order().ElementAt(p.Runs.Count / 2);
            p.Stroke = view.Stroke(p.Runs[0].Left, p.Runs[^1].Right, p.Base, p.Size) / p.Size;
        }
        double usual = MiddleOf(all.Where(p => p.Stroke > 0 && !p.Indic), p => p.Stroke);
        foreach (ScanPiece p in all.Where(p => !p.Indic && usual > 0 && p.Stroke > usual * 1.2))
        {
            p.Bold = true;
            p.Size = SizeByWidth(p) ?? p.Size;
        }
        EvenOut(all);

        VisualLine Redone(VisualLine line)
        {
            if (!pieces.TryGetValue(line, out List<ScanPiece>? parts)) return line;
            var runs = new List<StyledTextSpan>();
            foreach (ScanPiece p in parts)
            {
                StyledTextSpan first = p.Runs[0], last = p.Runs[^1];
                double bottom = p.Base - p.Size * 0.21, top = p.Base + p.Size * 0.73;
                bool dark = view.Ground(first.Left - 1, bottom, last.Right + 1, top).Dark;
                runs.Add(first with
                {
                    Right = last.Right, Bottom = bottom, Top = top, BaselineY = p.Base, Text = VisualLine.JoinRunsText(p.Runs), FontName = p.Font, FontSizePt = p.Size, IsBold = p.Bold, IsItalic = false,
                    ColorHex = view.InkColour(first.Left, p.Base, last.Right, p.Base + p.Size * 0.5, dark), WholeWord = true, SpaceAfter = last.SpaceAfter
                });
            }
            return new VisualLine(runs.Min(r => r.Left), runs.Max(r => r.Right), runs.Min(r => r.Bottom), runs.Max(r => r.Top), runs);
        }

        return [.. blocks.Select(b =>
        {
            if (b is TablePageBlock t)
            {
                double[] ys = RowTops(t.Table);
                double thick = MiddleOf(t.Table.Cells.Cast<TableCellData>().SelectMany(c => new[] { c.Rules?.Top, c.Rules?.Left }).OfType<CellRule>(), r => r.Thickness);
                CellRule? Even(CellRule? rule) => rule is { } r && Math.Abs(r.Thickness - thick) < 0.7 ? r with { Thickness = thick } : rule;
                var cells = (TableCellData[,])t.Table.Cells.Clone();
                bool scanned = false;
                foreach (TableCellData c in t.Table.Cells) scanned |= c.Lines.Exists(pieces.ContainsKey);
                if (!scanned) return b;
                foreach (TableCellData c in t.Table.Cells)
                {
                    if (c.IsMergedContinuation) continue;
                    string? fill = c.FillHex;
                    if (fill is null && view.Ground(t.Table.ColXs[c.Col] + 2, ys[Math.Min(ys.Length - 1, c.Row + c.RowSpan)] + 2, t.Table.ColXs[Math.Min(t.Table.ColCount, c.Col + c.ColSpan)] - 2, ys[c.Row] - 2) is { Even: true, IsPaper: false } ground) fill = ground.Hex;
                    cells[c.Row, c.Col] = c with { Lines = [.. c.Lines.Select(Redone)], FillHex = fill, Rules = c.Rules is { } r ? new CellRules(Even(r.Top), Even(r.Bottom), Even(r.Left), Even(r.Right)) : null };
                }
                return new TablePageBlock(t.Table with { Cells = cells }) { Column = b.Column };
            }
            if (b is not LinePageBlock l || !pieces.ContainsKey(l.Line)) return b;
            VisualLine line = Redone(l.Line);
            string? banner = l.BannerFillHex ?? (view.Ground(line.Left - 2, line.Bottom, line.Right + 2, line.Top) is { Even: true, Dark: true } behind ? behind.Hex : null);
            return new LinePageBlock(line, banner) { Column = l.Column, Turned = l.Turned };
        })];
    }

    private static double MiddleOf<T>(IEnumerable<T> of, Func<T, double> value) => of.Select(value).Order().ToList() is { Count: > 0 } s ? s[s.Count / 2] : 0;

    /// <summary>The size at which the font sets the words as wide as they are printed.</summary>
    private static double? SizeByWidth(ScanPiece p)
    {
        var each = p.Runs.Where(r => r.Text.Length >= 3).Select(r => (Size: (r.Right - r.Left) / WidthOfOne(r.Text, p.Font, p.Bold), Weight: r.Text.Length)).Where(x => double.IsFinite(x.Size)).OrderBy(x => x.Size).ToList();
        int half = each.Sum(x => x.Weight) / 2;
        foreach (var (size, weight) in each) if ((half -= weight) <= 0) return Math.Clamp(size, 4, 200);
        return null;
    }

    private static double WidthOfOne(string text, string font, bool bold)
    {
        // Indian letters join, so only a real layout knows their width
        if (!PdfOperations.ContainsIndic(text) && NaturalWidth(text, new StyledTextSpan(0, 0, 0, 0, text, font, 1, bold, false, false, ""), 1) is { } wide) return wide;
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily(font), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal), 100, Brushes.Black, 1).Width / 100;
    }

    /// <summary>In the right font all words of a page ask for the same size. In a wrong one narrow and wide words disagree.</summary>
    private static string GuessFont(List<ScanPiece> pieces)
    {
        var lines = pieces.Where(p => !p.Indic).Select(p => p.Runs.Where(r => r.Text.Length >= 4 && r.Text.All(c => c is > ' ' and < (char)127 or ' ')).ToList()).Where(l => l.Count >= 3).Take(60).ToList();
        if (lines.Sum(l => l.Count) < 24) return "Arial";
        double Disagree(string font)
        {
            if (!s_installed.Value.Contains(font)) return double.MaxValue;
            var off = new List<double>();
            foreach (List<StyledTextSpan> line in lines)
            {
                double[] sizes = [.. line.Select(r => (r.Right - r.Left) / WidthOfOne(r.Text, font, false))];
                double middle = MiddleOf(sizes, s => s);
                off.AddRange(sizes.Select(s => Math.Abs(Math.Log(s / middle))));
            }
            return MiddleOf(off, x => x) + off.Average();
        }
        var tried = s_scanFonts.Select(f => (Font: f, Off: Disagree(f))).OrderBy(x => x.Off).ToList();
        // Arial unless another one is clearly better
        return tried[0].Off < 0.8 * tried.First(x => x.Font == "Arial").Off ? tried[0].Font : "Arial";
    }

    /// <summary>A page has few sizes. What is nearly the same becomes the same, short words follow the long ones.</summary>
    private static void EvenOut(List<ScanPiece> pieces)
    {
        var left = pieces.Where(p => p.Size > 0).OrderByDescending(p => p.Letters).ToList();
        while (left.Count > 0)
        {
            // The size that most letters have, within a few per cent
            double best = left.Take(40).MaxBy(p => left.Where(q => Near(q, p.Size)).Sum(q => q.Letters))!.Size;
            var same = left.Where(q => Near(q, best)).ToList();
            double size = 0;
            int half = same.Sum(q => q.Letters) / 2;
            foreach (ScanPiece q in same.OrderBy(q => q.Size)) { size = q.Size; if ((half -= q.Letters) <= 0) break; }
            size = Math.Round(size * 4) / 4;
            foreach (ScanPiece q in same) q.Size = size;
            left.RemoveAll(same.Contains);
        }
        static bool Near(ScanPiece q, double size) => Math.Abs(q.Size - size) <= size * (q.Letters >= 20 ? 0.05 : q.Letters >= 8 ? 0.09 : 0.18);
    }

    /// <summary>
    /// Leaves out the picture whose text was read, or else everything would stand there twice, and puts in what is on it besides: logos, stamps, signatures.
    /// A small picture with a word or two in it, such as a logo, stays as it is, and its words go.
    /// </summary>
    private static List<PageBlock> PartScan(PdfEngine engine, int page, List<PageBlock> blocks, List<PageEmbeddedImage> images, out bool unread)
    {
        unread = false;
        List<StyledTextSpan> read = [.. LinesOf(blocks).SelectMany(l => l.Runs).Where(r => r.Lean is not null)];
        if (read.Count == 0) return blocks;
        PdfPageSize size = engine.PageSizes[page];
        static bool In(PageEmbeddedImage i, StyledTextSpan s) => (s.Left + s.Right) / 2 is var x && (s.Bottom + s.Top) / 2 is var y && x > i.Left && x < i.Right && y > i.Bottom && y < i.Top;
        var areas = new List<PdfRect>();
        var kept = new List<PageEmbeddedImage>();
        foreach (PageEmbeddedImage i in images.ToList())
        {
            int words = read.Where(s => In(i, s)).Sum(s => s.Text.Split(' ').Length);
            if (words == 0) continue;
            if (words <= 4 && (i.Right - i.Left) * (i.Top - i.Bottom) < 0.12 * size.WidthPt * size.HeightPt) { kept.Add(i); continue; }
            areas.Add(new PdfRect(i.Left, i.Top, i.Right, i.Bottom));
            images.Remove(i);
        }
        if (read.Exists(s => !kept.Exists(i => In(i, s)) && !areas.Exists(a => (s.Left + s.Right) / 2 > a.Left && (s.Left + s.Right) / 2 < a.Right && (s.Bottom + s.Top) / 2 > a.Bottom && (s.Bottom + s.Top) / 2 < a.Top)))
            areas = [new PdfRect(0, size.HeightPt, size.WidthPt, 0)];

        var view = areas.Count == 0 ? null : new ScanView(engine, page, read[0].Lean!.Value);
        // A letter or two read out of a logo
        bool Junk(StyledTextSpan s) => s.Lean is not null && (kept.Exists(i => In(i, s)) || view is not null && s.Text.Trim().Length <= 2 && !view.Ground(s.Left - s.FontSizePt * 0.3, s.Bottom, s.Right + s.FontSizePt * 0.3, s.Top).Even
            && view.Ground(s.Left - s.FontSizePt, s.Bottom - s.FontSizePt * 0.3, s.Right + s.FontSizePt, s.Top + s.FontSizePt * 0.3) is { IsPaper: false });
        blocks = [.. blocks.Select(b => b is LinePageBlock { Turned.Count: 0 } l && l.Line.Runs.Exists(Junk) ? l with { Line = l.Line with { Runs = [.. l.Line.Runs.Where(r => !Junk(r))] } } : b).Where(b => b is not LinePageBlock { Turned.Count: 0, Line.Runs.Count: 0 })];
        if (view is null) return blocks;

        var words2 = LinesOf(blocks).SelectMany(l => l.Runs).Select(r => new PdfRect(r.Left - 1.5, r.EffectiveBaselineY + r.FontSizePt * 0.95, r.Right + 1.5, r.EffectiveBaselineY - r.FontSizePt * 0.3));
        var rules = new List<PdfRect>();
        var fills = new List<PdfRect>();
        foreach (DetectedTable t in blocks.OfType<TablePageBlock>().Select(b => b.Table))
        {
            double[] ys = RowTops(t);
            foreach (TableCellData c in t.Cells)
            {
                if (c.IsMergedContinuation) continue;
                double l = t.ColXs[c.Col], r = t.ColXs[Math.Min(t.ColCount, c.Col + c.ColSpan)], top = ys[c.Row], bottom = ys[Math.Min(ys.Length - 1, c.Row + c.RowSpan)];
                const double Near = 2.4;
                rules.AddRange([new(l - Near, top + Near, r + Near, top - Near), new(l - Near, bottom + Near, r + Near, bottom - Near), new(l - Near, top + Near, l + Near, bottom - Near), new(r - Near, top + Near, r + Near, bottom - Near)]);
                if (c.FillHex is not null) fills.Add(new(l, top, r, bottom));
            }
        }
        images.InsertRange(0, view.Pictures(areas, words2, rules, fills, out unread));
        return blocks;
    }
}
