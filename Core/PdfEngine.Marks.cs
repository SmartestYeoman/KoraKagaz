namespace KoraKagaz;

/// <summary>A colour laid behind words with a marker, and how far it reaches up and down.</summary>
public readonly record struct TextMarker(string Hex, double Bottom, double Top);

/// <summary>A place on the page that opens a web address.</summary>
public readonly record struct TextLink(PdfRect Area, string Url);

public sealed partial class PdfEngine
{
    [System.Text.RegularExpressions.GeneratedRegex("Bold|Black|Heavy|Demi", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SaysBold();

    [System.Text.RegularExpressions.GeneratedRegex("Italic|Oblique|Regular|Light|Book|Roman$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SaysNotBold();

    /// <summary>One letter as it is seen on the page, for finding what is drawn under, through and behind it.</summary>
    private readonly record struct SeenLetter(int Index, double Left, double Right, double Bottom, double Top, double Baseline, double Size);

    /// <summary>What is drawn at a letter besides the letter itself. Letters with different marks never share a piece of text.</summary>
    private readonly record struct LetterMarks(bool Under, bool Struck, TextMarker? Behind, string? Url);

    /// <summary>
    /// A PDF knows no underlined, struck or marked words; it only has lines and coloured areas near them. A line belongs to words when it begins and ends
    /// with them; the rule of a table goes on past its text.
    /// </summary>
    private static Dictionary<int, LetterMarks> FindLetterMarks(List<SeenLetter> letters, List<VectorHLine> lines, List<VectorFillRect> fills, IReadOnlyList<TextLink> links)
    {
        var marks = new Dictionary<int, LetterMarks>();
        if (letters.Count == 0) return marks;
        double largest = letters.Max(l => l.Size);
        SeenLetter[] byHeight = [.. letters.OrderBy(l => l.Baseline)];
        double[] heights = [.. byHeight.Select(l => l.Baseline)];

        List<SeenLetter> Between(double low, double high)
        {
            int at = Array.BinarySearch(heights, low);
            if (at < 0) at = ~at;
            while (at > 0 && heights[at - 1] >= low) at--;
            var found = new List<SeenLetter>();
            for (; at < byHeight.Length && heights[at] <= high; at++) found.Add(byHeight[at]);
            return found;
        }

        // Begins and ends with the words, and has no hole between them as wide as between two columns
        static bool Hugs(List<SeenLetter> on, double left, double right, double before, double after)
        {
            if (on.Count == 0) return false;
            on.Sort((a, b) => a.Left.CompareTo(b.Left));
            double size = on.Max(l => l.Size), reach = on[0].Right;
            if (on[0].Left - left > size * before + 1) return false;
            foreach (SeenLetter l in on)
            {
                if (l.Left - reach > size * 1.3) return false;
                reach = Math.Max(reach, l.Right);
            }
            return right - reach <= size * after + 1;
        }

        foreach (VectorHLine line in Joined(lines))
        {
            var under = new List<SeenLetter>();
            var through = new List<SeenLetter>();
            foreach (SeenLetter l in Between(line.Y - largest * 0.5, line.Y + largest * 0.4 + 1))
            {
                double middle = (l.Left + l.Right) / 2;
                if (middle < line.X1 - 0.5 || middle > line.X2 + 0.5 || line.Thickness > l.Size * 0.16 + 0.4) continue;
                double below = l.Baseline - line.Y;
                if (below > -l.Size * 0.06 && below < l.Size * 0.36) under.Add(l);
                else if (below < -l.Size * 0.14 && below > -l.Size * 0.48) through.Add(l);
            }
            if (Hugs(under, line.X1, line.X2, 0.35, 0.6)) foreach (SeenLetter l in under) marks[l.Index] = marks.GetValueOrDefault(l.Index) with { Under = true };
            if (Hugs(through, line.X1, line.X2, 0.35, 0.6)) foreach (SeenLetter l in through) marks[l.Index] = marks.GetValueOrDefault(l.Index) with { Struck = true };
        }

        foreach (VectorFillRect fill in Joined(fills))
        {
            double high = fill.Top - fill.Bottom;
            List<SeenLetter> on = Between(fill.Bottom, fill.Top);
            on.RemoveAll(l => (l.Left + l.Right) / 2 < fill.Left || (l.Left + l.Right) / 2 > fill.Right || high < l.Size * 0.6 || high > l.Size * 1.75);
            if (Hugs(on, fill.Left, fill.Right, 0.15, 0.4))
                foreach (SeenLetter l in on) marks[l.Index] = marks.GetValueOrDefault(l.Index) with { Behind = new TextMarker(fill.FillHex, fill.Bottom, fill.Top) };
        }

        foreach (TextLink link in links)
            foreach (SeenLetter l in Between(link.Area.Bottom - 1, link.Area.Top + 1))
                if ((l.Left + l.Right) / 2 is double x && x >= link.Area.Left - 0.5 && x <= link.Area.Right + 0.5) marks[l.Index] = marks.GetValueOrDefault(l.Index) with { Url = link.Url };
        return marks;
    }

    /// <summary>
    /// Text that its surroundings cut off, with the part of the page it can be seen in: the cells of a printed spreadsheet, a long web page of which every sheet
    /// shows a piece.
    /// </summary>
    private static Dictionary<IntPtr, PdfRect> FindCutTextsLocked(IntPtr page)
    {
        var found = new Dictionary<IntPtr, PdfRect>();
        PdfRect whole = PdfiumNative.FPDF_GetPageBoundingBox(page, out var box) ? new PdfRect(box.Left, box.Top, box.Right, box.Bottom) : new PdfRect(-1e6, 1e6, 1e6, -1e6);
        void Look(IntPtr obj, PdfiumNative.FS_MATRIX at, PdfRect area, int depth)
        {
            int type = PdfiumNative.FPDFPageObj_GetType(obj);
            if (type != PdfiumNative.FPDF_PAGEOBJ_TEXT && type != PdfiumNative.FPDF_PAGEOBJ_FORM || depth > 6) return;
            area = VisibleAreaLocked(obj, at, area);
            if (type == PdfiumNative.FPDF_PAGEOBJ_FORM)
            {
                PdfiumNative.FS_MATRIX inside = PdfiumNative.FPDFPageObj_GetMatrix(obj, out var m) ? PdfiumNative.FS_MATRIX.Multiply(m, at) : at;
                for (int i = PdfiumNative.FPDFFormObj_CountObjects(obj) - 1; i >= 0; i--) Look(PdfiumNative.FPDFFormObj_GetObject(obj, i), inside, area, depth + 1);
                return;
            }
            if (!PdfiumNative.FPDFPageObj_GetBounds(obj, out float l, out float b, out float r, out float t)) return;
            (double x1, double y1) = at.Transform(l, b);
            (double x2, double y2) = at.Transform(r, t);
            if (Math.Min(x1, x2) < area.Left - 1 || Math.Max(x1, x2) > area.Right + 1 || Math.Min(y1, y2) < area.Bottom - 1 || Math.Max(y1, y2) > area.Top + 1) found[obj] = area;
        }
        for (int i = PdfiumNative.FPDFPage_CountObjects(page) - 1; i >= 0; i--) Look(PdfiumNative.FPDFPage_GetObject(page, i), PdfiumNative.FS_MATRIX.Identity, whole, 0);
        return found;
    }

    /// <summary>Links to web and mail addresses. Anything else a link can do stays out of an exported file.</summary>
    private List<TextLink> ReadWebLinksLocked(IntPtr page)
    {
        var found = new List<TextLink>();
        int at = 0;
        while (PdfiumNative.FPDFLink_Enumerate(page, ref at, out IntPtr link) && link != IntPtr.Zero)
        {
            IntPtr action = PdfiumNative.FPDFLink_GetAction(link);
            if (action == IntPtr.Zero || PdfiumNative.FPDFAction_GetType(action) != PdfiumNative.PDFACTION_URI || !PdfiumNative.FPDFLink_GetAnnotRect(link, out PdfiumNative.FS_RECTF r)) continue;
            uint need = PdfiumNative.FPDFAction_GetURIPath(_doc, action, null, 0);
            if (need is < 2 or > 16384) continue;
            var buffer = new byte[need];
            uint got = PdfiumNative.FPDFAction_GetURIPath(_doc, action, buffer, need);
            string url = System.Text.Encoding.UTF8.GetString(buffer, 0, (int)Math.Min(got, need)).TrimEnd('\0').Trim();
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri? address) && address.Scheme is "http" or "https" or "mailto")
                found.Add(new TextLink(new PdfRect(Math.Min(r.Left, r.Right), Math.Max(r.Top, r.Bottom), Math.Max(r.Left, r.Right), Math.Min(r.Top, r.Bottom)), address.AbsoluteUri));
        }
        return found;
    }

    /// <summary>Word shades a cell in pieces: a large area and thin strips at its edges. A strip of the same colour that touches the area is part of it, not a rule.</summary>
    private static void TakeStripsIntoAreas(List<VectorHLine> hLines, List<VectorVLine> vLines, List<VectorFillRect> fills)
    {
        if (fills.Count == 0 || hLines.Count + vLines.Count == 0) return;
        const double touch = 0.6;
        var byColour = fills.Select((f, i) => (f.FillHex, i)).GroupBy(f => f.FillHex).ToDictionary(g => g.Key, g => g.Select(f => f.i).ToArray());
        hLines.RemoveAll(h =>
        {
            if (!byColour.TryGetValue(h.ColorHex, out int[]? same)) return false;
            double low = h.Y - h.Thickness / 2, high = h.Y + h.Thickness / 2;
            foreach (int i in same)
            {
                VectorFillRect f = fills[i];
                if (h.X1 < f.Left - 3 || h.X2 > f.Right + 3 || low > f.Top + touch || high < f.Bottom - touch) continue;
                if (h.X2 - h.X1 > (f.Right - f.Left) * 0.9) fills[i] = f with { Bottom = Math.Min(f.Bottom, low), Top = Math.Max(f.Top, high) };
                return true;
            }
            return false;
        });
        vLines.RemoveAll(v =>
        {
            if (!byColour.TryGetValue(v.ColorHex, out int[]? same)) return false;
            double left = v.X - v.Thickness / 2, right = v.X + v.Thickness / 2;
            foreach (int i in same)
            {
                VectorFillRect f = fills[i];
                if (v.Y1 < f.Bottom - 3 || v.Y2 > f.Top + 3 || left > f.Right + touch || right < f.Left - touch) continue;
                if (v.Y2 - v.Y1 > (f.Top - f.Bottom) * 0.9) fills[i] = f with { Left = Math.Min(f.Left, left), Right = Math.Max(f.Right, right) };
                return true;
            }
            return false;
        });
    }

    /// <summary>Lines that go on where another ends count as one.</summary>
    private static List<VectorHLine> Joined(List<VectorHLine> lines)
    {
        var joined = new List<VectorHLine>();
        foreach (VectorHLine l in lines.OrderBy(l => Math.Round(l.Y, 1)).ThenBy(l => l.X1))
        {
            if (joined.Count > 0 && joined[^1] is var last && Math.Abs(last.Y - l.Y) < 0.25 && l.X1 - last.X2 < 0.8 && l.ColorHex == last.ColorHex) joined[^1] = last with { X2 = Math.Max(last.X2, l.X2), Thickness = Math.Max(last.Thickness, l.Thickness) };
            else joined.Add(l);
        }
        return joined;
    }

    /// <summary>Areas of one colour side by side count as one.</summary>
    private static List<VectorFillRect> Joined(List<VectorFillRect> fills)
    {
        var joined = new List<VectorFillRect>();
        foreach (VectorFillRect f in fills.OrderBy(f => Math.Round(f.Bottom)).ThenBy(f => f.Left))
        {
            if (joined.Count > 0 && joined[^1] is var last && Math.Abs(last.Bottom - f.Bottom) < 1 && Math.Abs(last.Top - f.Top) < 1 && f.Left - last.Right < 0.8 && f.FillHex == last.FillHex) joined[^1] = last with { Right = Math.Max(last.Right, f.Right) };
            else joined.Add(f);
        }
        return joined;
    }
}
