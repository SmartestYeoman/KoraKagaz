using System.Text.RegularExpressions;

namespace KoraKagaz;

/// <summary>
/// Puts amounts back together that the reader returned in pieces: "38," "196.94" or "450" ".00". The pieces must touch or nearly
/// touch on one line and form one correctly grouped amount. No digit is ever changed, and when two numbers could be meant
/// ("pages 5, 123") they stay apart.
/// </summary>
internal static partial class OcrNumberJoiner
{
    private const int MaxPieces = 6;

    // 1,23,456.78 or 1,234,567.89, with an optional currency sign, minus or brackets.
    [GeneratedRegex(@"^[(\-]?(?:₹|Rs\.?)?-?(?:\d{1,3}(?:,\d{3})+|\d{1,2}(?:,\d{2})*,\d{3}|\d+)\.\d{2}\)?(?:Cr|Dr)?\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex AmountWithPaiseRegex();

    [GeneratedRegex(@"^[(\-]?(?:₹|Rs\.?)?-?(?:\d{1,3}(?:,\d{3})+|\d{1,2}(?:,\d{2})*,\d{3})\)?$", RegexOptions.IgnoreCase)]
    private static partial Regex WholeAmountRegex();

    [GeneratedRegex(@"^[(\-]?(?:₹|Rs\.?)?-?\d[\d,]*[,.]?$|^[,.]?\d[\d,]*(?:\.\d{0,2})?\)?(?:Cr|Dr)?\.?$|^[,.]$", RegexOptions.IgnoreCase)]
    private static partial Regex PieceRegex();

    public static List<OcrWordBox> Join(IReadOnlyList<OcrWordBox> words)
    {
        var result = new List<OcrWordBox>(words.Count);
        for (int i = 0; i < words.Count; i++)
        {
            int best = i;
            string text = words[i].Text, bestText = text;
            double widest = 0;
            for (int j = i + 1; j < words.Count && j < i + MaxPieces; j++)
            {
                OcrWordBox a = words[j - 1], b = words[j];
                double gap = b.X - (a.X + a.Width), height = Math.Max(a.Height, b.Height);
                bool seam = a.Text[^1] is ',' or '.' || b.Text[0] is ',' or '.';
                bool sameLine = Math.Abs(a.Y + a.Height - b.Y - b.Height) < height * 0.6;
                if (!seam || !sameLine || gap > height * 0.9 || gap < -height * 0.5 || !PieceRegex().IsMatch(a.Text) || !PieceRegex().IsMatch(b.Text)) break;
                text += b.Text;
                widest = Math.Max(widest, gap);
                // Without paise the pieces could be two numbers in a list, so they must practically touch.
                if (AmountWithPaiseRegex().IsMatch(text) || (WholeAmountRegex().IsMatch(text) && widest < height * 0.15)) { best = j; bestText = text; }
            }
            if (best == i) { result.Add(words[i]); continue; }

            double left = words[i].X, top = words[i].Y, right = 0, bottom = 0;
            for (int k = i; k <= best; k++)
            {
                left = Math.Min(left, words[k].X); top = Math.Min(top, words[k].Y);
                right = Math.Max(right, words[k].X + words[k].Width); bottom = Math.Max(bottom, words[k].Y + words[k].Height);
            }
            result.Add(new OcrWordBox(bestText, left, top, right - left, bottom - top));
            i = best;
        }
        return result;
    }
}
