using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

/// <summary>A page or one of its pictures, ready for an AI. <see cref="Data"/> is null when it must not be sent; <see cref="Note"/> says why.</summary>
internal sealed record AiPictureResult(byte[]? Data, string MimeType, int Width, int Height, int CoveredPlaces, string Note)
{
    /// <summary>What a picture of this size costs, by the rule of thumb the large providers publish.</summary>
    public int EstimatedTokens => Width * Height / 750;
}

/// <summary>
/// Makes a picture of a page for an AI. Everything private is painted over in the pixels, then the painted picture is read again,
/// by turns with two different OCR engines, until neither finds anything private. If it never gets there, the picture is not sent.
/// It cannot recognise faces, signatures or handwriting, which is why the permission is off by default and says so.
/// </summary>
internal static class AiPicture
{
    private const int ReadingEdge = 2400, SendingEdge = 1568, MaxRounds = 8;
    private const string Unsure = "[?]", SecondReader = "en-US"; // Windows; fast, and Tesseract steps in where it is missing

    public static async Task<AiPictureResult> MakeAsync(PdfEngine engine, AiFirewallSnapshot known, int pageIndex, int? picture, CancellationToken ct)
    {
        PdfPageSize size = engine.PageSizes[pageIndex];
        double zoom = ReadingEdge / Math.Max(size.WidthPt, size.HeightPt);
        int w = Math.Max(8, (int)(size.WidthPt * zoom)), h = Math.Max(8, (int)(size.HeightPt * zoom));
        PageCoordMap map = engine.GetPageCoordMap(pageIndex, w, h, 0);
        Rect cut = new(0, 0, w, h);
        if (picture is int wanted)
        {
            List<PageEmbeddedImage> pictures = engine.GetPageEmbeddedImages(pageIndex);
            if (wanted < 1 || wanted > pictures.Count) return Refused($"Page {pageIndex + 1} has {Words.N(pictures.Count, "picture")}.");
            PageEmbeddedImage p = pictures[wanted - 1];
            cut = Rect.Intersect(cut, map.PdfRectToDip(new PdfRect(p.Left, p.Top, p.Right, p.Bottom)));
            if (cut.IsEmpty || cut.Width < 8 || cut.Height < 8) return Refused("This picture lies outside the page.");
        }

        BitmapSource shot = await Task.Run(() => engine.RenderPage(pageIndex, w, h, dpi: 72 * zoom, forPrint: true, lcdText: false), ct).ConfigureAwait(false);
        var covered = new List<(Rect Place, string Token)>();
        double textHeight = 0;

        if (known.IsRedacted)
        {
            // What the PDF itself knows: exact places of known values, also where the letters are too small or too pale to read.
            foreach (var (token, original) in known.PlaceholderToOriginal)
                if (original.Length >= 4)
                    covered.AddRange(engine.SearchAdvanced(original, matchCase: false, wholeWord: true, ct: ct).Where(m => m.PageIndex == pageIndex)
                        .SelectMany(m => m.Rects).Select(r => (map.PdfRectToDip(r), token)));
            covered.AddRange(PdfRedaction.DetectQrCodeRects(shot, size.WidthPt, size.HeightPt, map).Select(r => (map.PdfRectToDip(r), "[QR]")));
        }

        bool second = false; // which engine reads
        int clean = 0;
        for (int round = 1; ; round++)
        {
            BitmapSource painted = Paint(shot, covered, labels: false);
            OcrPageResult read = await PdfOcrService.RecognizeBitmapAsync(painted, pageIndex, second ? SecondReader : null, ct).ConfigureAwait(false);
            if (textHeight == 0 && read.Words.Count > 0)
            {
                List<double> heights = [.. read.Words.Where(x => cut.Contains(new Point(x.X + x.Width / 2, x.Y + x.Height / 2))).Select(x => Math.Min(x.Width, x.Height)).Order()];
                if (heights.Count > 0) textHeight = heights[heights.Count / 10];
            }
            if (!known.IsRedacted) break;
            double sx = (double)w / read.ImageWidth, sy = (double)h / read.ImageHeight;
            List<(Rect, string)> found = [.. PrivateWords(read.Words, known)
                .Select(f => (new Rect(f.Word.X * sx, f.Word.Y * sy, f.Word.Width * sx, f.Word.Height * sy), f.Token))];
            covered.AddRange(found);
            // Scraps beside a black bar cannot be read with certainty again and again; they are covered, but do not keep us going.
            clean = found.All(f => f.Item2 == Unsure) ? clean + 1 : 0;
            if (clean == 2) break;
            second = !second;
            if (round == MaxRounds) return Refused("Private text was still readable after covering it, so the picture was not sent. The page text is available with read_pages.");
        }

        // As small as the smallest text allows: 14 pixels per line of text can still be read, more only costs tokens.
        double scale = Math.Min(1, SendingEdge / Math.Max(cut.Width, cut.Height));
        if (textHeight > 0) scale = Math.Min(scale, 14 / textHeight);
        scale = Math.Max(scale, Math.Min(1, 200 / Math.Max(cut.Width, cut.Height)));
        BitmapSource final = new CroppedBitmap(Paint(shot, covered, labels: true), new Int32Rect((int)cut.X, (int)cut.Y, Math.Max(1, (int)Math.Min(cut.Width, w - (int)cut.X)), Math.Max(1, (int)Math.Min(cut.Height, h - (int)cut.Y))));
        final = new TransformedBitmap(final, new ScaleTransform(scale, scale));
        final.Freeze();
        (byte[] data, string mime) = Encode(final);
        int places = covered.Count(c => c.Place.IntersectsWith(cut));
        return new AiPictureResult(data, mime, final.PixelWidth, final.PixelHeight, places,
            $"Page {pageIndex + 1}{(picture is null ? "" : $", picture {picture}")}: {final.PixelWidth} x {final.PixelHeight} pixels{(places > 0 ? $", {Words.N(places, "private place")} covered" : "")}.");
    }

