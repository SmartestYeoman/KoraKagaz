using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;
using X = DocumentFormat.OpenXml.Drawing.Spreadsheet;

namespace KoraKagaz;

/// <summary>
/// An Excel sheet that looks like the page: the columns are as wide and the rows as high as on the page, every cell keeps its font, colour, borders and the way its
/// number is written. Numbers and dates stay numbers and dates, and a total whose sum is right becomes a formula. Nothing is added that is not in the PDF.
/// </summary>
public static partial class PdfConverterService
{
    private const double IndentWide = 6.75, CellPad = 5;

    /// <summary>All looks used in a workbook, each kept once.</summary>
    private sealed class SheetStyles
    {
        private readonly List<string> _fonts = [], _fills = [], _borders = [], _looks = [], _codes = [];
        private readonly S.Stylesheet _sheet = new(
            new S.NumberingFormats(),
            new S.Fonts(new S.Font(new S.FontSize { Val = 11 }, new S.FontName { Val = "Calibri" })),
            new S.Fills(new S.Fill(new S.PatternFill { PatternType = S.PatternValues.None }), new S.Fill(new S.PatternFill { PatternType = S.PatternValues.Gray125 })),
            new S.Borders(new S.Border(new S.LeftBorder(), new S.RightBorder(), new S.TopBorder(), new S.BottomBorder(), new S.DiagonalBorder())),
            new S.CellStyleFormats(new S.CellFormat { NumberFormatId = 0U, FontId = 0U, FillId = 0U, BorderId = 0U }),
            new S.CellFormats(new S.CellFormat { NumberFormatId = 0U, FontId = 0U, FillId = 0U, BorderId = 0U, FormatId = 0U }),
            new S.CellStyles(new S.CellStyle { Name = "Normal", FormatId = 0U, BuiltinId = 0U }));

        private static uint Once(List<string> known, OpenXmlElement made, OpenXmlCompositeElement into, uint first)
        {
            int at = known.IndexOf(made.OuterXml);
            if (at < 0) { at = known.Count; known.Add(made.OuterXml); into.Append(made); }
            return (uint)at + first;
        }

        public uint Look(StyledTextSpan? text, string? ink, string? fill, CellRules rules, string? code, S.HorizontalAlignmentValues? across, S.VerticalAlignmentValues down, int indent, bool wrap)
        {
            uint font = 0;
            if (text is not null)
            {
                var f = new S.Font();
                if (text.IsBold) f.Append(new S.Bold());
                if (text.IsItalic) f.Append(new S.Italic());
                if (text.IsStruck) f.Append(new S.Strike());
                if (text.IsUnderline) f.Append(new S.Underline());
                f.Append(new S.FontSize { Val = SheetSize(text.FontSizePt) }, new S.Color { Rgb = "FF" + ink }, new S.FontName { Val = WebFont(text, text.Text) });
                font = Once(_fonts, f, _sheet.Fonts!, 1);
            }
            uint ground = fill is null ? 0 : Once(_fills, new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FF" + fill.TrimStart('#').ToUpperInvariant() }) { PatternType = S.PatternValues.Solid }), _sheet.Fills!, 2);
            static T Side<T>(CellRule? rule) where T : S.BorderPropertiesType, new() => rule is not { } r ? new T()
                : new T { Style = r.Double ? S.BorderStyleValues.Double : r.Thickness <= 1.15 ? S.BorderStyleValues.Thin : r.Thickness <= 2.2 ? S.BorderStyleValues.Medium : S.BorderStyleValues.Thick, Color = new S.Color { Rgb = "FF" + r.Hex.TrimStart('#').ToUpperInvariant() } };
            uint border = rules is { Top: null, Bottom: null, Left: null, Right: null } ? 0
                : Once(_borders, new S.Border(Side<S.LeftBorder>(rules.Left), Side<S.RightBorder>(rules.Right), Side<S.TopBorder>(rules.Top), Side<S.BottomBorder>(rules.Bottom), new S.DiagonalBorder()), _sheet.Borders!, 1);
            uint number = 0;
            if (code is not null)
            {
                int at = _codes.IndexOf(code);
                if (at < 0) { at = _codes.Count; _codes.Add(code); _sheet.NumberingFormats!.Append(new S.NumberingFormat { NumberFormatId = 164U + (uint)at, FormatCode = code }); }
                number = 164U + (uint)at;
            }
            var how = new S.Alignment { Vertical = down };
            if (across is { } a) how.Horizontal = a;
            if (indent > 0) how.Indent = (uint)Math.Min(indent, 200);
            if (wrap) how.WrapText = true;
            return Once(_looks, new S.CellFormat(how)
            {
                NumberFormatId = number, FontId = font, FillId = ground, BorderId = border, FormatId = 0U,
                ApplyNumberFormat = number > 0, ApplyFont = font > 0, ApplyFill = ground > 0, ApplyBorder = border > 0, ApplyAlignment = true
            }, _sheet.CellFormats!, 1);
        }

        public S.Stylesheet Finish()
        {
            if (_codes.Count == 0) _sheet.NumberingFormats!.Remove(); else _sheet.NumberingFormats!.Count = (uint)_codes.Count;
            _sheet.Fonts!.Count = (uint)_sheet.Fonts.ChildElements.Count;
            _sheet.Fills!.Count = (uint)_sheet.Fills.ChildElements.Count;
            _sheet.Borders!.Count = (uint)_sheet.Borders.ChildElements.Count;
            _sheet.CellFormats!.Count = (uint)_sheet.CellFormats.ChildElements.Count;
            return _sheet;
        }
    }

    private static double SheetSize(double pt) => Math.Clamp(Math.Round(pt * 2) / 2, 1, 400);

    /// <summary>One page as it goes on a sheet.</summary>
    private sealed record SheetPage(int Index, PdfPageSize Size, List<PageBlock> Blocks, List<PageEmbeddedImage> Pictures, Func<PageEmbeddedImage, string> Says, Func<Rect, byte[]> Cut)
    {
        /// <summary>Drawn things that became borders of cells.</summary>
        public HashSet<PageEmbeddedImage> AsRules { get; } = new(ReferenceEqualityComparer.Instance);
    }

    /// <summary>A piece of a line that stands for itself, with its place.</summary>
    private sealed record SheetPart(List<StyledTextSpan> Runs, double Left, double Right, double Base, string? Ground)
    {
        public string Text { get; } = string.Concat(RunsOf(Runs, spread: false).Select(r => r.Text)).Trim();
        public double Size { get; } = Runs.Max(r => r.FontSizePt);
    }

    /// <summary>A row of the sheet: where it starts on the page (from the top), how high it is, and what stands in it.</summary>
    private sealed class SheetRow(double top, double height)
    {
        public double Top = top, Height = height;
        public DetectedTable? Table;
        public int TableRow;
        public readonly List<SheetPart> Parts = [];
        public uint Number;
    }

    private static List<SheetPart> PartsOf(LinePageBlock line, double pageHeight)
    {
        var parts = new List<SheetPart>();
        double at = BaselineFromTop(line.Line, pageHeight);
        string? ground = IsBanner(line, out string? fill) ? fill : line.BannerFillHex;
        List<StyledTextSpan> runs = line.Line.Runs;
        for (int from = 0, i = 1; i <= runs.Count; i++)
            if (i == runs.Count || IsWideGap(runs[i - 1], runs[i]))
            {
                List<StyledTextSpan> some = runs.GetRange(from, i - from);
                parts.Add(new SheetPart(some, some.Min(r => r.Left), some.Max(r => r.Right), at, ground));
                from = i;
            }
        return [.. parts.Where(p => p.Text.Length > 0)];
    }

