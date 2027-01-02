using System.Windows;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

public static partial class PdfConverterService
{
    /// <summary>
    /// Opens the document for an export. Pages whose text mostly lies on its side or upside down are turned until it reads upright;
    /// otherwise every letter would count as a line of its own. The turned copy lives in memory only.
    /// </summary>
    private static PdfEngine OpenForReading(byte[] pdfBytes, string name, string? password, IReadOnlyList<int> pages)
    {
        byte[] upright = PdfOperations.TurnTextUpright(pdfBytes, password, pages);
        var places = new List<(int Page, PdfRect Area)>();
        PdfEngine engine = PdfEngine.OpenBytes(WithFieldTexts(upright, password, pages, places), name, name, password);
        if (places.Count == 0) return engine;
        // A signature stamp often covers a table. Its words must not get into the cells, so it is kept as a picture on top.
        try
        {
            using var whole = PdfEngine.OpenBytes(WithFieldTexts(upright, password, pages, null), name, name, password);
            var seals = new List<(int, PageEmbeddedImage, string)>();
            foreach (var group in places.GroupBy(p => p.Page))
            {
                PdfPageSize size = whole.PageSizes[group.Key];
                double k = Math.Min(300.0 / 72, 4200 / Math.Max(size.WidthPt, size.HeightPt));
                int w = Math.Max(8, (int)(size.WidthPt * k)), h = Math.Max(8, (int)(size.HeightPt * k));
                PageCoordMap map = whole.GetPageCoordMap(group.Key, w, h, 0);
                if (!map.IsValid) continue;
                BitmapSource page = whole.RenderPage(group.Key, w, h, rotationSteps: 0, dpi: 72 * k, forPrint: true, lcdText: false);
                var printed = engine.GetStyledTextRuns(group.Key).Select(s => (s.Text, Math.Round(s.Left), Math.Round(s.Bottom))).ToHashSet();
                List<StyledTextSpan> added = [.. whole.GetStyledTextRuns(group.Key).Where(s => !printed.Contains((s.Text, Math.Round(s.Left), Math.Round(s.Bottom))))];
                foreach (var (_, area) in group)
                {
                    Rect cut = Rect.Intersect(map.PdfRectToDip(area), new Rect(0, 0, w, h));
                    if (cut.IsEmpty || cut.Width < 4 || cut.Height < 4) continue;
                    int x = (int)cut.X, y = (int)cut.Y, wide = Math.Min(w - x, (int)Math.Ceiling(cut.Width)), high = Math.Min(h - y, (int)Math.Ceiling(cut.Height));
                    var look = new PageEmbeddedImage(x / k, (x + wide) / k, size.HeightPt - (y + high) / k, size.HeightPt - y / k, wide, high, PdfiumPicture.Encode(new CroppedBitmap(page, new Int32Rect(x, y, wide, high)), null)) { OnTop = true };
                    string text = string.Join(" ", GroupSpansIntoVisualLines([.. added.Where(s => (s.Left + s.Right) / 2 is var mx && (s.Bottom + s.Top) / 2 is var my && mx > area.Left && mx < area.Right && my > area.Bottom && my < area.Top)]).Select(l => l.PlainText));
                    seals.Add((group.Key, look, text));
                }
            }
            engine.Seals = seals;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) 
        {
            AppLogger.Warn("Convert", "The signature stamp could not be added to the export", ex.Message);
            LeftOut.Say("The stamp of a digital signature could not be read. It is not in the exported file.");
        }
        return engine;
    }
}
