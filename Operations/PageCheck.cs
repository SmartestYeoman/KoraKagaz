using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

/// <summary>Whether a change to one place of a page left the rest of the page as it was. Asked before a changed page is shown to the user.</summary>
internal static class PageCheck
{
    /// <summary>Compares two versions of a page outside the changed places. The change itself may reach a little further than its box.</summary>
    /// <param name="places">In page coordinates.</param>
    /// <param name="found">For the log: how much differs. Nothing from the document.</param>
    public static bool Same(byte[] before, byte[] after, string? password, int page, IReadOnlyList<PdfRect> places, double fontSize, out string found)
    {
        found = "";
        if (ReferenceEquals(before, after)) return true;
        using var a = PdfEngine.OpenBytes(before, "before.pdf", "before.pdf", password);
        using var b = PdfEngine.OpenBytes(after, "after.pdf", "after.pdf", password);
        if (a.PageCount != b.PageCount) { found = "another number of pages"; return false; }
        byte[] x = Shot(a, page, out int w, out int h), y = Shot(b, page, out int w2, out int h2);
        if (w != w2 || h != h2) { found = "another page size"; return false; }
        double z = w / a.PageSizes[page].WidthPt, room = Math.Clamp(fontSize * 0.5, 3, 12);
        var skip = new bool[w * h];
        foreach (PdfRect p in places)
        {
            Rect at = a.PdfToSeen(page, p);
            at.Inflate(room, room);
            for (int row = Math.Max(0, (int)(at.Top * z)); row < Math.Min(h, at.Bottom * z + 1); row++)
                for (int col = Math.Max(0, (int)(at.Left * z)); col < Math.Min(w, at.Right * z + 1); col++) skip[row * w + col] = true;
        }
        int ink = 0, differs = 0;
        for (int i = 0, k = 0; k < skip.Length; i += 4, k++)
        {
            if (skip[k]) continue;
            if (Math.Min(x[i], Math.Min(x[i + 1], x[i + 2])) < 225) ink++;
            if (Math.Max(Math.Abs(x[i] - y[i]), Math.Max(Math.Abs(x[i + 1] - y[i + 1]), Math.Abs(x[i + 2] - y[i + 2]))) > 56) differs++;
        }
        found = $"{differs} of {ink} points";
        return differs <= Math.Max(25, ink * 0.002);
    }

    public static InvalidOperationException Refused(string area, int page, string found)
    {
        AppLogger.Warn(area, $"A change on page {page + 1} was not applied, because it would have altered the rest of the page", found);
        return new InvalidOperationException("This change would also alter other parts of the page, so nothing was changed.");
    }

    private static byte[] Shot(PdfEngine e, int page, out int w, out int h)
    {
        PdfPageSize s = e.PageSizes[page];
        double z = Math.Min(96.0 / 72, 1800 / Math.Max(s.WidthPt, s.HeightPt));
        (w, h) = (Math.Max(16, (int)(s.WidthPt * z)), Math.Max(16, (int)(s.HeightPt * z)));
        var bmp = new FormatConvertedBitmap(e.RenderPage(page, w, h, rotationSteps: 0, dpi: 96, forPrint: true, lcdText: false), PixelFormats.Bgr32, null, 0);
        var px = new byte[w * 4 * h];
        bmp.CopyPixels(px, w * 4, 0);
        return px;
    }
}