    private static readonly Regex s_number = NumberParts();
    [GeneratedRegex(@"^(?<open>\()?\s*(?<sign>-)?(?<before>(?:₹|Rs\.?|INR|USD|\$|€|£)?\s*)(?<sign2>-)?(?<whole>[\d,]*)(?:\.(?<parts>\d*))?\s*(?<close>\))?$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberParts();

    /// <summary>The way a number, percentage or date is written on the page, as Excel says it. Null when Excel cannot write it like that.</summary>
    internal static string? WrittenAs(string raw, ExcelCellKind kind, bool indianSheet)
    {
        raw = raw.Trim();
        if (kind == ExcelCellKind.Date)
        {
            foreach (string f in DateFormats)
                if (DateTime.TryParseExact(raw, f, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day) && day.ToString(f, CultureInfo.InvariantCulture).Equals(raw, StringComparison.OrdinalIgnoreCase))
                    return Regex.Replace(f, "[^A-Za-z]", @"\$0").Replace('M', 'm');
            return null;
        }
        if (kind == ExcelCellKind.Percentage)
        {
            string core = raw.TrimEnd('%').TrimEnd();
            int dot = core.IndexOf('.');
            return (dot < 0 ? "0" : "0." + new string('0', core.Length - dot - 1)) + (raw[^2] == ' ' ? @"\ %" : "%");
        }
        Match m = s_number.Match(raw);
        if (!m.Success || m.Groups["open"].Success != m.Groups["close"].Success) return null;
        string whole = m.Groups["whole"].Value, plain = whole.Replace(",", ""), decimals = m.Groups["parts"].Success ? "." + new string('0', m.Groups["parts"].Length) : "";
        if (plain.Length > 1 && plain[0] == '0') return null;
        bool western = Regex.IsMatch(whole, @"^\d{1,3}(,\d{3})+$"), indian = Regex.IsMatch(whole, @"^\d{1,2}(,\d{2})*,\d{3}$");
        if (whole.Contains(',') && !western && !indian) return null;
        string sign = m.Groups["before"].Value is { Length: > 0 } b ? $"\"{b}\"" : "";
        bool paren = m.Groups["open"].Success, minus = m.Groups["sign"].Success || m.Groups["sign2"].Success, minusLast = m.Groups["sign2"].Success && sign.Length > 0;
        string zero = plain.Length == 0 ? "#" : "0";
        string Negative(string digits) => paren ? $"({sign}{digits})" : minusLast ? $"{sign}-{digits}" : $"-{sign}{digits}";
        if (!whole.Contains(',')) return $"{sign}{zero}{decimals};{Negative(zero + decimals)}";
        if (!indian || western && !indianSheet)
        {
            // Excel puts the commas where Windows says, which in India is 1,23,456; signs of its own keep 123,456 as it is written
            if (plain.Length < 6) return $"{sign}#,##0{decimals};{Negative("#,##0" + decimals)}";
            (string most, string many, string from, string next) = plain.Length > 9 ? (@"##0\,000\,000\,000", @"##0\,000\,000", "1000000000", "1000000") : (@"##0\,000\,000", @"##0\,000", "1000000", "1000");
            return paren || minus ? $"[<=-{from}]{Negative(most + decimals)};[<=-{next}]{Negative(many + decimals)};#,##0{decimals}" : $"[>={from}]{sign}{most}{decimals};[>={next}]{sign}{many}{decimals};{sign}#,##0{decimals}";
        }
        string crores = @"##\,##\,##\,##0" + decimals, lakhs = @"##\,##\,##0" + decimals, less = "##,##0" + decimals;
        return paren || minus ? $"[<=-10000000]{Negative(crores)};[<=-100000]{Negative(lakhs)};{less}" : $"[>=10000000]{sign}{crores};[>=100000]{sign}{lakhs};{sign}{less}";
    }

    /// <summary>
    /// The columns of a sheet. Tables that stand on the same sheet share them: an edge that no text needs exactly where it is moves to one that is there already,
    /// so the largest table keeps its columns whole.
    /// </summary>
    private sealed class SheetGrid
    {
        public List<double> Edges = [];
        private readonly Dictionary<DetectedTable, double[]> _placed = new(ReferenceEqualityComparer.Instance);
        public int Columns => Edges.Count - 1;

        public SheetGrid(List<SheetPage> pages, List<List<SheetPart>> loose)
        {
            List<DetectedTable> tables = [.. pages.SelectMany(p => p.Blocks).OfType<TablePageBlock>().Select(b => b.Table).OrderByDescending(t => t.RowCount * t.ColCount)];
            List<SheetPart> all = [.. loose.SelectMany(p => p)];
            if (tables.Count == 0)
            {
                // A column starts where text stands beside other text
                List<double> starts = [.. loose.SelectMany(p => p.Where(part => p.Exists(o => o.Right < part.Left - 4 && Math.Abs(o.Base - part.Base) < Math.Max(o.Size, part.Size) * 0.8))).Select(p => p.Left).Order()];
                Edges = [all.Count == 0 ? 0 : all.Min(p => p.Left) - 1];
                foreach (double x in starts) if (x - Edges[^1] > 14) Edges.Add(x - 1);
                Edges.Add(Math.Max(Edges[^1] + 30, all.Count == 0 ? 0 : all.Max(p => p.Right) + 3));
                Reach(pages, all);
                return;
            }
            Edges = [.. tables[0].ColXs];
            double wholeFrom = Edges[0], wholeTo = Edges[^1];
            bool keepWhole = tables[0].RowCount >= 12;
            _placed[tables[0]] = tables[0].ColXs;
            foreach (DetectedTable t in tables.Skip(1))
            {
                var xs = new double[t.ColCount + 1];
                for (int c = 0; c <= t.ColCount; c++)
                {
                    double x = t.ColXs[c], from = double.MinValue, to = double.MaxValue;
                    bool ruled = false;
                    for (int r = 0; r < t.RowCount; r++)
                        for (int k = 0; k < t.ColCount; k++)
                        {
                            TableCellData cell = t.Cells[r, k];
                            if (cell.IsMergedContinuation) continue;
                            if (k + cell.ColSpan == c) { ruled |= cell.Rules?.Right is not null; if (cell.Lines.Count > 0) from = Math.Max(from, cell.Lines.Max(l => l.Right) - 0.5); }
                            if (k == c) { ruled |= cell.Rules?.Left is not null; if (cell.Lines.Count > 0) to = Math.Min(to, cell.Lines.Min(l => l.Left) + 1.5); }
                        }
                    if (ruled || c == 0 || c == t.ColCount) { from = Math.Max(from, x - 14); to = Math.Min(to, x + 14); }
                    double least = c == 0 ? double.MinValue : xs[c - 1] + 0.5;
                    double[] free = [.. Edges.Where(e => e >= from && e <= to && e > least).OrderBy(e => Math.Abs(e - x))];
                    if (free.Length > 0) { xs[c] = free[0]; continue; }
                    double[] later = [.. Edges.Where(e => e > least)];
                    if (keepWhole && x > wholeFrom && x < wholeTo && later.Length > t.ColCount - c) { xs[c] = later.MinBy(e => Math.Abs(e - x)); continue; }
                    xs[c] = Math.Max(x, least + 4);
                    Edges.Add(xs[c]);
                    Edges.Sort();
                }
                _placed[t] = xs;
            }
            double first = all.Count == 0 ? Edges[0] : all.Min(p => p.Left) - 1;
            if (first < Edges[0] - 20) Edges.Insert(0, first);
            Reach(pages, all);
        }

        /// <summary>What reaches beyond the last column would be cut off in print.</summary>
        private void Reach(List<SheetPage> pages, List<SheetPart> all)
        {
            double last = Math.Max(all.Count == 0 ? 0 : all.Max(p => p.Right) + 3, pages.SelectMany(p => p.Pictures).Select(i => i.Right).DefaultIfEmpty(0).Max());
            if (last > Edges[^1] + 1) Edges.Add(Math.Max(last, Edges[^1] + 4));
            double first = pages.SelectMany(p => p.Pictures).Select(i => i.Left).DefaultIfEmpty(Edges[0]).Min();
            if (first < Edges[0] - 6) Edges.Insert(0, Math.Max(0, first));
        }

        /// <summary>The columns of the sheet that a cell takes up: the first, and the one after the last.</summary>
        public (int From, int To) Of(DetectedTable t, int col, int span)
        {
            double[] xs = _placed[t];
            return (Edges.IndexOf(xs[col]), Edges.IndexOf(xs[Math.Min(t.ColCount, col + Math.Max(1, span))]));
        }

        public int At(double x) => Math.Clamp(Edges.FindLastIndex(e => e <= x + 2), 0, Columns - 1);
    }

    /// <summary>The rows of a page from top to bottom. What stands beside each other shares a row; the space between two rows becomes part of the upper one or an empty row.</summary>
    private static List<SheetRow> RowsOf(SheetPage page, List<SheetPart> loose, bool skipHead, Func<DetectedTable, int, bool> isRepeated)
    {
        var rows = new List<SheetRow>();
        double lowest = double.MinValue;
        var below = new List<SheetRow>();
        foreach (DetectedTable t in page.Blocks.OfType<TablePageBlock>().Select(b => b.Table).OrderByDescending(t => t.TopY))
        {
            double[] ys = RowTops(t);
            // Two tables beside each other cannot share rows; the second one goes below
            List<SheetRow> into = page.Size.HeightPt - ys[0] < lowest - 3 ? below : rows;
            for (int r = 0; r < t.RowCount; r++)
                if (!(skipHead && isRepeated(t, r)))
                    into.Add(new SheetRow(page.Size.HeightPt - ys[r], ys[r] - ys[r + 1]) { Table = t, TableRow = r });
            if (into == rows) lowest = page.Size.HeightPt - ys[^1];
        }
        List<SheetRow> tableRows = [.. rows];
        foreach (SheetPart part in loose.OrderBy(p => p.Base).ThenBy(p => p.Left))
        {
            double middle = part.Base - part.Size * 0.3;
            SheetRow? row = tableRows.Find(r => middle >= r.Top && middle < r.Top + r.Height && (part.Right < r.Table!.LeftX + 3 || part.Left > r.Table.RightX - 3))
                ?? rows.Where(r => r.Table is null && r.Parts.TrueForAll(p => p.Right < part.Left - 1 || p.Left > part.Right + 1) && r.Parts.TrueForAll(p => Math.Abs(p.Base - part.Base) < Math.Max(2, Math.Min(p.Size, part.Size) * 0.68)))
                    .MinBy(r => Math.Abs(r.Parts[0].Base - part.Base));
            if (row is null) rows.Add(row = new SheetRow(part.Base - part.Size * 0.95, part.Size * 1.2));
            row.Parts.Add(part);
            if (row.Table is not null) continue;
            // The first column sets the pace, so its lines stay evenly apart; only larger letters beside it need more room
            SheetPart lead = row.Parts.MinBy(p => p.Left)!;
            SheetPart[] count = [.. row.Parts.Where(p => p == lead || p.Size > lead.Size * 1.25)];
            row.Top = count.Min(p => p.Base - p.Size * 0.95);
            row.Height = count.Max(p => p.Base + p.Size * 0.25) - row.Top;
        }
        rows = [.. rows.OrderBy(r => r.Top), .. below];
        if (rows.Count == 0 && page.Pictures.Count == 0) return rows;

        // Pictures need rows under them too, or the rest of the page would slide up over them
        double from = Math.Min(rows.Count > 0 ? rows[0].Top : double.MaxValue, page.Pictures.Select(p => page.Size.HeightPt - p.Top).DefaultIfEmpty(double.MaxValue).Min());
        double until = page.Pictures.Select(p => page.Size.HeightPt - p.Bottom).DefaultIfEmpty(0).Max();
        var spaced = new List<SheetRow>();
        void Empty(double top, double height) { for (; height > 400; top += 400, height -= 400) spaced.Add(new SheetRow(top, 400)); if (height > 0.7) spaced.Add(new SheetRow(top, height)); }
        if (rows.Count > 0) Empty(Math.Max(0, from), rows[0].Top - Math.Max(0, from));
        for (int i = 0; i < rows.Count; i++)
        {
            SheetRow row = rows[i];
            double next = i + 1 < rows.Count ? rows[i + 1].Top : row.Top + row.Height, room = next - row.Top;
            if (row.Table is null && room > 0 && room < row.Height * 1.75) row.Height = Math.Max(room, row.Height * 0.86);
            spaced.Add(row);
            Empty(row.Top + row.Height, next - row.Top - row.Height);
        }
        if (spaced.Count > 0) Empty(spaced[^1].Top + spaced[^1].Height, until - spaced[^1].Top - spaced[^1].Height);
        else Empty(Math.Max(0, from), until - Math.Max(0, from));
        return spaced;
    }

    private static void AppendSmartWorksheet(WorkbookPart book, S.Sheets sheets, uint sheetId, string sheetName, List<SheetPage> pages, SheetStyles styles, bool isFirstSheet)
    {
        WorksheetPart part = book.AddNewPart<WorksheetPart>();
        List<List<SheetPart>> loose = [.. pages.Select(p => p.Blocks.OfType<LinePageBlock>().Where(l => l.Turned.Count == 0 && !l.IsSeal && l.Line.Runs.Count > 0 && !l.Line.Runs.All(r => PdfEngine.BarCodeFont().IsMatch(r.FontName))).SelectMany(l => PartsOf(l, p.Size.HeightPt)).ToList())];
        var grid = new SheetGrid(pages, loose);
        double[] wide = [.. Enumerable.Range(0, grid.Columns).Select(c => Math.Max(4, grid.Edges[c + 1] - grid.Edges[c]))];
        bool indian = pages.SelectMany(p => p.Blocks).SelectMany(b => b is TablePageBlock t ? t.Table.Cells.Cast<TableCellData>().Select(c => c.PlainText) : b is LinePageBlock l ? PartsOf(l, 0).Select(p => p.Text) : [])
            .Any(s => Regex.IsMatch(s, @"(?<![\d,])\d{1,2},\d{2},\d{3}(?![\d,])"));

        // Lines that start or end at almost the same place do so at the same place on the sheet
        List<VisualLine> every = [.. pages.SelectMany(p => p.Blocks).SelectMany(b => b is TablePageBlock t ? t.Table.Cells.Cast<TableCellData>().SelectMany(c => c.Lines) : [])];
        static Func<double, double> Even(IEnumerable<double> all)
        {
            var groups = new List<(double From, double To)>();
            foreach (double x in all.Order()) if (groups.Count > 0 && x - groups[^1].To < 1.8 && x - groups[^1].From < 4) groups[^1] = (groups[^1].From, x); else groups.Add((x, x));
            return x => groups.Find(g => x >= g.From - 0.01 && x <= g.To + 0.01) is var g && g != default ? (g.From + g.To) / 2 : x;
        }
        Func<double, double> evenLeft = Even([.. every.Select(l => l.Left), .. loose.SelectMany(p => p).Select(p => p.Left)]), evenRight = Even([.. every.Select(l => l.Right), .. loose.SelectMany(p => p).Select(p => p.Right)]);

        ILookup<double, SheetPart> byLeft = loose.SelectMany(p => p).ToLookup(p => evenLeft(p.Left)), byRight = loose.SelectMany(p => p).ToLookup(p => evenRight(p.Right));
        int sameLeft(SheetPart p) => byLeft[evenLeft(p.Left)].Count();
        int sameRight(SheetPart p) => byRight[evenRight(p.Right)].Count();

        var data = new S.SheetData();
        var merges = new S.MergeCells();
        var links = new S.Hyperlinks();
        var breaks = new List<uint>();
        var places = new List<(SheetPage Page, List<SheetRow> Rows)>();
        uint number = 1, headRow = 0;
        double headAt = 0, high = 0, highest = 0;
        string? headSaid = null;
        var sums = new SheetSums();
        var waiting = new List<(uint Row, int Col, S.Cell Cell)>();
        var looksOf = new Dictionary<S.Cell, Func<CellRules, uint>>(ReferenceEqualityComparer.Instance);

        string SaysRow(DetectedTable t, int r) => string.Join("|", Enumerable.Range(0, t.ColCount).Select(c => t.Cells[r, c].PlainText.Trim().ToUpperInvariant()));
        bool IsHead(DetectedTable t, int r) => IsHeadRow(t, r, headRow == 0);

        for (int p = 0; p < pages.Count; p++)
        {
            SheetPage page = pages[p];
            // The same column titles again on the next page would stand in the middle of the list
            List<SheetRow> rows = RowsOf(page, loose[p], headSaid is not null, (t, r) => r < 6 && SaysRow(t, r) == headSaid && Enumerable.Range(0, t.ColCount).All(c => t.Cells[r, c] is { IsMergedContinuation: false, RowSpan: 1 }));
            if (p > 0 && rows.Count > 0 && number > 1) breaks.Add(number - 1);
            foreach (SheetRow row in rows) row.Number = number++;
            Dictionary<SheetRow, List<(double Left, double Right, CellRule Rule)>> ruled = RulesOf(page, rows, grid);
            Dictionary<(DetectedTable, int), SheetRow> byTable = rows.Where(r => r.Table is not null).ToDictionary(r => (r.Table!, r.TableRow));
            var taken = new HashSet<(uint, int)>();
            double pageHigh = 0;
            DetectedTable? last = null;
            HorizontalFormulaSpec? across = null;
            Func<TableCellData, W.JustificationValues> aligned = _ => W.JustificationValues.Left;
            foreach (SheetRow row in rows)
            {
                var cells = new SortedDictionary<int, S.Cell>();
                if (row.Table is { } t)
                {
                    int r = row.TableRow;
                    if (!ReferenceEquals(t, last))
                    {
                        var says = new string[t.RowCount, t.ColCount];
                        foreach (TableCellData c in t.Cells) says[c.Row, c.Col] = c.IsMergedContinuation ? "" : c.PlainText;
                        (last, across) = (t, DetectHorizontalFormulaColumn(says, t.RowCount, t.ColCount));
                        sums.StartTable();
                        aligned = AlignsOf(t);
                    }
                    bool head = IsHead(t, r);
                    if (head && headRow == 0) { headRow = row.Number; headAt = high; if (Enumerable.Range(0, t.ColCount).Count(c => t.Cells[r, c].PlainText.Trim().Length > 0) >= 2) headSaid = SaysRow(t, r); }
                    string label = Enumerable.Range(0, t.ColCount).Select(c => t.Cells[r, c].IsMergedContinuation ? "" : t.Cells[r, c].PlainText.Trim()).FirstOrDefault(s => s.Length > 0) ?? "";
                    sums.StartRow(row.Number, head, label);
                    for (int c = 0; c < t.ColCount; c++)
                    {
                        TableCellData cell = t.Cells[r, c];
                        if (cell.IsMergedContinuation) continue;
                        (int from, int to) = grid.Of(t, c, cell.ColSpan);
                        uint end = byTable.TryGetValue((t, Math.Min(t.RowCount, r + Math.Max(1, cell.RowSpan)) - 1), out SheetRow? lastRow) ? Math.Max(row.Number, lastRow.Number) : row.Number;
                        bool one = to <= from + 1 && end == row.Number, blocked = false;
                        for (uint y = row.Number; y <= end; y++) for (int x = from; x < to; x++) blocked |= !taken.Add((y, x));
                        if (blocked) continue;
                        if (!one) merges.Append(new S.MergeCell { Reference = $"{ColumnLetter(from)}{row.Number}:{ColumnLetter(to - 1)}{end}" });
                        double[] ys = RowTops(t);
                        double top = page.Size.HeightPt - ys[r], bottom = page.Size.HeightPt - ys[Math.Min(t.RowCount, r + Math.Max(1, cell.RowSpan))];
                        CellRules rules = cell.Rules ?? new CellRules(cell.HasTopBorder ? Plain() : null, cell.HasBottomBorder ? Plain() : null, cell.HasLeftBorder ? Plain() : null, cell.HasRightBorder ? Plain() : null);
                        CellRule Plain() => new(t.BorderColorHex, t.BorderThicknessPt, false);
                        List<VisualLine> lines = [.. cell.Lines.Where(l => l.Runs.Count > 0)];
                        S.Cell made = Cell(from, row.Number, lines, aligned(cell), grid.Edges[from], grid.Edges[to], top, bottom, cell.FillHex, rules, head, one, page.Size.HeightPt, across is not null && c == across.TargetCol && !head ? across : null, col => grid.Of(t, col, 1).From);
                        cells[from] = made;
                        if (lines.Count > 1) row.Height = Math.Max(row.Height, cell.RowSpan > 1 ? 0 : lines.Sum(l => LineOfSheet(l)) + 1);
                        // The other cells under a merged one carry its edges
                        for (uint y = row.Number; y <= end; y++)
                            for (int x = from; x < to; x++)
                            {
                                if (y == row.Number && x == from) continue;
                                var edge = new CellRules(y == row.Number ? rules.Top : null, y == end ? rules.Bottom : null, x == from ? rules.Left : null, x == to - 1 ? rules.Right : null);
                                S.Cell under = new() { CellReference = ColumnLetter(x) + y, StyleIndex = styles.Look(null, null, cell.FillHex, edge, null, null, S.VerticalAlignmentValues.Bottom, 0, false) };
                                if (y == row.Number) cells[x] = under; else waiting.Add((y, x, under));
                            }
                        if (!one) made.StyleIndex = Restyle(made, new CellRules(rules.Top, end == row.Number ? rules.Bottom : null, rules.Left, to - 1 == from ? rules.Right : null));
                    }
                }
                else if (row.Parts.Count > 0) sums.StartRow(row.Number, false, row.Parts[0].Text);

                foreach ((uint y, int x, S.Cell under) in waiting.Where(w => w.Row == row.Number)) cells.TryAdd(x, under);
                Loose(row, cells, page, row == rows[^1] ? null : rows[(int)(row.Number - rows[0].Number) + 1], taken);
                if (ruled.TryGetValue(row, out var lined))
                    foreach ((double x0, double x1, CellRule rule) in lined)
                        for (int c = 0; c < grid.Columns; c++)
                        {
                            if (Math.Min(x1, grid.Edges[c + 1]) - Math.Max(x0, grid.Edges[c]) < 0.5 * (grid.Edges[c + 1] - grid.Edges[c])) continue;
                            var edge = new CellRules(null, rule, null, null);
                            if (!cells.TryGetValue(c, out S.Cell? cell)) cells[c] = new S.Cell { CellReference = ColumnLetter(c) + row.Number, StyleIndex = styles.Look(null, null, null, edge, null, null, S.VerticalAlignmentValues.Bottom, 0, false) };
                            else if (looksOf.TryGetValue(cell, out var look)) cell.StyleIndex = look(edge);
                        }

                var written = new S.Row { RowIndex = row.Number, Height = Math.Round(Math.Clamp(row.Height, 1, 409), 2), CustomHeight = true };
                written.Append(cells.Values);
                data.Append(written);
                high += row.Height;
                pageHigh += row.Height;
            }
            highest = Math.Max(highest, pageHigh);
            places.Add((page, rows));
        }

        // CT_Worksheet wants its parts in this order
        var sheet = new S.Worksheet();
        var view = new S.SheetView { WorkbookViewId = 0U };
        if (isFirstSheet) view.TabSelected = true;
        if (headRow is > 0 and <= 40 && headAt < 200)
            view.Append(new S.Pane { VerticalSplit = headRow, TopLeftCell = $"A{headRow + 1}", ActivePane = S.PaneValues.BottomLeft, State = S.PaneStateValues.Frozen });
        sheet.Append(new S.SheetViews(view), new S.SheetFormatProperties { DefaultRowHeight = 15 });
        var columns = new S.Columns();
        // A column is written in digits of the usual font, which are 7 dots wide, plus 5 dots of space
        for (int c = 0; c < wide.Length; c++) columns.Append(new S.Column { Min = (uint)c + 1, Max = (uint)c + 1, Width = Math.Clamp(Math.Truncate(Math.Round(wide[c] * 96 / 72) / 7 * 256) / 256, 0.3, 255), CustomWidth = true });
        sheet.Append(columns, data);
        if (merges.HasChildren) { merges.Count = (uint)merges.ChildElements.Count; sheet.Append(merges); }
        if (links.HasChildren) sheet.Append(links);

        PdfPageSize paper = pages[0].Size;
        double left = Math.Max(0, grid.Edges[0]), topSpace = places.Select(p => p.Rows.Count > 0 ? p.Rows[0].Top : 0).FirstOrDefault();
        // On paper Excel's columns come out 3 % wider than on the screen. What still does not fit is made smaller by Excel itself, one page of the PDF to a sheet of paper.
        double beside = Math.Clamp(paper.WidthPt - left - wide.Sum() * 1.035, 0, 60), beneath = Math.Clamp(paper.HeightPt - Math.Max(0, topSpace) - highest * 1.015, 0, 36);
        sheet.PrependChild(new S.SheetProperties(new S.PageSetupProperties { FitToPage = true }));
        sheet.Append(new S.PageMargins { Left = left / 72, Right = beside / 72, Top = Math.Max(0, topSpace) / 72, Bottom = beneath / 72, Header = 0, Footer = 0 });
        double shorter = Math.Min(paper.WidthPt, paper.HeightPt), longer = Math.Max(paper.WidthPt, paper.HeightPt);
        uint? size = (shorter, longer) switch { ( > 590 and < 600, > 836 and < 848) => 9U, ( > 607 and < 617, > 787 and < 797) => 1U, ( > 607 and < 617, > 1003 and < 1013) => 5U, ( > 836 and < 848, > 1184 and < 1197) => 8U, ( > 414 and < 425, > 590 and < 600) => 11U, _ => null };
        var setup = new S.PageSetup { Orientation = paper.WidthPt > paper.HeightPt ? S.OrientationValues.Landscape : S.OrientationValues.Portrait };
        (setup.FitToWidth, setup.FitToHeight) = (1U, pages.Count == 1 ? 1U : 0U);
        if (size is { } id) setup.PaperSize = id;
        sheet.Append(setup);
        if (breaks.Count > 0) sheet.Append(new S.RowBreaks(breaks.Select(b => new S.Break { Id = b, Max = 16383, ManualPageBreak = true })) { Count = (uint)breaks.Count, ManualBreakCount = (uint)breaks.Count });
        if (number > 1) sheet.Append(new S.IgnoredErrors(new S.IgnoredError { SequenceOfReferences = new ListValue<StringValue> { InnerText = $"A1:{ColumnLetter(grid.Columns - 1)}{number - 1}" }, NumberStoredAsText = true }));

        AppendSheetPictures(part, sheet, places, grid, wide);
        part.Worksheet = sheet;
        part.Worksheet.Save();
        sheets.Append(new S.Sheet { Id = book.GetIdOfPart(part), SheetId = sheetId, Name = sheetName.Length > 31 ? sheetName[..31] : sheetName });

        uint Restyle(S.Cell cell, CellRules rules) => looksOf[cell](rules);

        S.Cell Cell(int col, uint row, List<VisualLine> lines, W.JustificationValues align, double left, double right, double top, double bottom, string? fill, CellRules rules, bool head, bool one, double pageHeight, HorizontalFormulaSpec? spec, Func<int, int> columnOf)
        {
            string reference = ColumnLetter(col) + row;
            var cell = new S.Cell { CellReference = reference };
            if (lines.Count == 0)
            {
                looksOf[cell] = r => styles.Look(null, null, fill, r, null, null, S.VerticalAlignmentValues.Bottom, 0, false);
                cell.StyleIndex = looksOf[cell](rules);
                return cell;
            }
            bool dark = fill is not null && IsDarkHex(fill);
            StyledTextSpan main = MainOf(lines.SelectMany(l => l.Runs));
            double l0 = lines.Min(l => l.Left), r0 = lines.Max(l => l.Right);
            // Text that is marked all through colours its cell; Excel cannot mark a part
            string? ground = fill ?? (lines.All(l => l.Runs.TrueForAll(r => r.Behind is not null)) ? lines[0].Runs[0].Behind!.Value.Hex : null);

            S.HorizontalAlignmentValues to = align == W.JustificationValues.Center ? S.HorizontalAlignmentValues.Center : align == W.JustificationValues.Right ? S.HorizontalAlignmentValues.Right : S.HorizontalAlignmentValues.Left;
            double aside = to == S.HorizontalAlignmentValues.Left ? evenLeft(l0) - left : to == S.HorizontalAlignmentValues.Right ? right - evenRight(r0) : 0;
            int indent = (int)Math.Round(Math.Max(0, aside - 2.2) / IndentWide);
            if (one) wide[col] = Math.Max(wide[col], Math.Min(300, r0 - l0 + CellPad + indent * IndentWide));
            double above = pageHeight - LineTop(lines[0]) - top, under = bottom - (pageHeight - LineBottom(lines[^1]));
            S.VerticalAlignmentValues down = Math.Abs(above - under) <= Math.Max(3, (bottom - top) * 0.25) ? S.VerticalAlignmentValues.Center : above < under ? S.VerticalAlignmentValues.Top : S.VerticalAlignmentValues.Bottom;

            string raw = string.Join("\n", lines.Select(l => l.PlainText)).Trim();
            string? code = null;
            if (!head && lines.Count == 1 && lines[0].Runs.TrueForAll(r => SameInk(r, main)) && ClassifyCellValue(raw, out double value, out double day) is var kind && kind != ExcelCellKind.Text && (code = WrittenAs(raw, kind, indian)) is not null)
            {
                if (one) wide[col] = Math.Max(wide[col], (NaturalWidth(raw, main, SheetSize(main.FontSizePt)) ?? 0) + CellPad + 1 + indent * IndentWide);
                double shown = kind == ExcelCellKind.Date ? day : value;
                cell.CellValue = new S.CellValue(shown.ToString("R", CultureInfo.InvariantCulture));
                if (kind is ExcelCellKind.DecimalNumber or ExcelCellKind.IntegerNumber)
                {
                    int decimals = raw.IndexOf('.') is var dot && dot < 0 ? 0 : raw.Skip(dot + 1).TakeWhile(char.IsDigit).Count();
                    string? formula = spec is null ? null : sums.Across(spec, columnOf, value, decimals);
                    formula ??= sums.Down(col, value, decimals);
                    if (formula is not null) cell.CellFormula = new S.CellFormula(formula);
                    sums.Add(col, value);
                }
            }
            else
            {
                cell.DataType = S.CellValues.InlineString;
                cell.InlineString = Written(lines, main, dark);
            }
            StyledTextSpan? link = lines.SelectMany(l => l.Runs).FirstOrDefault(r => r.Url is not null);
            if (link?.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out Uri? target))
                links.Append(new S.Hyperlink { Reference = reference, Id = part.AddHyperlinkRelationship(target, true).Id });
            looksOf[cell] = r => styles.Look(main, InkOf(main, dark), ground, r, code, to, down, indent, lines.Count > 1);
            cell.StyleIndex = looksOf[cell](rules);
            return cell;
        }

        // The cells of a column stand below each other along one side, which says more than a single cell does
        Func<TableCellData, W.JustificationValues> AlignsOf(DetectedTable t)
        {
            var sides = new Dictionary<(int, int), (W.JustificationValues To, double At)>();
            foreach (var column in t.Cells.Cast<TableCellData>().Where(c => !c.IsMergedContinuation && c.Lines.Count > 0 && c.Row > 0).GroupBy(c => (c.Col, c.ColSpan)).Where(g => g.Count() >= 2))
            {
                double[] ls = [.. column.SelectMany(c => c.Lines).Select(l => l.Left)], rs = [.. column.SelectMany(c => c.Lines).Select(l => l.Right)];
                double l = ls.Max() - ls.Min(), r = rs.Max() - rs.Min();
                if (l < 2.5 && (l <= r || r > 1.5 || ls.Average() - t.ColXs[column.Key.Col] < t.ColXs[Math.Min(t.ColCount, column.Key.Col + column.Key.ColSpan)] - rs.Average())) sides[column.Key] = (W.JustificationValues.Left, ls.Average());
                else if (r < 2.5) sides[column.Key] = (W.JustificationValues.Right, rs.Average());
            }
            return cell => cell.Lines.Count > 0 && sides.TryGetValue((cell.Col, cell.ColSpan), out var side)
                && Math.Abs((side.To == W.JustificationValues.Left ? cell.Lines.Min(l => l.Left) : cell.Lines.Max(l => l.Right)) - side.At) < 2.5 ? side.To : AlignOf(t, cell);
        }

        void Loose(SheetRow row, SortedDictionary<int, S.Cell> cells, SheetPage page, SheetRow? next, HashSet<(uint, int)> taken)
        {
            if (row.Parts.Count == 0) return;
            double top = row.Top, bottom = row.Top + row.Height;
            string? ground = row.Parts.Find(p => p.Ground is not null)?.Ground;
            var none = new CellRules(null, null, null, null);
            double middle = (grid.Edges[0] + grid.Edges[^1]) / 2;
            var at = new SortedDictionary<int, (List<SheetPart> Parts, S.HorizontalAlignmentValues To)>();
            foreach (SheetPart p in row.Parts.OrderBy(p => p.Left))
            {
                int col = grid.At(p.Left);
                var to = S.HorizontalAlignmentValues.Left;
                int end = Math.Clamp(grid.Edges.FindIndex(e => e >= p.Right - 2) - 1, 0, grid.Columns - 1);
                double before = p.Left - grid.Edges[col], after = grid.Edges[end + 1] - p.Right;
                if (row.Parts.Count == 1 && row.Table is null && before > 12 && Math.Abs((p.Left + p.Right) / 2 - middle) < 5 && sameLeft(p) < 3) (col, to) = (0, S.HorizontalAlignmentValues.CenterContinuous);
                else if (after >= -2 && after < before && after < 14 && end >= col && (sameRight(p) > sameLeft(p) || sameLeft(p) == 1 && after < 8)) (col, to) = (end, S.HorizontalAlignmentValues.Right);
                if (cells.ContainsKey(col) && !at.ContainsKey(col)) { int free = Enumerable.Range(0, grid.Columns).Where(c => !cells.ContainsKey(c)).OrderBy(c => Math.Abs(c - col)).DefaultIfEmpty(-1).First(); if (free < 0) free = col; col = free; }
                if (at.TryGetValue(col, out var there)) there.Parts.Add(p); else at[col] = ([p], to);
            }
            foreach ((int col, (List<SheetPart> parts, S.HorizontalAlignmentValues to)) in at)
            {
                List<StyledTextSpan> runs = [.. parts.SelectMany(p => p.Runs)];
                var line = new VisualLine(parts[0].Left, parts[^1].Right, runs.Min(r => r.Bottom), runs.Max(r => r.Top), runs);
                bool center = to == S.HorizontalAlignmentValues.CenterContinuous, dark = ground is not null && IsDarkHex(ground);
                double from = grid.Edges[col], until = grid.Edges[col + 1];
                string text = line.PlainText.Trim();
                // A number shows as #### when its column is too narrow; there it stays text, which may reach over the next column
                bool fits = parts.Count == 1 && line.Right - line.Left + CellPad < wide[col];
                S.Cell made = Cell(col, row.Number, [line], to == S.HorizontalAlignmentValues.Right ? W.JustificationValues.Right : W.JustificationValues.Left, from, until, top, bottom, ground, none, head: !fits, one: false, page.Size.HeightPt, null, c => c);
                if (center)
                {
                    StyledTextSpan main = MainOf(runs);
                    looksOf[made] = r => styles.Look(main, InkOf(main, dark), ground, r, null, to, S.VerticalAlignmentValues.Center, 0, false);
                    made.StyleIndex = looksOf[made](none);
                }
                cells[col] = made;

                // A title that is higher than its row, because smaller lines stand beside it, takes the next row too
                if (next is { Table: null } && row.Table is null && !center && row.Height < parts.Max(p => p.Size) * 1.05 && next.Parts.TrueForAll(p => p.Left > parts[^1].Right + 1 || p.Right < parts[0].Left - 1))
                {
                    int first = to == S.HorizontalAlignmentValues.Right ? grid.At(parts[0].Left) : col, last = to == S.HorizontalAlignmentValues.Right ? col : Math.Max(col, grid.At(parts[^1].Right - 2));
                    if (first == col && Enumerable.Range(col, last - col + 1).All(c => (c == col || !at.ContainsKey(c)) && !taken.Contains((next.Number, c)) && grid.At(next.Parts.Count > 0 ? next.Parts.Min(p => p.Left) : grid.Edges[^1]) > last))
                    {
                        merges.Append(new S.MergeCell { Reference = $"{ColumnLetter(col)}{row.Number}:{ColumnLetter(last)}{next.Number}" });
                        for (int c = col; c <= last; c++) taken.Add((next.Number, c));
                        StyledTextSpan main = MainOf(runs);
                        looksOf[made] = r => styles.Look(main, InkOf(main, dark), ground, r, null, S.HorizontalAlignmentValues.Left, S.VerticalAlignmentValues.Center, (int)Math.Round(Math.Max(0, evenLeft(line.Left) - from - 2.2) / IndentWide), false);
                        made.StyleIndex = looksOf[made](none);
                    }
                }
            }
            bool centered = at.Count == 1 && at.First().Value.To == S.HorizontalAlignmentValues.CenterContinuous;
            if (ground is not null || centered)
                for (int c = 0; c < grid.Columns; c++)
                    cells.TryAdd(c, new S.Cell { CellReference = ColumnLetter(c) + row.Number, StyleIndex = styles.Look(null, null, ground, none, null, centered ? S.HorizontalAlignmentValues.CenterContinuous : null, S.VerticalAlignmentValues.Center, 0, false) });
        }
    }

    private static double LineTop(VisualLine line) => BaseOf(line) + line.Runs.Max(r => r.FontSizePt) * 0.95;
    private static double LineBottom(VisualLine line) => BaseOf(line) - line.Runs.Max(r => r.FontSizePt) * 0.25;
    private static double BaseOf(VisualLine line) => -BaselineFromTop(line, 0);
    private static double LineOfSheet(VisualLine line) => line.Runs.Max(r => r.FontSizePt) * 1.27;
    private static bool SameInk(StyledTextSpan a, StyledTextSpan b) => a.IsBold == b.IsBold && a.IsItalic == b.IsItalic && a.IsUnderline == b.IsUnderline && a.IsStruck == b.IsStruck && a.ColorHex == b.ColorHex && Math.Abs(a.FontSizePt - b.FontSizePt) < 0.4 && a.FontName == b.FontName;

    private static bool IsHeadRow(DetectedTable t, int r, bool noneYet)
    {
        string[] says = [.. Enumerable.Range(0, t.ColCount).Select(c => t.Cells[r, c].IsMergedContinuation ? "" : t.Cells[r, c].PlainText.Trim())];
        int filled = says.Count(s => s.Length > 0);
        return !says.Any(IsSummableNumeric) && (r == 0 && (filled >= 2 || t.ColCount == 1) || r is > 0 and <= 5 && noneYet && filled >= 2);
    }

    /// <summary>The words of a cell, with each piece in its own look where they differ.</summary>
    private static S.InlineString Written(List<VisualLine> lines, StyledTextSpan main, bool dark)
    {
        var pieces = new List<(string Text, StyledTextSpan Style, double Rise)>();
        for (int i = 0; i < lines.Count; i++)
        {
            // What its cell cuts off on the page is in the sheet as a whole; Excel cuts it off the same way
            foreach (PlacedRun r in RunsOf([.. lines[i].Runs.Select(r => r.FullText is { } full ? r with { Text = full } : r)], spread: false))
            {
                string text = r.Text.Replace('\uF0B7', '•');
                if (r.Hole > 0) text = new string(' ', Math.Clamp((int)Math.Round(r.Hole / (r.Style.FontSizePt * 0.27)), 2, 60)) + text;
                if (pieces.Count == 0) text = text.TrimStart();
                pieces.Add((SanitizeXml(text), r.Style, r.Rise));
            }
            if (i + 1 < lines.Count && pieces.Count > 0) pieces[^1] = (pieces[^1].Text.TrimEnd() + "\n", pieces[^1].Style, pieces[^1].Rise);
        }
        if (pieces.TrueForAll(p => p.Rise == 0 && SameInk(p.Style, main) && WebFont(p.Style, p.Text) == WebFont(main, main.Text)))
            return new S.InlineString(new S.Text(string.Concat(pieces.Select(p => p.Text)).TrimEnd()) { Space = SpaceProcessingModeValues.Preserve });
        var made = new S.InlineString();
        foreach (var (text, style, rise) in pieces.Where(p => p.Text.Length > 0))
        {
            var how = new S.RunProperties(new S.RunFont { Val = WebFont(style, text) });
            if (style.IsBold) how.Append(new S.Bold());
            if (style.IsItalic) how.Append(new S.Italic());
            if (style.IsStruck) how.Append(new S.Strike());
            how.Append(new S.Color { Rgb = "FF" + InkOf(style, dark) }, new S.FontSize { Val = SheetSize(rise == 0 ? style.FontSizePt : style.FontSizePt / 0.65) });
            if (style.IsUnderline) how.Append(new S.Underline());
            if (rise != 0) how.Append(new S.VerticalTextAlignment { Val = rise > 0 ? S.VerticalAlignmentRunValues.Superscript : S.VerticalAlignmentRunValues.Subscript });
            made.Append(new S.Run(how, new S.Text(text) { Space = SpaceProcessingModeValues.Preserve }));
        }
        return made;
    }

    /// <summary>What has been added up so far on a sheet. A printed total turns into a formula only if the formula gives exactly the printed number.</summary>
    private sealed class SheetSums
    {
        private uint _from, _to, _row;
        private bool _total, _grand, _head;
        private readonly Dictionary<int, (int Count, double Sum)> _down = [];
        private readonly List<(uint Row, Dictionary<int, double> Values)> _totals = [];
        private readonly Dictionary<int, double> _inRow = [];

        public void StartTable() { CloseRow(); (_from, _to) = (0, 0); _down.Clear(); _totals.Clear(); }

        public void StartRow(uint row, bool head, string label)
        {
            CloseRow();
            (_row, _head, _total, _grand) = (row, head, !head && TotalRowRegex().IsMatch(label), !head && GrandTotalRegex().IsMatch(label));
        }

        private void CloseRow()
        {
            if (_row > 0 && _total) { _totals.Add((_row, new(_inRow))); (_from, _to) = (0, 0); _down.Clear(); }
            else if (_row > 0 && !_head)
            {
                if (_from == 0) _from = _row;
                _to = _row;
                foreach ((int c, double v) in _inRow) _down[c] = _down.TryGetValue(c, out var d) ? (d.Count + 1, d.Sum + v) : (1, v);
            }
            _row = 0;
            _inRow.Clear();
        }

        public void Add(int col, double value) => _inRow.TryAdd(col, value);
        private static bool Same(double worked, double printed, int decimals) => Math.Abs(Math.Round(worked, decimals, MidpointRounding.AwayFromZero) - printed) < 1e-6 * Math.Max(1, Math.Abs(printed) * 1e-6);

        public string? Down(int col, double printed, int decimals)
        {
            if (!_total) return null;
            string letter = ColumnLetter(col);
            if (_from > 0 && _to < _row && _down.TryGetValue(col, out var d) && d.Count >= 2 && Same(d.Sum, printed, decimals)) return $"SUM({letter}{_from}:{letter}{_to})";
            if (!_grand) return null;
            var parts = _totals.Where(t => t.Values.ContainsKey(col)).ToList();
            return parts.Count >= 2 && Same(parts.Sum(t => t.Values[col]), printed, decimals) ? string.Join("+", parts.Select(t => letter + t.Row)) : null;
        }

        public string? Across(HorizontalFormulaSpec spec, Func<int, int> columnOf, double printed, int decimals)
        {
            int[] from = [.. spec.OperandCols.Select(columnOf)];
            if (_total || _head || !from.All(_inRow.ContainsKey)) return null;
            double worked = spec.Op switch { HorizontalOp.Diff => _inRow[from[0]] - _inRow[from[1]], HorizontalOp.Product => _inRow[from[0]] * _inRow[from[1]], _ => from.Sum(c => _inRow[c]) };
            if (!Same(worked, printed, decimals)) return null;
            return spec.Op switch
            {
                HorizontalOp.Diff => $"{ColumnLetter(from[0])}{_row}-{ColumnLetter(from[1])}{_row}",
                HorizontalOp.Product => $"{ColumnLetter(from[0])}{_row}*{ColumnLetter(from[1])}{_row}",
                _ => BuildSafeRowSumFormula(from, _row)
            };
        }
    }

    /// <summary>Pictures and drawn things over the cells where the page has them, and text that stands on its side in boxes of its own.</summary>
    private static void AppendSheetPictures(WorksheetPart part, S.Worksheet sheet, List<(SheetPage Page, List<SheetRow> Rows)> places, SheetGrid grid, double[] wide)
    {
        var board = new X.WorksheetDrawing();
        DrawingsPart? drawings = null;
        uint id = 1;
        foreach ((SheetPage page, List<SheetRow> rows) in places)
        {
            if (rows.Count == 0) continue;
            void Put(double x, double y, double width, double height, OpenXmlElement what)
            {
                int col = grid.At(x - 2), row = rows.FindLastIndex(r => r.Top <= y + 0.01);
                if (row < 0) row = 0;
                double inCol = Math.Clamp((x - grid.Edges[col]) * wide[col] / Math.Max(1, grid.Edges[col + 1] - grid.Edges[col]), 0, 5000), inRow = Math.Clamp(y - rows[row].Top, 0, rows[row].Height);
                board.Append(new X.OneCellAnchor(
                    new X.FromMarker(new X.ColumnId(col.ToString(CultureInfo.InvariantCulture)), new X.ColumnOffset(Emu(inCol).ToString(CultureInfo.InvariantCulture)), new X.RowId((rows[row].Number - 1).ToString(CultureInfo.InvariantCulture)), new X.RowOffset(Emu(inRow).ToString(CultureInfo.InvariantCulture))),
                    new X.Extent { Cx = Math.Max(1, Emu(width)), Cy = Math.Max(1, Emu(height)) }, what, new X.ClientData()));
            }
            foreach (PageEmbeddedImage image in page.Pictures.Where(i => i.FileBytes.Length > 0 && !page.AsRules.Contains(i)).OrderBy(i => i.OnTop))
            {
                double top = page.Size.HeightPt - image.Top;
                byte[] bytes = image.FileBytes;
                PartTypeInfo type = image.MediaType == "image/jpeg" ? ImagePartType.Jpeg : ImagePartType.Png;
                if (image.IsDrawing)
                {
                    // Pictures lie over the cells. One that would cover words shows them itself; plain grounds are the colour of the cells.
                    Rect[] words = [.. rows.SelectMany(r => r.Parts).Where(p => p.Left < image.Right - 1 && p.Right > image.Left + 1 && p.Base > top + 1 && p.Base - p.Size * 0.7 < top + image.Top - image.Bottom - 1).Select(p => new Rect(p.Left - image.Left, p.Base - p.Size * 0.7 - top, Math.Max(1, p.Right - p.Left), p.Size * 0.7))];
                    (bool covers, bool plain) = LooksOf(image, words);
                    if (covers && plain) continue;
                    if (covers) bytes = page.Cut(new Rect(image.Left, top, image.Right - image.Left, image.Top - image.Bottom));
                }
                drawings ??= part.AddNewPart<DrawingsPart>();
                ImagePart file = drawings.AddImagePart(type);
                using (var ms = new MemoryStream(bytes)) file.FeedData(ms);
                Put(image.Left, top, image.Right - image.Left, image.Top - image.Bottom, new X.Picture(
                    new X.NonVisualPictureProperties(new X.NonVisualDrawingProperties { Id = ++id, Name = $"Picture {id}", Description = image.IsDrawing ? null : page.Says(image) }, new X.NonVisualPictureDrawingProperties(new A.PictureLocks { NoChangeAspect = true })),
                    new X.BlipFill(new A.Blip { Embed = drawings.GetIdOfPart(file) }, new A.Stretch(new A.FillRectangle())),
                    new X.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = Math.Max(1, Emu(image.Right - image.Left)), Cy = Math.Max(1, Emu(image.Top - image.Bottom)) }), new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })));
            }
            foreach (StyledTextSpan s in TurnedOn(page.Blocks))
            {
                (double x, double y, double w, double h) = TurnedBox(s, page.Size.HeightPt);
                var how = new A.RunProperties(new A.SolidFill(new A.RgbColorModelHex { Val = InkOf(s, true) }), new A.LatinFont { Typeface = WebFont(s, s.Text) }) { Language = "en-IN", FontSize = (int)Math.Clamp(Math.Round(s.FontSizePt * 100), 100, 400000), Bold = s.IsBold, Italic = s.IsItalic };
                Put(x, y, w, h, new X.Shape(
                    new X.NonVisualShapeProperties(new X.NonVisualDrawingProperties { Id = ++id, Name = $"Text {id}" }, new X.NonVisualShapeDrawingProperties { TextBox = true }),
                    new X.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = Emu(w), Cy = Emu(h) }) { Rotation = (int)Math.Round(s.Turn * 60000) % 21600000 }, new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }, new A.NoFill(), new A.Outline(new A.NoFill())),
                    new X.TextBody(new A.BodyProperties { LeftInset = 0, TopInset = 0, RightInset = 0, BottomInset = 0, Wrap = A.TextWrappingValues.None, Anchor = A.TextAnchoringTypeValues.Center, VerticalOverflow = A.TextVerticalOverflowValues.Overflow, HorizontalOverflow = A.TextHorizontalOverflowValues.Overflow }, new A.ListStyle(),
                        new A.Paragraph(new A.ParagraphProperties { Alignment = A.TextAlignmentTypeValues.Center }, new A.Run(how, new A.Text(SanitizeXml(s.Text)))))) { Macro = "", TextLink = "" });
            }
        }
        if (!board.HasChildren) return;
        drawings ??= part.AddNewPart<DrawingsPart>();
        drawings.WorksheetDrawing = board;
        board.Save();
        sheet.Append(new S.Drawing { Id = part.GetIdOfPart(drawings) });
    }

    /// <summary>Lines drawn across the page that run along the columns become the lower border of the row they stand under.</summary>
    private static Dictionary<SheetRow, List<(double Left, double Right, CellRule Rule)>> RulesOf(SheetPage page, List<SheetRow> rows, SheetGrid grid)
    {
        var found = new Dictionary<SheetRow, List<(double, double, CellRule)>>();
        foreach (PageEmbeddedImage image in page.Pictures.Where(i => i.IsDrawing && i.Top - i.Bottom < 5.5 && i.Right - i.Left > 25))
        {
            double y = page.Size.HeightPt - (image.Top + image.Bottom) / 2;
            SheetRow? row = rows.Where(r => r.Table is null).MinBy(r => Math.Abs(r.Top + r.Height - y));
            if (row is null || Math.Abs(row.Top + row.Height - y) > 6) continue;
            // Only where it covers whole columns; a short line stays what it is
            double covered = Enumerable.Range(0, grid.Columns).Where(c => Math.Min(image.Right, grid.Edges[c + 1]) - Math.Max(image.Left, grid.Edges[c]) >= 0.5 * (grid.Edges[c + 1] - grid.Edges[c])).Sum(c => grid.Edges[c + 1] - grid.Edges[c]);
            if (Math.Abs(covered - (image.Right - image.Left)) > Math.Max(12, 0.12 * (image.Right - image.Left))) continue;
            (byte[] px, int w, int h) = Dots(image);
            int middle = w / 2, bands = 0, thick = 0;
            string hex = "000000";
            for (int i = 0; i < h; i++)
            {
                int at = (i * w + middle) * 4;
                if (px[at + 3] <= 100) continue;
                if (i == 0 || px[at - w * 4 + 3] <= 100) bands++;
                thick++;
                if (px[at + 3] > 200) hex = $"{px[at + 2]:X2}{px[at + 1]:X2}{px[at]:X2}";
            }
            if (bands is 0 or > 2) continue;
            if (!found.TryGetValue(row, out var there)) found[row] = there = [];
            there.Add((image.Left, image.Right, new CellRule(hex, thick * (image.Top - image.Bottom) / h / bands, bands == 2)));
            page.AsRules.Add(image);
        }
        return found;
    }

    private static (byte[] Dots, int Width, int Height) Dots(PageEmbeddedImage image)
    {
        using var ms = new MemoryStream(image.FileBytes);
        var seen = new FormatConvertedBitmap(BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0], PixelFormats.Bgra32, null, 0);
        var px = new byte[seen.PixelWidth * seen.PixelHeight * 4];
        seen.CopyPixels(px, seen.PixelWidth * 4, 0);
        return (px, seen.PixelWidth, seen.PixelHeight);
    }

    private static byte[] CutFromPage(PdfEngine engine, int page, Rect box)
    {
        const double k = 200 / 72d;
        PdfPageSize size = engine.PageSizes[page];
        BitmapSource whole = engine.RenderPage(page, Math.Max(1, (int)(size.WidthPt * k)), Math.Max(1, (int)(size.HeightPt * k)), dpi: 200, lcdText: false);
        int x = Math.Clamp((int)(box.X * k), 0, whole.PixelWidth - 1), y = Math.Clamp((int)(box.Y * k), 0, whole.PixelHeight - 1);
        var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(new CroppedBitmap(whole, new Int32Rect(x, y, Math.Clamp((int)(box.Width * k), 1, whole.PixelWidth - x), Math.Clamp((int)(box.Height * k), 1, whole.PixelHeight - y)))) } };
        using var ms = new MemoryStream();
        png.Save(ms);
        return ms.ToArray();
    }

    /// <summary>Whether a drawing would hide the words that stand on it, and whether it is no more than a plain ground.</summary>
    private static (bool Covers, bool Plain) LooksOf(PageEmbeddedImage image, Rect[] words)
    {
        if (words.Length == 0) return (false, false);
        (byte[] px, int w, int h) = Dots(image);
        int solid = 0, all = 0;
        double kx = w / Math.Max(0.1, image.Right - image.Left), ky = h / Math.Max(0.1, image.Top - image.Bottom);
        foreach (Rect r in words)
            for (int y = Math.Max(0, (int)(r.Top * ky)); y < Math.Min(h, r.Bottom * ky); y += 2)
                for (int x = Math.Max(0, (int)(r.Left * kx)); x < Math.Min(w, r.Right * kx); x += 2) { all++; if (px[(y * w + x) * 4 + 3] > 60) solid++; }
        if (all == 0 || solid < all * 0.15) return (false, false);
        var colours = new Dictionary<int, int>();
        int drawn = 0;
        for (int i = 0; i < px.Length; i += 4 * 3)
        {
            if (px[i + 3] < 128) continue;
            drawn++;
            int colour = px[i] >> 4 | px[i + 1] >> 4 << 4 | px[i + 2] >> 4 << 8;
            colours[colour] = colours.GetValueOrDefault(colour) + 1;
        }
        return (true, drawn > 0 && colours.Values.Max() > drawn * 0.93);
    }
}