    private static AiPictureResult Refused(string why) => new(null, "", 0, 0, 0, why);

    /// <summary>
    /// Words to cover. Stricter than for text, because a misread letter must not let a number through: long codes and words that
    /// could not be read with certainty are covered as well.
    /// </summary>
    internal static List<(OcrWordBox Word, string Token)> PrivateWords(IReadOnlyList<OcrWordBox> words, AiFirewallSnapshot known)
    {
        var text = new System.Text.StringBuilder();
        var starts = new int[words.Count];
        for (int i = 0; i < words.Count; i++)
        {
            if (i > 0) text.Append(Math.Abs(words[i].Y - words[i - 1].Y) > words[i].Height * 0.7 ? '\n' : ' ');
            starts[i] = text.Length;
            text.Append(words[i].Text);
        }
        List<(int Start, int Length, string Token)> spans = known.FindPrivate(text.ToString());
        var found = new List<(OcrWordBox, string)>();
        for (int i = 0; i < words.Count; i++)
        {
            string word = words[i].Text;
            var hit = spans.FirstOrDefault(s => s.Start < starts[i] + word.Length && starts[i] < s.Start + s.Length);
            if (hit.Token is not null) found.Add((words[i], hit.Token));
            else if (IsLongCode(word)) found.Add((words[i], "[CODE]"));
            else if (words[i].Confidence < 0.5 && word.Any(char.IsLetterOrDigit)) found.Add((words[i], Unsure));
        }
        return found;
    }

    /// <summary>Eight or more letters and digits with at least four digits, such as an account number. Amounts and dates are not codes.</summary>
    internal static bool IsLongCode(string word)
    {
        string w = word.Trim('.', ',', ':', ';', '(', ')');
        if (w.Contains('.') || w.Contains(',')) return false;
        if (System.Text.RegularExpressions.Regex.IsMatch(w, @"^\d{1,2}[-/]([A-Za-z]{3,9}|\d{1,2})[-/]\d{2,4}$")) return false;
        return w.Count(char.IsLetterOrDigit) >= 8 && w.Count(char.IsDigit) >= 4;
    }

    private static BitmapSource Paint(BitmapSource shot, List<(Rect Place, string Token)> covered, bool labels)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            var all = new Rect(0, 0, shot.PixelWidth, shot.PixelHeight);
            dc.DrawImage(shot, all);
            dc.PushClip(new RectangleGeometry(all));
            foreach (var (place, token) in covered)
            {
                Rect box = place;
                box.Inflate(Math.Max(3, place.Height * 0.15), Math.Max(3, place.Height * 0.15));
                dc.DrawRectangle(Brushes.Black, null, box);
                if (!labels) continue;
                var label = new FormattedText(token, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), Math.Max(8, box.Height * 0.62), Brushes.White, 1.0);
                if (label.Width < box.Width) dc.DrawText(label, new Point(box.X + (box.Width - label.Width) / 2, box.Y + (box.Height - label.Height) / 2));
            }
        }
        var target = new RenderTargetBitmap(shot.PixelWidth, shot.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }

    /// <summary>The smaller of PNG and JPEG. Written from the pixels, so nothing of the original file comes along (camera, place, author).</summary>
    private static (byte[] Data, string Mime) Encode(BitmapSource picture)
    {
        byte[] Write(BitmapEncoder encoder)
        {
            encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(picture, PixelFormats.Bgr24, null, 0)));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        byte[] png = Write(new PngBitmapEncoder()), jpg = Write(new JpegBitmapEncoder { QualityLevel = 82 });
        return png.Length <= jpg.Length * 1.3 ? (png, "image/png") : (jpg, "image/jpeg");
    }
}
