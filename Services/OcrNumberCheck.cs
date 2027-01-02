using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

/// <summary>A recognised number that a person should compare with the page.</summary>
public sealed record OcrDoubt(int PageIndex, OcrWordBox Word, string Reason)
{
    /// <summary>Where the word is on the page, in PDF points.</summary>
    public PdfRect Place { get; init; }

    /// <summary>The word as it looks on the page.</summary>
    public BitmapSource? Picture { get; init; }
}

/// <summary>
/// Finds recognised numbers that cannot be right, or that the engine was unsure about. It only points at them:
/// a number is never changed here, because a silently "corrected" amount is worse than a visible doubt.
/// </summary>
internal static partial class OcrNumberCheck
{
    /// <summary>Below this certainty of the least certain character, a number is worth a look. Settable for measurements.</summary>
    internal static float UnsureBelow { get; set; } = 0.6f;

    [GeneratedRegex(@"^(\d{1,2})([-/.])(\d{1,2})\2(\d{4}|\d{2})$")] private static partial Regex DateShape();
    [GeneratedRegex(@"^\d+(?:,\d+)+(?:\.\d+)?$")] private static partial Regex CommaNumber();
    [GeneratedRegex(@"^(?:\d{1,2}(?:,\d{2})*,\d{3}|\d{1,3}(?:,\d{3})+)(?:\.\d{1,2})?$")] private static partial Regex GoodCommas();
    // "3.88,644.14", "1,25.000": a comma that became a dot, or the other way round
    [GeneratedRegex(@"^(?=.*,)(?=.*\.)\d+(?:[.,]\d+)+$")] private static partial Regex MixedMarks();
    [GeneratedRegex(@"^\d{2}[A-Z0-9]{13}$")] private static partial Regex GstinShape();
    [GeneratedRegex(@"^[A-Z]{4}O[A-Z0-9]{6}$")] private static partial Regex IfscWithLetterO();
    [GeneratedRegex(@"^[\dOolIS]*[OolIS][\dOolIS]*(?:,[\dOolIS]{2,3})*\.[\dOolIS]{2}$|^[\dOolIS]{1,3}(?:,[\dOolIS]{2,3})+(?:\.[\dOolIS]{2})?$")] private static partial Regex AmountWithLetters();
    [GeneratedRegex(@"^\d[\d,]*\.\d{2}$")] private static partial Regex Money();

    public static List<OcrDoubt> Check(OcrPageResult page)
    {
        var found = new Dictionary<OcrWordBox, string>(ReferenceEqualityComparer.Instance);
        foreach (OcrWordBox w in page.Words)
            if (Problem(Bare(w.Text), w.Confidence) is { } reason) found[w] = reason;
        CheckRunningBalance(page.Words, found);
        return [.. page.Words.Where(found.ContainsKey).Select(w => new OcrDoubt(page.PageIndex, w, found[w]))];
    }

    /// <summary>Adds the place on the page and a cut-out of it, so that a person can compare without searching.</summary>
    public static IEnumerable<OcrDoubt> WithPictures(List<OcrDoubt> doubts, PdfEngine engine, OcrPageResult page, PageCoordMap map)
    {
        if (doubts.Count == 0) yield break;
        double shrink = Math.Min(1, 2000.0 / Math.Max(page.ImageWidth, page.ImageHeight));
        int w = Math.Max(1, (int)(page.ImageWidth * shrink)), h = Math.Max(1, (int)(page.ImageHeight * shrink));
        BitmapSource whole = engine.RenderPage(page.PageIndex, w, h, rotationSteps: 0, dpi: 96, forPrint: true, lcdText: false);
        foreach (OcrDoubt d in doubts)
        {
            OcrWordBox b = d.Word;
            Point p = map.DipToPdf(new Point(b.X, b.Y)), q = map.DipToPdf(new Point(b.X + b.Width, b.Y + b.Height));
            double margin = Math.Min(b.Width, b.Height) * 0.35;
            int x0 = (int)Math.Clamp((b.X - margin) * shrink, 0, whole.PixelWidth - 1), y0 = (int)Math.Clamp((b.Y - margin) * shrink, 0, whole.PixelHeight - 1);
            int x1 = (int)Math.Clamp((b.X + b.Width + margin) * shrink, x0 + 1, whole.PixelWidth), y1 = (int)Math.Clamp((b.Y + b.Height + margin) * shrink, y0 + 1, whole.PixelHeight);
            // A real copy: a cut-out that refers to the page picture would keep the whole page in memory.
            var cut = new WriteableBitmap(new CroppedBitmap(whole, new Int32Rect(x0, y0, x1 - x0, y1 - y0)));
            cut.Freeze();
            yield return d with { Place = new PdfRect(Math.Min(p.X, q.X), Math.Max(p.Y, q.Y), Math.Max(p.X, q.X), Math.Min(p.Y, q.Y)), Picture = cut };
        }
    }

