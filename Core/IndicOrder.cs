using System.Collections.Concurrent;

namespace KoraKagaz;

/// <summary>
/// Hindi and the scripts like it are written in the order they are spoken, but some programs store them in the PDF in the order they are drawn:
/// the short i before its letter, the r above a letter after it. Read like that the words are broken, for copying, searching, exports and Edit Text alike.
/// Here such letters take their right place. Only the letters change places; the boxes around them stay, which is the same syllable.
/// </summary>
internal static class IndicOrder
{
    public static bool IsIndic(uint c) => c is >= 0x0900 and < 0x0D80;

    private static uint Part(uint c) => (c - 0x0900) % 0x80;
    private static uint Script(uint c) => (c - 0x0900) / 0x80;
    private static bool Letter(uint c) => IsIndic(c) && (Part(c) is >= 0x15 and <= 0x39 || Script(c) == 0 && Part(c) is >= 0x58 and <= 0x5F);
    private static bool Halant(uint c) => IsIndic(c) && Part(c) == 0x4D;
    private static bool Nukta(uint c) => IsIndic(c) && Part(c) == 0x3C;
    private static bool Joiner(uint c) => c is 0x200C or 0x200D;
    private static bool Ra(uint c) => IsIndic(c) && Part(c) == 0x30 && Script(c) is 0 or 1 or 3 or 4 or 5 or 7;
    /// <summary>A vowel sign that is drawn to the left of the letter after which it is written.</summary>
    private static bool Before(uint c) => IsIndic(c) && (Script(c) switch { 0 or 2 or 3 => Part(c) == 0x3F, 1 => Part(c) is 0x3F or 0x47 or 0x48, 4 => Part(c) is 0x47, 5 or 7 => Part(c) is 0x46 or 0x47 or 0x48, _ => false });
    private static bool Sign(uint c) => IsIndic(c) && (Part(c) is >= 0x3E and <= 0x4C or <= 0x03 or 0x55 or 0x56 or 0x57 or 0x62 or 0x63);

    /// <summary>Where the letters stand that begin at a place: letter, joined to the next by a halant, and so on.</summary>
    private static int ClusterEnd(IReadOnlyList<uint> t, int at)
    {
        if (at >= t.Count || !Letter(t[at])) return at;
        int i = at + 1;
        while (i < t.Count)
        {
            if (Nukta(t[i])) { i++; continue; }
            if (!Halant(t[i]) || Script(t[i]) == 5) break; // Tamil does not join its letters
            int next = i + 1;
            while (next < t.Count && Joiner(t[next])) next++;
            if (next >= t.Count || !Letter(t[next])) break;
            i = next + 1;
        }
        return i;
    }

    private static int ClusterStart(IReadOnlyList<uint> t, int end)
    {
        int i = end;
        while (i > 0 && (Sign(t[i - 1]) || Nukta(t[i - 1]))) i--;
        if (i == 0 || !Letter(t[i - 1])) return -1;
        i--;
        while (i > 1)
        {
            int j = i;
            while (j > 0 && Joiner(t[j - 1])) j--;
            if (j < 2 || !Halant(t[j - 1]) || Script(t[j - 1]) == 5) break;
            j--;
            if (j > 0 && Nukta(t[j - 1])) j--;
            // An r with its halant in front belongs to the letter before it, it is no part of this one
            if (j == 0 || !Letter(t[j - 1])) break;
            i = j - 1;
        }
        return i;
    }

    /// <summary>Whether a text stands in the order it is drawn: signs are where no word can have them.</summary>
    public static (bool Left, bool Above) Drawn(IReadOnlyList<uint> t)
    {
        int left = 0, leftWrong = 0, above = 0, aboveWrong = 0;
        for (int i = 0; i < t.Count; i++)
        {
            if (Before(t[i])) { left++; if (i == 0 || !Letter(t[i - 1]) && !Nukta(t[i - 1]) && !Joiner(t[i - 1]) && !(Script(t[i]) is 1 or 5 or 7 && Halant(t[i - 1]))) leftWrong++; }
            else if (Ra(t[i]) && i + 1 < t.Count && Halant(t[i + 1]) && !(i > 0 && Halant(t[i - 1])))
            {
                above++;
                // At the end of a word, or before a vowel sign, no r can be joined to anything
                if (i > 0 && IsIndic(t[i - 1]) && (i + 2 >= t.Count || !Letter(t[i + 2]) && !Joiner(t[i + 2]))) aboveWrong++;
            }
        }
        return (leftWrong > 0 && leftWrong * 5 >= left, aboveWrong > 0 && aboveWrong * 5 >= above);
    }

