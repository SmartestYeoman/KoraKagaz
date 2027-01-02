using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace KoraKagaz;

/// <summary>
/// A PDF says for each of its letters what letter it is, and some say it wrongly: the page shows a PAN, the file holds other letters. Nothing that searches
/// the text can find it then, and nobody would be told. So one line of each font is read from its picture and compared with what the file says.
/// A page with a font that says something else is read like a scan.
/// </summary>
internal static class TrueText
{
    private sealed class Seen
    {
        public readonly ConcurrentDictionary<string, bool> Lies = new(StringComparer.Ordinal);
        public readonly SemaphoreSlim One = new(1, 1);
    }

    private static readonly ConditionalWeakTable<PdfEngine, Seen> s_seen = [];

    /// <summary>What <see cref="TextQualitySanitizer.EvaluateTextQuality"/> says about the text of a page, and whether it is what the page shows.</summary>
    public static async Task<TextQualityReport> JudgeAsync(PdfEngine engine, int page, string? text, CancellationToken ct, int sparse = 15)
    {
        TextQualityReport q = TextQualitySanitizer.EvaluateTextQuality(text, sparse);
        return q.NeedsOcrFallback || !await SaysOtherwiseAsync(engine, page, ct).ConfigureAwait(false) ? q : q with { NeedsOcrFallback = true, Reason = "The file names its letters wrongly" };
    }

    private static async Task<bool> SaysOtherwiseAsync(PdfEngine engine, int page, CancellationToken ct)
    {
        Seen seen = s_seen.GetOrCreateValue(engine);
        var samples = Samples(engine, page);
        if (samples.Count == 0) return false;
        await seen.One.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var font in samples.GroupBy(s => s.Font).Where(g => !seen.Lies.ContainsKey(g.Key)))
            {
                bool lies = false, compared = false;
                foreach (var (_, pieces) in font)
                {
                    string drawn = "", said = "";
                    foreach (var (text, box) in pieces)
                    {
                        OcrPageResult read = await PdfOcrService.RecognizeImageRegionsAsync(engine, page, [box], languageTag: null, dpi: 300, ct: ct).ConfigureAwait(false);
                        string one = Plain(string.Concat(read.Words.Select(w => w.Text)));
                        // Nothing to read there: white or covered letters say nothing about the font
                        if (one.Length * 2 < Plain(text).Length) continue;
                        drawn += one;
                        said += Plain(text);
                    }
                    if (drawn.Length < 5) continue;
                    // Writing that is not Latin is often read as Latin nonsense: that says nothing about the font, and reading the page again would make it worse
                    if (said.Count(c => c > '\u024F' && c < '\uE000') * 2 > said.Length) continue;
                    compared = true;
                    lies |= Alike(said, drawn) < 0.5;
                }
                if (compared) seen.Lies[font.Key] = lies;
                if (lies) AppLogger.Info("Text", $"Page {page + 1}: a font of this document names its letters wrongly, so its pages are read from the picture");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { AppLogger.Warn("Text", $"Page {page + 1}: the text could not be compared with the picture", ex.Message); return false; }
        finally { seen.One.Release(); }
        return samples.Any(s => seen.Lies.GetValueOrDefault(s.Font));
    }

    private static string Plain(string s) => string.Concat(s.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>1 for the same text, about 0.1 to 0.2 for two that have nothing to do with each other.</summary>
    internal static double Alike(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        // Numbers moved by one (123 for 234) share many digits, but none in its place
        if (a.Length == b.Length) return a.Zip(b, (x, y) => x == y ? 1.0 : 0).Average();
        int[] row = [.. Enumerable.Range(0, b.Length + 1)];
        for (int i = 1; i <= a.Length; i++)
        {
            int corner = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++) { int up = row[j]; row[j] = Math.Min(Math.Min(up, row[j - 1]) + 1, corner + (a[i - 1] == b[j - 1] ? 0 : 1)); corner = up; }
        }
        return 1 - row[b.Length] / (double)Math.Max(a.Length, b.Length);
    }

    /// <summary>For each font of the page its longest piece of a line, and the one with most digits. Where all are short, as in a narrow table, several together.</summary>
    private static List<(string Font, List<(string Text, PdfRect Box)> Pieces)> Samples(PdfEngine engine, int page)
    {
        var pieces = new List<(string Font, string Text, PdfRect Box)>();
        foreach (var (font, letters) in engine.FontPieces(page))
        {
            List<(char Letter, TextCharBox Box)> part = [.. letters.Take(42)];
            double left = part.Min(c => c.Box.Left), right = part.Max(c => c.Box.Right), low = part.Min(c => c.Box.Bottom), high = part.Max(c => c.Box.Top);
            string text = string.Concat(part.Select(c => c.Letter));
            // A single sign, standing text, print too small to read for sure
            if (Weight(text) < 2 || high - low > right - left || high - low is < 3.5 or > 80) continue;
            pieces.Add((font, text, new PdfRect(left - 2, high + 2, right + 2, low - 2)));
        }
        var samples = new List<(string, List<(string, PdfRect)>)>();
        foreach (var g in pieces.GroupBy(p => p.Font))
        {
            var longest = g.MaxBy(p => Weight(p.Text));
            if (Weight(longest.Text) >= 6)
                samples.AddRange(new[] { longest, g.MaxBy(p => p.Text.Count(char.IsDigit)) }.Distinct().Where(p => Weight(p.Text) >= 6).Select(p => (g.Key, new List<(string, PdfRect)> { (p.Text, p.Box) })));
            else if (g.OrderByDescending(p => Weight(p.Text)).Take(6).ToList() is var few && few.Sum(p => Weight(p.Text)) >= 6)
                samples.Add((g.Key, [.. few.Select(p => (p.Text, p.Box))]));
        }
        return samples;
    }

    private static int Weight(string text) => text.Count(c => char.IsLetterOrDigit(c) || c >= '\uE000' || c < ' ');
}
