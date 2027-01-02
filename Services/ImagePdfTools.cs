using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

public enum ImagePdfPageMode { A4Fit, LetterFit, OriginalImageSize }

public static class ImagePdfService
{
    public static byte[] CreatePdfFromImageFiles(IReadOnlyList<string> imagePaths, ImagePdfPageMode mode = ImagePdfPageMode.A4Fit, double marginPt = 24.0, CancellationToken ct = default)
    {
        var bytesList = new List<byte[]>();
        foreach (string p in imagePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(p)) bytesList.Add(File.ReadAllBytes(p));
        }
        return CreatePdfFromImageBytes(bytesList, mode, marginPt, ct);
    }

    public static byte[] CreatePdfFromImageBytes(IReadOnlyList<byte[]> imageByteList, ImagePdfPageMode mode = ImagePdfPageMode.A4Fit, double marginPt = 24.0, CancellationToken ct = default)
    {
        if (imageByteList.Count == 0)
            throw new InvalidOperationException("No images provided.");

        using var doc = new PdfDocument();
        doc.Options.CompressContentStreams = true;
        doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
        doc.Options.Layout = PdfWriterLayout.Compact;
        doc.Info.Creator = $"KoraKagaz v{AppUpdaterService.CurrentVersion}";

        foreach (byte[] raw in imageByteList)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (encodedBytes, imgWpt, imgHpt) in DecodeImageFramesForPdf(raw))
            {
                ct.ThrowIfCancellationRequested();
                using var imgMs = new MemoryStream(encodedBytes, writable: false);
                using XImage ximg = XImage.FromStream(imgMs);

                PdfPage page = doc.AddPage();
                if (mode == ImagePdfPageMode.OriginalImageSize)
                {
                    page.Width = XUnit.FromPoint(imgWpt);
                    page.Height = XUnit.FromPoint(imgHpt);
                    using XGraphics gfx = XGraphics.FromPdfPage(page);
                    gfx.DrawImage(ximg, 0, 0, imgWpt, imgHpt);
                }
                else
                {
                    bool landscape = imgWpt > imgHpt * 1.15;
                    double pw = mode == ImagePdfPageMode.LetterFit ? 612.0 : 595.28;
                    double ph = mode == ImagePdfPageMode.LetterFit ? 792.0 : 841.89;
                    if (landscape) (pw, ph) = (ph, pw);

                    page.Width = XUnit.FromPoint(pw);
                    page.Height = XUnit.FromPoint(ph);
                    double m = Math.Clamp(marginPt, 0.0, 144.0);
                    double availW = Math.Max(36.0, pw - m * 2.0);
                    double availH = Math.Max(36.0, ph - m * 2.0);
                    double scale = Math.Min(availW / imgWpt, availH / imgHpt);
                    double drawW = imgWpt * scale;
                    double drawH = imgHpt * scale;
                    double ox = (pw - drawW) * 0.5;
                    double oy = (ph - drawH) * 0.5;

                    using XGraphics gfx = XGraphics.FromPdfPage(page);
                    gfx.DrawImage(ximg, ox, oy, drawW, drawH);
                }
            }
        }

        using var outMs = new MemoryStream();
        doc.Save(outMs, false);
        return outMs.ToArray();
    }

    public static async Task<List<string>> ExportPagesToImagesAsync(
        byte[] pdfBytes,
        string? password,
        IReadOnlyList<int> pageIndices,
        string outputFolder,
        string baseName,
        int dpi = 200,
        bool asJpeg = false,
        int jpegQuality = 90,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await Threads.OffTheWindow();
        if (pdfBytes is null || pdfBytes.Length == 0 || pageIndices.Count == 0) return [];
        Directory.CreateDirectory(outputFolder);
        int clampedDpi = Math.Clamp(dpi, 72, 600);
        var exported = new List<string>();

        using var eng = PdfEngine.OpenBytes(pdfBytes, "img_exp.pdf", "img_exp.pdf", password);
        string safeBase = string.IsNullOrWhiteSpace(baseName) ? "page" : baseName.Trim();
        foreach (char bad in Path.GetInvalidFileNameChars()) safeBase = safeBase.Replace(bad, '_');

        string[] outPaths = SafeFile.FreePaths(outputFolder, [.. pageIndices.Select(p => $"{safeBase}_p{p + 1:D3}{(asJpeg ? ".jpg" : ".png")}")]);

        for (int i = 0; i < pageIndices.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            int p = pageIndices[i];
            if (p < 0 || p >= eng.PageCount) continue;
            progress?.Report($"Exporting page {p + 1} ({i + 1}/{pageIndices.Count}) at {clampedDpi} DPI...");

            PdfPageSize sz = eng.PageSizes[p];
            (int pxW, int pxH) = PdfOperations.ComputeUniformPixelSize(sz.WidthPt, sz.HeightPt, clampedDpi, minPx: 32, maxPx: 8000);

            string outPath = outPaths[i];

            await Task.Run(() =>
            {
                BitmapSource bmp = eng.RenderPage(p, pxW, pxH, rotationSteps: 0, dpi: clampedDpi, forPrint: true, lcdText: false);
                BitmapEncoder enc = asJpeg
                    ? new JpegBitmapEncoder { QualityLevel = Math.Clamp(jpegQuality, 60, 100) }
                    : new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                SafeFile.WriteViaTemp(outPath, tmpImg =>
                {
                    using var fs = new FileStream(tmpImg, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough);
                    enc.Save(fs);
                    fs.Flush(flushToDisk: true);
                });
            }, ct).ConfigureAwait(false);

            exported.Add(outPath);
        }

        AppLogger.Action("Convert", $"Exported {exported.Count} PDF page(s) as {(asJpeg ? "JPG" : "PNG")} @ {clampedDpi} DPI -> '{outputFolder}'");
        return exported;
    }

    // As large as the picture says it is: 2480 dots at 300 to the inch are an A4 sheet, not 65 cm
    private static (double Width, double Height) SizeOnPaper(BitmapFrame frame, bool onItsSide)
    {
        static double Dpi(double said) => said is >= 50 and <= 4800 ? said : 96;
        double w = frame.PixelWidth * 72.0 / Dpi(frame.DpiX), h = frame.PixelHeight * 72.0 / Dpi(frame.DpiY);
        if (onItsSide) (w, h) = (h, w);
        double fit = Math.Min(1, 14400 / Math.Max(w, h)); // no PDF page may be larger
        return (Math.Max(36, w * fit), Math.Max(36, h * fit));
    }

    private static List<(byte[] EncodedBytes, double WidthPt, double HeightPt)> DecodeImageFramesForPdf(byte[] raw)
    {
        var results = new List<(byte[], double, double)>();
        bool isRawJpeg = raw.Length >= 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF;

        using var ms = new MemoryStream(raw, writable: false);
        BitmapDecoder decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        int frameCount = Math.Max(1, decoder.Frames.Count);

        for (int fi = 0; fi < frameCount; fi++)
        {
            BitmapFrame frame = decoder.Frames[fi];
            ushort orient = ReadExifOrientation(frame);
            BitmapSource oriented = ApplyExifOrientation(frame, orient);
            var (wide, high) = SizeOnPaper(frame, orient >= 5);

            if (isRawJpeg && frameCount == 1 && orient <= 1 && frame.Format != PixelFormats.Cmyk32)
            {
                results.Add((raw, wide, high));
                continue;
            }

            using var outMs = new MemoryStream();
            if (isRawJpeg && frame.Format != PixelFormats.Cmyk32)
            {
                var jpgEnc = new JpegBitmapEncoder { QualityLevel = 92 };
                jpgEnc.Frames.Add(BitmapFrame.Create(oriented));
                jpgEnc.Save(outMs);
            }
            else
            {
                BitmapSource pngSrc = oriented;
                PixelFormat fmt = oriented.Format;
                if (fmt != PixelFormats.Bgra32 && fmt != PixelFormats.Pbgra32 &&
                    fmt != PixelFormats.Bgr32 && fmt != PixelFormats.Bgr24 &&
                    fmt != PixelFormats.Rgb24 && fmt != PixelFormats.Gray8 &&
                    fmt != PixelFormats.BlackWhite && fmt != PixelFormats.Indexed8)
                {
                    var converted = new FormatConvertedBitmap(oriented, PixelFormats.Bgra32, null, 0);
                    converted.Freeze();
                    pngSrc = converted;
                }
                var pngEnc = new PngBitmapEncoder();
                pngEnc.Frames.Add(BitmapFrame.Create(pngSrc));
                pngEnc.Save(outMs);
            }
            results.Add((outMs.ToArray(), wide, high));
        }

        return results;
    }

    /// <summary>A photo as it is meant to be seen: phones store it lying down, with a mark that says how to turn it.</summary>
    internal static BitmapSource Upright(BitmapFrame frame) => ApplyExifOrientation(frame, ReadExifOrientation(frame));

    /// <summary>The first picture of a file, standing upright.</summary>
    internal static BitmapSource Upright(byte[] file)
    {
        using var ms = new MemoryStream(file, writable: false);
        BitmapSource seen = Upright(BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0]);
        if (!seen.IsFrozen && seen.CanFreeze) seen.Freeze();
        return seen;
    }

    private static ushort ReadExifOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata meta)
            {
                object? val = meta.ContainsQuery("/app1/ifd/{ushort=274}")
                    ? meta.GetQuery("/app1/ifd/{ushort=274}")
                    : (meta.ContainsQuery("/ifd/{ushort=274}") ? meta.GetQuery("/ifd/{ushort=274}") : null);
                if (val is ushort u) return u;
                if (val is short s && s > 0) return (ushort)s;
            }
        }
        catch { /* Metadata absent or non-EXIF format */ }
        return 1;
    }

    private static BitmapSource ApplyExifOrientation(BitmapSource src, ushort orientation)
    {
        Transform? tx = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => new TransformGroup { Children = [new RotateTransform(90), new ScaleTransform(-1, 1)] },
            6 => new RotateTransform(90),
            7 => new TransformGroup { Children = [new RotateTransform(270), new ScaleTransform(-1, 1)] },
            8 => new RotateTransform(270),
            _ => null
        };
        if (tx is null) return src;
        var tb = new TransformedBitmap(src, tx);
        tb.Freeze();
        return tb;
    }
}
