using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Media;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace KoraKagaz;

/// <summary>
/// A web page that looks like the PDF: every paragraph, table and picture stands where the page has it, as real text, headings, tables and links. On a phone the same parts
/// flow below each other in a readable size. In print each page comes out in its own size.
/// </summary>
public static partial class PdfConverterService
{
    private const string WebStyle = """
        * { box-sizing: border-box; }
        body { margin: 0; padding: 24px 16px; background: #f3f4f6; color: #111827; font-family: Arial, 'Nirmala UI', sans-serif; }
        .kk-page { position: relative; margin: 0 auto 24px; background: #fff; box-shadow: 0 1px 8px rgba(0,0,0,.18); overflow: hidden; }
        .kk-page > * { position: absolute; margin: 0; }
        .kk-t { white-space: pre; font-weight: 400; }
        .kk-t span, .kk-t a { line-height: 0; text-decoration-skip-ink: none; }
        .kk-g { display: inline-block; }
        a { color: inherit; }
        table.kk-tbl { border-collapse: collapse; table-layout: fixed; }
        table.kk-tbl td, table.kk-tbl th { padding: 0; vertical-align: top; text-align: left; font-weight: 400; }
        @media print { body { background: none; padding: 0; } .kk-page { margin: 0; box-shadow: none; break-after: page; print-color-adjust: exact; -webkit-print-color-adjust: exact; } .kk-page:last-child { break-after: auto; } }
        @media screen and (max-width: 640px) {
          body { padding: 0; }
          .kk-page { width: auto !important; height: auto !important; padding: 20px 16px; margin: 0 0 12px; }
          .kk-page > * { position: static; width: auto !important; height: auto !important; margin: 0 0 12px; }
          .kk-t { white-space: normal; line-height: 1.45 !important; padding: 0 !important; margin: 0 0 12px !important; }
          .kk-t span, .kk-t a { letter-spacing: 0 !important; word-spacing: 0 !important; line-height: 1.45; }
          .kk-t br, .kk-draw, .kk-i { display: none; }
          .kk-g { width: 1em !important; }
          .kk-d { background: var(--bg); padding: 6px 8px !important; }
          .kk-c { text-align: center; } .kk-r { text-align: right; }
          img { max-width: 100%; }
          table.kk-tbl { display: block; overflow-x: auto; }
          table.kk-tbl td, table.kk-tbl th { padding: 4px 6px; }
          table.kk-tbl .kk-t { white-space: nowrap; margin: 0 !important; }
        }
        """;

    private static readonly ConcurrentDictionary<(string, bool, bool), (double Above, double Below)> s_heights = new();

    /// <summary>How far the font reaches above and below the line it stands on; browsers put it in the middle of the line height.</summary>
    private static (double Above, double Below) HeightsOf(string font, bool bold, bool italic) => s_heights.GetOrAdd((font, bold, italic), k =>
        new Typeface(new FontFamily(k.Item1), k.Item3 ? FontStyles.Italic : FontStyles.Normal, k.Item2 ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out GlyphTypeface g)
            ? (g.Baseline, g.Height - g.Baseline) : (0.905, 0.212));

    /// <summary>From the top of a line of text to the height it stands on, as a browser sets it.</summary>
    private static double WebAbove(StyledTextSpan main, double pitch)
    {
        (double above, double below) = HeightsOf(WebFont(main, main.Text), main.IsBold, main.IsItalic);
        return (pitch - (above + below) * main.FontSizePt) / 2 + above * main.FontSizePt;
    }

    private static string WebFont(StyledTextSpan s, string text) => WordFont(s.FontName, text) is var f && f == "Symbol" ? "Arial" : f;
    private static StyledTextSpan MainOf(IEnumerable<StyledTextSpan> runs) => runs.MaxBy(r => r.Text.Length * r.FontSizePt)!;
    private static string FontCss(string font) => $"font-family:'{WebUtility.HtmlEncode(font.Replace("'", ""))}',{(font is "Courier New" or "Consolas" ? "monospace" : font is "Times New Roman" or "Georgia" or "Cambria" ? "'Nirmala UI',serif" : "'Nirmala UI',sans-serif")};";