    /// <summary>The order in which the letters are to be read, or null when nothing moves.</summary>
    public static int[]? Order(IReadOnlyList<uint> t, bool left, bool above)
    {
        if (!left && !above) return null;
        var text = new List<uint>(t);
        var order = Enumerable.Range(0, t.Count).ToList();
        bool moved = false;
        void Move(int from, int count, int to) // "to" counts before the move
        {
            var c = text.GetRange(from, count); var o = order.GetRange(from, count);
            text.RemoveRange(from, count); order.RemoveRange(from, count);
            if (to > from) to -= count;
            text.InsertRange(to, c); order.InsertRange(to, o);
            moved = true;
        }
        if (left)
            for (int i = 0; i < text.Count; i++)
            {
                if (!Before(text[i])) continue;
                int end = ClusterEnd(text, i + 1);
                if (end == i + 1) continue;
                Move(i, 1, end);
                i = end - 1;
            }
        if (above)
            for (int i = 1; i + 1 < text.Count; i++)
            {
                if (!Ra(text[i]) || !Halant(text[i + 1]) || Halant(text[i - 1])) continue;
                int start = ClusterStart(text, i);
                if (start < 0) continue;
                Move(i, 2, start);
                i++;
            }
        return moved ? [.. order] : null;
    }

    public static string Right(string text)
    {
        if (!text.Any(c => IsIndic(c))) return text;
        uint[] t = [.. text.Select(c => (uint)c)];
        (bool left, bool above) = Drawn(t);
        return Right(text, left, above);
    }

    public static string Right(string text, bool left, bool above) =>
        Order([.. text.Select(c => (uint)c)], left, above) is { } order ? string.Concat(order.Select(i => text[i])) : text;

    // ---------------------------------------------------------------- pages that are read through PDFium

    /// <summary>What was found out about the text of one page.</summary>
    public sealed class Page
    {
        /// <summary>By place: the letter the file has there, and the one to read.</summary>
        public readonly Dictionary<int, (uint Stored, uint Read)> Changed = [];
        /// <summary>The fonts whose text stands in the order it is drawn.</summary>
        public readonly Dictionary<IntPtr, (bool Left, bool Above)> Fonts = [];
    }

    private static readonly ConcurrentDictionary<IntPtr, Page> s_pages = new();
    private static readonly Page s_none = new();

    public static void Forget(IntPtr textPage) { if (!s_pages.IsEmpty) s_pages.TryRemove(textPage, out _); }

    public static Page Of(IntPtr textPage) => s_pages.GetOrAdd(textPage, static p =>
    {
        int count = PdfiumNative.FPDFText_CountChars(p);
        var text = new uint[count];
        var fonts = new IntPtr[count];
        for (int i = 0; i < count; i++)
        {
            text[i] = PdfiumNative.StoredLetter(p, i);
            if ((IsIndic(text[i]) || Joiner(text[i])) && PdfiumNative.FPDFText_GetTextObject(p, i) is var of && of != IntPtr.Zero) fonts[i] = PdfiumNative.FPDFTextObj_GetFont(of);
        }
        // Each font is judged by itself: text that was added later can stand in the right order beside text that does not
        var found = new Page();
        foreach (IntPtr font in fonts.Where(f => f != IntPtr.Zero).Distinct())
        {
            uint[] own = [.. text.Select((c, i) => fonts[i] == font ? c : ' ')];
            (bool left, bool above) = Drawn(own);
            if (!left && !above) continue;
            found.Fonts[font] = (left, above);
            if (Order(own, left, above) is not { } order) continue;
            for (int i = 0; i < count; i++) if (fonts[i] == font && fonts[order[i]] == font && order[i] != i) found.Changed[i] = (text[i], text[order[i]]);
        }
        return found.Fonts.Count > 0 ? found : s_none;
    });
}