    private static string Bare(string s) => s.Trim('(', ')', '[', ']', ':', ';', ',', '.', '₹', '*', '"', '\'', '-', '+', '/', '=', '|');

    internal static string? Problem(string t, float confidence = 1)
    {
        int digits = t.Count(char.IsAsciiDigit);
        if (digits == 0) return null;
        Match d = DateShape().Match(t);
        // "1.2.24" may be a paragraph number.
        if (d.Success && !(d.Groups[2].Value == "." && d.Groups[4].Length == 2))
        {
            int a = int.Parse(d.Groups[1].Value, CultureInfo.InvariantCulture), b = int.Parse(d.Groups[3].Value, CultureInfo.InvariantCulture), y = int.Parse(d.Groups[4].Value, CultureInfo.InvariantCulture);
            if (y < 100) y += 2000;
            if (y is < 1900 or > 2100 || !(IsDay(y, b, a) || IsDay(y, a, b))) return "This date does not exist";
        }
        else if (CommaNumber().IsMatch(t))
        {
            // "12,13,14" is a list, not an amount.
            string whole = t.Split('.')[0];
            if ((t.Contains('.') || whole.Split(',').Any(g => g.Length >= 3)) && !GoodCommas().IsMatch(t)) return "The commas are in an unusual place";
        }
        else if (MixedMarks().IsMatch(t) && !GoodCommas().IsMatch(t) && Regex.Split(t, "[.,]").Any(g => g.Length >= 3)) return "A dot and a comma seem to be mixed up";
        else if (GstinShape().IsMatch(t) && t.Count(char.IsAsciiLetterUpper) >= 5 && !PdfRedaction.IsValidGstin(t)) return "The GSTIN check character does not match";
        else if (IfscWithLetterO().IsMatch(t) && digits >= 3) return "The fifth character of an IFSC is a zero, not the letter O";
        else if (digits >= 2 && t.Any(char.IsAsciiLetter) && AmountWithLetters().IsMatch(t)) return "A letter was read inside an amount";
        return digits >= 2 && confidence < UnsureBelow ? "Hard to read" : null;
    }

    private static bool IsDay(int y, int m, int d) => m is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, m);

    /// <summary>
    /// In a statement each balance is the previous one plus or minus an amount of the same row. When most rows obey this, a row that does
    /// not was read wrongly: its balance, if the next row does not fit either, otherwise its amount.
    /// </summary>
    private static void CheckRunningBalance(List<OcrWordBox> words, Dictionary<OcrWordBox, string> found)
    {
        var rows = new List<List<(OcrWordBox Word, decimal Value)>>();
        double lastX = double.MaxValue;
        foreach (OcrWordBox w in words)
        {
            if (w.X < lastX) rows.Add([]);
            lastX = w.X;
            string t = Bare(w.Text);
            if (Money().IsMatch(t) && decimal.TryParse(t, NumberStyles.AllowThousands | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal v)) rows[^1].Add((w, v));
        }
        rows.RemoveAll(r => r.Count < 2);
        if (rows.Count < 6) return;
        bool Fits(int i) => rows[i].SkipLast(1).Any(a => rows[i - 1][^1].Value + a.Value == rows[i][^1].Value || rows[i - 1][^1].Value - a.Value == rows[i][^1].Value);
        bool[] fits = [true, .. Enumerable.Range(1, rows.Count - 1).Select(Fits)];
        if (fits.Skip(1).Count(f => f) < 0.7 * (rows.Count - 1)) return;
        for (int i = 1; i < rows.Count; i++)
        {
            if (fits[i]) continue;
            bool nextFailsToo = i + 1 < rows.Count && !fits[i + 1];
            if (nextFailsToo) { found[rows[i][^1].Word] = "This balance does not follow from the row above"; i++; }
            else foreach (var (word, _) in rows[i].SkipLast(1)) found[word] = "This amount does not lead to the balance of its row";
        }
    }
}