    private static void AppendWebPage(StringBuilder sb, int page, PdfPageSize size, List<PageBlock> blocks, List<PageEmbeddedImage> pictures, double usualSize, Func<PageEmbeddedImage, string> source, Func<PageEmbeddedImage, string> says)
    {
        sb.AppendLine($"  <section class=\"kk-page\" data-page=\"{page + 1}\" style=\"width:{Pt(size.WidthPt)}pt;height:{Pt(size.HeightPt)}pt;page:p{(int)Math.Round(size.WidthPt)}x{(int)Math.Round(size.HeightPt)}\">");
        void Put(bool onTop)
        {
            foreach (PageEmbeddedImage i in pictures.Where(i => i.FileBytes.Length > 0 && i.OnTop == onTop))
                sb.AppendLine($"    <img{(i.IsDrawing ? " class=\"kk-draw\"" : "")} src=\"{source(i)}\" alt=\"{WebUtility.HtmlEncode(i.IsDrawing ? "" : says(i))}\" style=\"left:{Pt(i.Left)}pt;top:{Pt(size.HeightPt - i.Top)}pt;width:{Pt(i.Right - i.Left)}pt;height:{Pt(i.Top - i.Bottom)}pt\">");
        }
        Put(onTop: false);
        foreach (var (table, text) in Placed(blocks, size.HeightPt))
        {
            if (table is not null) { AppendWebTable(sb, table, size.HeightPt); continue; }
            List<StyledTextSpan> runs = [.. text!.Lines.SelectMany(l => l.Line.Runs)];
            StyledTextSpan main = MainOf(text.Lines[0].Line.Runs);
            string tag = DetermineHtmlHeadingTag(runs.Average(r => r.FontSizePt), usualSize, runs.TrueForAll(r => r.IsBold), text.Lines.Count);
            string to = text.Align == W.JustificationValues.Center ? " kk-c" : text.Align == W.JustificationValues.Right ? " kk-r" : "";
            // Pale words on a dark bar: on a phone the bar is not drawn, so the words bring their own ground
            if (text.OnDark) { to += " kk-d"; IsBanner(text.Lines[0], out string? bar); sb.Append($"    <{tag} class=\"kk-t{to}\" style=\"--bg:#{bar};left"); }
            else sb.Append($"    <{tag} class=\"kk-t{to}\" style=\"left"); 
            sb.Append($":{Pt(text.Left)}pt;top:{Pt(text.Base[0] - WebAbove(main, text.Pitch))}pt;width:{Pt(text.Right - text.Left + 2)}pt;line-height:{Pt(text.Pitch)}pt;{FontCss(WebFont(main, main.Text))}font-size:{Pt(main.FontSizePt)}pt;{(main.IsBold ? "font-weight:700;" : "")}{(main.IsItalic ? "font-style:italic;" : "")}\">");
            for (int i = 0; i < text.Lines.Count; i++)
            {
                if (i > 0) sb.Append(text.Lines[i - 1].Line.Runs[^1].Text.EndsWith('-') ? "<br>" : " <br>");
                double into = text.Lines[i].Line.Left - text.Left;
                if (into > 0.3) sb.Append($"<span class=\"kk-g kk-i\" style=\"width:{Pt(into)}pt\"></span>");
                AppendWebRuns(sb, text.Lines[i].Line.Runs, text.OnDark, text.Justified);
            }
            sb.AppendLine($"</{tag}>");
        }
        foreach (StyledTextSpan s in TurnedOn(blocks))
        {
            (double x, double y, double wide, double high) = TurnedBox(s, size.HeightPt);
            sb.Append($"    <p class=\"kk-t kk-c\" style=\"left:{Pt(x)}pt;top:{Pt(y)}pt;width:{Pt(wide)}pt;line-height:{Pt(high)}pt;text-align:center;transform:rotate({Pt(s.Turn)}deg)\">");
            AppendWebRuns(sb, [s], onDark: true, justified: false);
            sb.AppendLine("</p>");
        }
        Put(onTop: true);
        sb.AppendLine("  </section>");
    }

    private static void AppendWebRuns(StringBuilder sb, List<StyledTextSpan> runs, bool onDark, bool justified)
    {
        foreach (PlacedRun r in RunsOf(runs))
        {
            if (r.Hole > 0) sb.Append($"<span class=\"kk-g\" style=\"width:{Pt(r.Hole)}pt\"></span>");
            StyledTextSpan s = r.Style;
            string text = r.Text.Replace('\uF0B7', '•'), font = WebFont(s, text);
            var css = new StringBuilder($"font-size:{Pt(s.FontSizePt)}pt;color:#{InkOf(s, onDark)};{FontCss(font)}");
            css.Append(s.IsBold ? "font-weight:700;" : "font-weight:400;").Append(s.IsItalic ? "font-style:italic;" : "font-style:normal;");
            if (s.IsUnderline || s.IsStruck) css.Append($"text-decoration:{(s.IsUnderline ? "underline " : "")}{(s.IsStruck ? "line-through" : "")};");
            if (s.Behind is { } behind) css.Append($"background-color:#{behind.Hex};");
            if (r.Rise != 0) css.Append($"vertical-align:{Pt(r.Rise)}pt;");
            // Printers widen the spaces of a full line, not its letters
            int spaces = justified ? text.Count(c => c == ' ') : 0;
            if (Math.Abs(r.Spread) >= 0.005) css.Append(spaces > 0 ? $"word-spacing:{(r.Spread * text.Length / spaces).ToString("0.###", CultureInfo.InvariantCulture)}pt;" : $"letter-spacing:{r.Spread.ToString("0.###", CultureInfo.InvariantCulture)}pt;");
            string shown = WebUtility.HtmlEncode(text);
            sb.Append(s.Url is { } url ? $"<a href=\"{WebUtility.HtmlEncode(url)}\" style=\"{css}\">{shown}</a>" : $"<span style=\"{css}\">{shown}</span>");
        }
    }

    private static void AppendWebTable(StringBuilder sb, DetectedTable table, double pageHeight)
    {
        double[] ys = RowTops(table);
        sb.Append($"    <table class=\"kk-tbl\" style=\"left:{Pt(table.LeftX)}pt;top:{Pt(pageHeight - ys[0])}pt;width:{Pt(table.RightX - table.LeftX)}pt\"><colgroup>");
        for (int c = 0; c < table.ColCount; c++) sb.Append($"<col style=\"width:{Pt(table.ColXs[c + 1] - table.ColXs[c])}pt\">");
        sb.AppendLine("</colgroup>");
        static string Rule(string side, CellRule? rule) => rule is not { } r ? "" : $"border-{side}:{Pt(Math.Max(r.Double ? 2.25 : 0.4, r.Thickness * (r.Double ? 3 : 1)))}pt {(r.Double ? "double" : "solid")} #{r.Hex};";
        for (int r = 0; r < table.RowCount; r++)
        {
            sb.AppendLine($"      <tr style=\"height:{Pt(ys[r] - ys[r + 1])}pt\">");
            for (int c = 0; c < table.ColCount; c++)
            {
                TableCellData cell = table.Cells[r, c];
                if (cell.IsMergedContinuation) continue;
                // The first row names the columns when it is set apart from the others
                string tag = r == 0 && table.RowCount > 1 && cell.Lines.Count > 0 && cell.Lines.TrueForAll(l => l.Runs.TrueForAll(x => x.IsBold)) ? "th" : "td";
                sb.Append($"        <{tag}{(cell.ColSpan > 1 ? $" colspan=\"{cell.ColSpan}\"" : "")}{(cell.RowSpan > 1 ? $" rowspan=\"{cell.RowSpan}\"" : "")} style=\"{(cell.FillHex is { } fill ? $"background-color:#{fill};" : "")}{Rule("top", cell.Rules?.Top)}{Rule("bottom", cell.Rules?.Bottom)}{Rule("left", cell.Rules?.Left)}{Rule("right", cell.Rules?.Right)}\">");
                bool dark = cell.FillHex is { } f && IsDarkHex(f);
                double left = table.ColXs[c], cursor = pageHeight - ys[r] + (cell.Rules?.Top?.Thickness ?? 0) / 2, edge = (cell.Rules?.Left?.Thickness ?? 0) / 2;
                string to = AlignOf(table, cell) is var align && align == W.JustificationValues.Center ? " kk-c" : align == W.JustificationValues.Right ? " kk-r" : "";
                foreach (VisualLine line in cell.Lines.Where(l => l.Runs.Count > 0))
                {
                    StyledTextSpan main = MainOf(line.Runs);
                    double pitch = main.FontSizePt * 1.15, top = BaselineFromTop(line, pageHeight) - WebAbove(main, pitch);
                    sb.Append($"<div class=\"kk-t{to}\" style=\"height:{Pt(pitch)}pt;line-height:{Pt(pitch)}pt;margin-top:{Pt(top - cursor)}pt;padding-left:{Pt(Math.Max(0, line.Left - left - edge))}pt;{FontCss(WebFont(main, main.Text))}font-size:{Pt(main.FontSizePt)}pt\">");
                    AppendWebRuns(sb, line.Runs, dark, justified: false);
                    sb.Append("</div>");
                    cursor = top + pitch;
                }
                sb.AppendLine($"</{tag}>");
            }
            sb.AppendLine("      </tr>");
        }
        sb.AppendLine("    </table>");
    }
}
