using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

/// <summary>Takes a picture out of a page as sharp as it is stored. PDFium's own call draws it with one dot per point, which leaves 72 dpi of a scan with 300.</summary>
internal static class PdfiumPicture
{
    private const double MostPixels = 30_000_000;

    /// <summary>A bitmap as the picture is seen on the page: turned, mirrored and with its see-through parts. The caller destroys it. Zero when it cannot be read.</summary>
    /// <param name="mostDpi">Sharper than this is not taken; 0 takes every pixel that is stored.</param>
    public static IntPtr DrawLocked(IntPtr doc, IntPtr page, IntPtr image, double mostDpi)
    {
        IntPtr drawn = IntPtr.Zero;
        if (PdfiumNative.FPDFPageObj_GetMatrix(image, out var m) && PdfiumNative.FPDFImageObj_GetImagePixelSize(image, out uint pw, out uint ph) && pw > 0 && ph > 0)
        {
            double wide = Math.Sqrt((double)m.A * m.A + (double)m.B * m.B), high = Math.Sqrt((double)m.C * m.C + (double)m.D * m.D);
            if (wide > 0 && high > 0)
            {
                double sx = pw / wide, sy = ph / high;
                if (mostDpi > 0) sx = sy = Math.Clamp(Math.Max(sx, sy), 1, mostDpi / 72);
                double pixels = wide * sx * high * sy;
                if (pixels > MostPixels) { double less = Math.Sqrt(MostPixels / pixels); sx *= less; sy *= less; }
                // The page is only in memory and is closed without being written; the place is put back all the same
                if (PdfiumNative.FPDFImageObj_SetMatrix(image, m.A * sx, m.B * sx, m.C * sy, m.D * sy, m.E, m.F))
                {
                    drawn = PdfiumNative.FPDFImageObj_GetRenderedBitmap(doc, page, image);
                    PdfiumNative.FPDFImageObj_SetMatrix(image, m.A, m.B, m.C, m.D, m.E, m.F);
                }
            }
        }
        if (drawn == IntPtr.Zero) drawn = PdfiumNative.FPDFImageObj_GetRenderedBitmap(doc, page, image);
        return drawn != IntPtr.Zero ? drawn : PdfiumNative.FPDFImageObj_GetBitmap(image);
    }

    /// <summary>The photo exactly as it is stored, when it can be used as it is: a plain JPEG that stands upright. Null otherwise.</summary>
    public static byte[]? StoredJpegLocked(IntPtr image)
    {
        if (!PdfiumNative.FPDFPageObj_GetMatrix(image, out var m) || m.A <= 0 || m.D <= 0 || Math.Abs(m.B) > 0.01 * m.A || Math.Abs(m.C) > 0.01 * m.D) return null;
        uint size = PdfiumNative.FPDFImageObj_GetImageDataRaw(image, null, 0);
        if (size is < 100 or > 100_000_000) return null;
        byte[] raw = new byte[size];
        if (PdfiumNative.FPDFImageObj_GetImageDataRaw(image, raw, size) != size || !IsJpeg(raw)) return null;
        // Four inks are stored in ways that other programs read as a negative
        return ColoursOf(raw) is 1 or 3 ? raw : null;
    }

    public static bool IsJpeg(byte[] file) => file.Length > 3 && file[0] == 0xFF && file[1] == 0xD8 && file[2] == 0xFF;

    private static int ColoursOf(byte[] jpeg)
    {
        for (int i = 2; i + 9 < jpeg.Length && jpeg[i] == 0xFF;)
        {
            int mark = jpeg[i + 1];
            if (mark == 0xFF) { i++; continue; }
            if (mark is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC)) return jpeg[i + 9];
            i += 2 + (jpeg[i + 2] << 8 | jpeg[i + 3]);
        }
        return 0;
    }

    /// <summary>The stored photo if it shows the same as <paramref name="seen"/>; else PNG, or JPEG where PNG would be several times larger and nobody could see the difference.</summary>
    public static byte[] Encode(BitmapSource seen, byte[]? stored)
    {
        bool solid = IsSolid(seen);
        if (stored is not null && solid && LooksLike(seen, stored)) return stored;
        byte[] png = Save(new PngBitmapEncoder(), seen);
        if (!solid || png.Length < 200_000) return png;
        byte[] jpeg = Save(new JpegBitmapEncoder { QualityLevel = 92 }, new FormatConvertedBitmap(seen, PixelFormats.Bgr24, null, 0));
        return jpeg.Length * 2 < png.Length ? jpeg : png;
    }

    private static byte[] Save(BitmapEncoder how, BitmapSource what)
    {
        how.Frames.Add(BitmapFrame.Create(what));
        using var ms = new MemoryStream();
        how.Save(ms);
        return ms.ToArray();
    }

    /// <summary>Nothing shows through.</summary>
    private static bool IsSolid(BitmapSource b)
    {
        if (b.Format != PixelFormats.Bgra32) return true;
        int stride = b.PixelWidth * 4;
        byte[] row = new byte[stride];
        for (int y = 0; y < b.PixelHeight; y++)
        {
            b.CopyPixels(new System.Windows.Int32Rect(0, y, b.PixelWidth, 1), row, stride, 0);
            for (int x = 3; x < stride; x += 4) if (row[x] != 255) return false;
        }
        return true;
    }

    /// <summary>A PDF can recolour a stored photo (a mask, reversed or other colours), so a small copy of both is compared.</summary>
    private static bool LooksLike(BitmapSource seen, byte[] stored)
    {
        const int Side = 24;
        static byte[] Small(BitmapSource b)
        {
            var c = new FormatConvertedBitmap(new TransformedBitmap(b, new ScaleTransform((double)Side / b.PixelWidth, (double)Side / b.PixelHeight)), PixelFormats.Bgr24, null, 0);
            byte[] px = new byte[(Side + 1) * 3 * (Side + 1)];
            c.CopyPixels(new System.Windows.Int32Rect(0, 0, Math.Min(Side, c.PixelWidth), Math.Min(Side, c.PixelHeight)), px, Side * 3, 0);
            return px;
        }
        try
        {
            using var ms = new MemoryStream(stored);
            byte[] a = Small(seen), b = Small(BitmapFrame.Create(ms, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad));
            return a.Zip(b, (x, y) => Math.Abs(x - y)).Average() < 6;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or IOException or OverflowException) { /* a picture Windows cannot read does not count as the same, so what the page shows is used */ return false; }
    }
}
