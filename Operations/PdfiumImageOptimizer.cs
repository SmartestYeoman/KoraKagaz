using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

/// <summary>
/// Placed-DPI-aware in-place embedded image optimizer powered by PDFium + QPDF.
/// Decodes all PDF color spaces (/ICCBased, /Indexed, CMYK, /JPXDecode, /FlateDecode, /DCTDecode),
/// computes each image's actual placed DPI on the page, skips genuinely transparent images/masks,
/// auto-detects monochrome/grayscale scans for extra savings, downsamples & re-encodes off the
/// PDFium lock (zero UI starvation), injects via FPDFImageObj_LoadJpegFileInline, and finishes
/// with QPDF Object Stream + XRef Stream compaction.
/// Vector text, tables, bookmarks, links, annotations, and AcroForms remain 100% untouched.
/// </summary>
internal static class PdfiumImageOptimizer
{
    private sealed record ExtractedImageJob(
        int PageIndex,
        IntPtr ImageObj,
        int OrigWidth,
        int OrigHeight,
        uint OrigRawBytes,
        double PlacedWidthPt,
        double PlacedHeightPt,
        int BitmapFormat,
        int Stride,
        byte[] Pixels);

    private sealed record EncodedImageResult(
        IntPtr ImageObj,
        byte[] JpegBytes);

    public sealed record OptimizationStats(
        byte[] Bytes,
        int ImagesInspected,
        int ImagesOptimized,
        int GrayscaleConverted);

    public static OptimizationStats? TryOptimizeImagesInPlace(
        byte[] pdfBytes,
        string? password,
        int targetDpi,
        int jpegQuality,
        CancellationToken ct = default,
        IProgress<string>? progress = null)
    {
        if (pdfBytes is null || pdfBytes.Length < 64) return null;

        var sw = Stopwatch.StartNew();
        int dpi = Math.Clamp(targetDpi, 72, 600);
        int quality = Math.Clamp(jpegQuality, 35, 95);

        SafeHGlobalBuffer? docMem = null;
        IntPtr doc = IntPtr.Zero;
        int pageCount = 0;

        try
        {
            docMem = SafeHGlobalBuffer.FromBytes(pdfBytes);
            lock (PdfiumNative.SyncRoot)
            {
                doc = PdfiumNative.FPDF_LoadMemDocument(docMem.Pointer, pdfBytes.Length, password);
                if (doc == IntPtr.Zero) return null;
                pageCount = PdfiumNative.FPDF_GetPageCount(doc);
            }

            if (pageCount <= 0) return null;

            int totalInspected = 0;
            int totalOptimized = 0;
            int totalGrayscale = 0;
            bool modifiedAny = false;
            // Tracks JPEGs already injected in this pass (length -> SHA-256 -> bytes) so pages sharing
            // the same PDF /XObject also detach from the old bloated stream without redundant re-encoding.
            var injectedByLen = new Dictionary<uint, Dictionary<string, byte[]>>();

            for (int p = 0; p < pageCount; p++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"Optimizing embedded images ({p + 1}/{pageCount})...");

                IntPtr page = IntPtr.Zero;
                var jobs = new List<ExtractedImageJob>();
                var sharedRebind = new List<EncodedImageResult>();

                try
                {
                    // Phase A (brief PDFium lock): inspect page images & copy pixels to managed memory
                    lock (PdfiumNative.SyncRoot)
                    {
                        page = PdfiumNative.FPDF_LoadPage(doc, p);
                        if (page == IntPtr.Zero) continue;

                        double pageW = Math.Max(72.0, PdfiumNative.FPDF_GetPageWidth(page));
                        double pageH = Math.Max(72.0, PdfiumNative.FPDF_GetPageHeight(page));
                        int objCount = PdfiumNative.FPDFPage_CountObjects(page);
                        for (int i = 0; i < objCount; i++)
                        {
                            IntPtr obj = PdfiumNative.FPDFPage_GetObject(page, i);
                            CollectImageJobsLocked(obj, p, pageW, pageH, depth: 0, jobs, sharedRebind, injectedByLen, ref totalInspected);
                        }
                    }

                    if (jobs.Count == 0 && sharedRebind.Count == 0) continue;

                    // Phase B (NO PDFium lock): downsample, alpha-check, grayscale-detect, and JPEG encode
                    var ready = new List<EncodedImageResult>(jobs.Count + sharedRebind.Count);
                    ready.AddRange(sharedRebind);
                    foreach (ExtractedImageJob job in jobs)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (TryReencodeJob(job, dpi, quality, out byte[]? jpegBytes, out bool isGray) && jpegBytes is not null)
                        {
                            ready.Add(new EncodedImageResult(job.ImageObj, jpegBytes));
                            if (isGray) totalGrayscale++;
                            uint jLen = (uint)jpegBytes.Length;
                            if (!injectedByLen.TryGetValue(jLen, out var byHash))
                                injectedByLen[jLen] = byHash = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                            byHash[Convert.ToHexString(SHA256.HashData(jpegBytes))] = jpegBytes;
                        }
                    }

                    if (ready.Count == 0) continue;

                    // Phase C (brief PDFium lock): inject compressed JPEGs back into the exact image objects
                    lock (PdfiumNative.SyncRoot)
                    {
                        IntPtr[] pageArr = [page];
                        bool pageModified = false;
                        foreach (EncodedImageResult item in ready)
                        {
                            if (InjectJpegInlineLocked(pageArr, item.ImageObj, item.JpegBytes))
                            {
                                totalOptimized++;
                                pageModified = true;
                                modifiedAny = true;
                            }
                        }
                        if (pageModified)
                            PdfiumNative.FPDFPage_GenerateContent(page);
                    }
                }
                finally
                {
                    if (page != IntPtr.Zero)
                    {
                        lock (PdfiumNative.SyncRoot)
                        {
                            PdfiumNative.FPDF_ClosePage(page);
                        }
                    }
                }
            }

            if (!modifiedAny)
                return new OptimizationStats(pdfBytes, totalInspected, 0, 0);

            byte[] saved;
            lock (PdfiumNative.SyncRoot)
            {
                saved = QpdfGraphicsStates.Keep(pdfBytes, SaveDocLocked(doc), password);
            }

            // Finish with QPDF structural compaction (Object Streams + XRef Streams + dead-object GC)
            byte[] finalBytes = saved;
            byte[]? qpdfCompacted = QpdfNativeOptimizer.TryOptimizeLossless(saved, password);
            if (qpdfCompacted is { Length: > 64 } && qpdfCompacted.LongLength < finalBytes.LongLength)
                finalBytes = qpdfCompacted;

            // Strict never-bloat invariant: if re-encoding did not yield a smaller PDF, return original bytes
            if (finalBytes.LongLength >= pdfBytes.LongLength)
            {
                AppLogger.Info(
                    "Compress",
                    $"PDFium+QPDF In-Place ({dpi} DPI Q{quality}) kept original (no net reduction: {pdfBytes.LongLength / 1024} KB vs {finalBytes.LongLength / 1024} KB)");
                return new OptimizationStats(pdfBytes, totalInspected, 0, 0);
            }

            AppLogger.Action(
                "Compress",
                $"PDFium+QPDF In-Place ({dpi} DPI Q{quality}): {totalOptimized}/{totalInspected} imgs (gray={totalGrayscale}), " +
                $"{pdfBytes.LongLength / 1024} KB -> {finalBytes.LongLength / 1024} KB in {sw.ElapsedMilliseconds}ms");

            return new OptimizationStats(finalBytes, totalInspected, totalOptimized, totalGrayscale);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("Compress", "PDFium in-place image optimization fallback", ex.Message);
            return null;
        }
        finally
        {
            if (doc != IntPtr.Zero)
            {
                lock (PdfiumNative.SyncRoot)
                {
                    PdfiumNative.FPDF_CloseDocument(doc);
                }
            }
            docMem?.Dispose();
        }
    }

    private static void CollectImageJobsLocked(
        IntPtr obj,
        int pageIndex,
        double pageW,
        double pageH,
        int depth,
        List<ExtractedImageJob> jobs,
        List<EncodedImageResult> sharedRebind,
        Dictionary<uint, Dictionary<string, byte[]>> injectedByLen,
        ref int totalInspected)
    {
        if (obj == IntPtr.Zero || depth > 4) return;
        int type = PdfiumNative.FPDFPageObj_GetType(obj);

        if (type == PdfiumNative.FPDF_PAGEOBJ_FORM)
        {
            int childCount = PdfiumNative.FPDFFormObj_CountObjects(obj);
            for (int c = 0; c < childCount; c++)
            {
                IntPtr child = PdfiumNative.FPDFFormObj_GetObject(obj, c);
                CollectImageJobsLocked(child, pageIndex, pageW, pageH, depth + 1, jobs, sharedRebind, injectedByLen, ref totalInspected);
            }
            return;
        }

        if (type != PdfiumNative.FPDF_PAGEOBJ_IMAGE) return;
        totalInspected++;

        // Unconditionally skip images with PDF /SMask, /Mask, /ImageMask, alpha, or non-normal blend modes:
        // JPEG cannot store transparency and FPDFImageObj_LoadJpegFileInline strips /SMask, turning transparent regions solid black.
        if (PdfiumNative.FPDFPageObj_HasTransparency(obj)) return;

        if (!PdfiumNative.FPDFImageObj_GetImagePixelSize(obj, out uint uw, out uint uh)) return;
        if (uw <= 96 && uh <= 96) return;
        if (uw == 0 || uh == 0 || uw > 16000 || uh > 16000) return;

        uint rawBytes = PdfiumNative.FPDFImageObj_GetImageDataRaw(obj, null, 0);

        // If this image references a shared XObject whose in-memory CPDF_Image was already replaced on an earlier page,
        // rebind this page's object directly so this page detaches from the old bloated stream (enabling GC on save).
        if (rawBytes > 0 && injectedByLen.TryGetValue(rawBytes, out var byHash))
        {
            byte[] probe = new byte[rawBytes];
            uint got = PdfiumNative.FPDFImageObj_GetImageDataRaw(obj, probe, rawBytes);
            if (got == rawBytes && byHash.TryGetValue(Convert.ToHexString(SHA256.HashData(probe)), out byte[]? cachedJpeg))
            {
                sharedRebind.Add(new EncodedImageResult(obj, cachedJpeg));
                return;
            }
        }

        // Skip tiny already-compact icons/stamps under 8 KB
        if (rawBytes > 0 && rawBytes < 8_192) return;

        // Compute placed dimensions in PDF points (72 pt = 1 inch)
        double placedW = pageW;
        double placedH = pageH;
        if (PdfiumNative.FPDFPageObj_GetBounds(obj, out float left, out float bottom, out float right, out float top))
        {
            double bw = Math.Abs(right - left);
            double bh = Math.Abs(top - bottom);
            if (bw > 4.0 && bh > 4.0)
            {
                placedW = bw;
                placedH = bh;
            }
        }

        IntPtr bmp = PdfiumNative.FPDFImageObj_GetBitmap(obj);
        if (bmp == IntPtr.Zero) return;
        try
        {
            int bw = PdfiumNative.FPDFBitmap_GetWidth(bmp);
            int bh = PdfiumNative.FPDFBitmap_GetHeight(bmp);
            int stride = PdfiumNative.FPDFBitmap_GetStride(bmp);
            int fmt = PdfiumNative.FPDFBitmap_GetFormat(bmp);
            IntPtr buf = PdfiumNative.FPDFBitmap_GetBuffer(bmp);
            if (buf == IntPtr.Zero || bw <= 0 || bh <= 0 || stride <= 0) return;
            if (fmt != PdfiumNative.FPDFBitmap_Gray &&
                fmt != PdfiumNative.FPDFBitmap_BGR &&
                fmt != PdfiumNative.FPDFBitmap_BGRx &&
                fmt != PdfiumNative.FPDFBitmap_BGRA)
                return;

            long totalBytes = (long)stride * bh;
            // Guard against absurd single-image memory spikes (> 256 MB uncompressed)
            if (totalBytes <= 0 || totalBytes > 256L * 1024 * 1024) return;

            byte[] pixels = new byte[totalBytes];
            Marshal.Copy(buf, pixels, 0, pixels.Length);

            jobs.Add(new ExtractedImageJob(
                pageIndex, obj, bw, bh, rawBytes, placedW, placedH, fmt, stride, pixels));
        }
        finally
        {
            PdfiumNative.FPDFBitmap_Destroy(bmp);
        }
    }

    private static bool TryReencodeJob(
        ExtractedImageJob job,
        int targetDpi,
        int jpegQuality,
        out byte[]? jpegBytes,
        out bool isGrayscale)
    {
        jpegBytes = null;
        isGrayscale = false;

        // If BGRA, inspect actual alpha channel — only skip if the image genuinely uses transparency!
        // Many screenshots / Office / Chrome exports encode opaque images as BGRA (all alpha = 255).
        if (job.BitmapFormat == PdfiumNative.FPDFBitmap_BGRA && HasRealTransparency(job.Pixels, job.OrigWidth, job.OrigHeight, job.Stride))
            return false;

        bool alreadyGray = job.BitmapFormat == PdfiumNative.FPDFBitmap_Gray;
        bool looksGray = alreadyGray || LooksEffectivelyGrayscale(job.Pixels, job.OrigWidth, job.OrigHeight, job.Stride, job.BitmapFormat);
        isGrayscale = looksGray;

        // Compute target dimensions from ACTUAL placed size on the page (72 pt = 1 inch)
        double placedWInches = Math.Max(0.25, job.PlacedWidthPt / 72.0);
        double placedHInches = Math.Max(0.25, job.PlacedHeightPt / 72.0);

        // Preserve orientation match between pixel box and placed box (in case image is rotated 90 deg)
        bool pixelsLandscape = job.OrigWidth >= job.OrigHeight;
        bool placedLandscape = placedWInches >= placedHInches;
        double effWIn = pixelsLandscape == placedLandscape ? placedWInches : placedHInches;
        double effHIn = pixelsLandscape == placedLandscape ? placedHInches : placedWInches;

        int desiredW = Math.Clamp((int)Math.Round(effWIn * targetDpi), 32, job.OrigWidth);
        int desiredH = Math.Clamp((int)Math.Round(effHIn * targetDpi), 32, job.OrigHeight);

        // Preserve exact aspect ratio so we never stretch
        double scale = Math.Min(1.0, Math.Min((double)desiredW / job.OrigWidth, (double)desiredH / job.OrigHeight));
        // Only downsample if meaningfully above target DPI (> 10% reduction), otherwise keep native dimensions and re-encode JPEG
        bool shouldResize = scale < 0.90;

        PixelFormat wpfFmt = job.BitmapFormat switch
        {
            PdfiumNative.FPDFBitmap_Gray => PixelFormats.Gray8,
            PdfiumNative.FPDFBitmap_BGR => PixelFormats.Bgr24,
            PdfiumNative.FPDFBitmap_BGRx => PixelFormats.Bgr32,
            PdfiumNative.FPDFBitmap_BGRA => PixelFormats.Bgr32, // verified opaque above
            _ => PixelFormats.Bgr32
        };

        BitmapSource src = BitmapSource.Create(
            job.OrigWidth,
            job.OrigHeight,
            96,
            96,
            wpfFmt,
            null,
            job.Pixels,
            job.Stride);
        src.Freeze();

        BitmapSource processed = src;
        if (shouldResize)
        {
            var scaled = new TransformedBitmap(processed, new ScaleTransform(scale, scale));
            scaled.Freeze();
            processed = scaled;
        }

        if (looksGray && processed.Format != PixelFormats.Gray8)
        {
            var g8 = new FormatConvertedBitmap(processed, PixelFormats.Gray8, null, 0);
            g8.Freeze();
            processed = g8;
        }
        else if (!looksGray && processed.Format != PixelFormats.Bgr24 && processed.Format != PixelFormats.Bgr32)
        {
            var bgr = new FormatConvertedBitmap(processed, PixelFormats.Bgr24, null, 0);
            bgr.Freeze();
            processed = bgr;
        }

        var encoder = new JpegBitmapEncoder { QualityLevel = jpegQuality };
        encoder.Frames.Add(BitmapFrame.Create(processed));
        using var ms = new MemoryStream(Math.Max(4096, (int)(job.OrigRawBytes / 3)));
        encoder.Save(ms);
        byte[] encoded = ms.ToArray();

        if (encoded.Length < 64) return false;

        // Require meaningful savings (>= 10% smaller than existing embedded stream) to avoid useless re-encoding
        // A scan in pure black and white gets blurred by this, so there it has to be worth it
        if (job.OrigRawBytes > 0 && encoded.LongLength >= (long)(job.OrigRawBytes * (alreadyGray && IsBlackAndWhite(job.Pixels) ? 0.70 : 0.90)))
            return false;

        jpegBytes = encoded;
        return true;
    }

    /// <summary>The points of the first picture on the first page, as PDFium reads them.</summary>
    internal static (int Width, int Height, int Stride, int Bytes, byte[] Pixels)? FirstImageSamples(byte[] pdf)
    {
        using SafeHGlobalBuffer memory = SafeHGlobalBuffer.FromBytes(pdf);
        lock (PdfiumNative.SyncRoot)
        {
            IntPtr doc = PdfiumNative.FPDF_LoadMemDocument(memory.Pointer, pdf.Length, null), page = IntPtr.Zero, bmp = IntPtr.Zero;
            if (doc == IntPtr.Zero) return null;
            try
            {
                page = PdfiumNative.FPDF_LoadPage(doc, 0);
                if (page == IntPtr.Zero || PdfiumNative.FPDFPage_CountObjects(page) == 0) return null;
                bmp = PdfiumNative.FPDFImageObj_GetBitmap(PdfiumNative.FPDFPage_GetObject(page, 0));
                if (bmp == IntPtr.Zero) return null;
                int stride = PdfiumNative.FPDFBitmap_GetStride(bmp), h = PdfiumNative.FPDFBitmap_GetHeight(bmp), format = PdfiumNative.FPDFBitmap_GetFormat(bmp);
                byte[] pixels = new byte[(long)stride * h];
                Marshal.Copy(PdfiumNative.FPDFBitmap_GetBuffer(bmp), pixels, 0, pixels.Length);
                return (PdfiumNative.FPDFBitmap_GetWidth(bmp), h, stride, format == PdfiumNative.FPDFBitmap_Gray ? 1 : format == PdfiumNative.FPDFBitmap_BGR ? 3 : 4, pixels);
            }
            finally
            {
                if (bmp != IntPtr.Zero) PdfiumNative.FPDFBitmap_Destroy(bmp);
                if (page != IntPtr.Zero) PdfiumNative.FPDF_ClosePage(page);
                PdfiumNative.FPDF_CloseDocument(doc);
            }
        }
    }

    private static bool IsBlackAndWhite(byte[] gray) => gray.AsSpan().IndexOfAnyExcept((byte)0, (byte)255) < 0;

    private static bool HasRealTransparency(byte[] bgra, int width, int height, int stride)
    {
        int stepY = Math.Max(1, height / 64);
        int stepX = Math.Max(1, width / 64);
        for (int y = 0; y < height; y += stepY)
        {
            int row = y * stride;
            for (int x = 0; x < width; x += stepX)
            {
                if (bgra[row + x * 4 + 3] < 248)
                    return true;
            }
        }
        return false;
    }

    private static bool LooksEffectivelyGrayscale(byte[] pixels, int width, int height, int stride, int fmt)
    {
        int bpp = fmt == PdfiumNative.FPDFBitmap_BGR ? 3 : 4;
        int stepY = Math.Max(1, height / 48);
        int stepX = Math.Max(1, width / 48);
        int colorPixels = 0;
        int totalSampled = 0;

        for (int y = 0; y < height; y += stepY)
        {
            int row = y * stride;
            for (int x = 0; x < width; x += stepX)
            {
                int off = row + x * bpp;
                int b = pixels[off];
                int g = pixels[off + 1];
                int r = pixels[off + 2];
                totalSampled++;
                int diff = Math.Max(Math.Abs(r - g), Math.Max(Math.Abs(g - b), Math.Abs(r - b)));
                if (diff > 10)
                {
                    colorPixels++;
                    if (colorPixels > Math.Max(4, totalSampled / 100))
                        return false;
                }
            }
        }
        return totalSampled > 0 && colorPixels <= Math.Max(2, totalSampled / 200);
    }

    private static bool InjectJpegInlineLocked(IntPtr[] pageArr, IntPtr imageObj, byte[] jpegBytes)
    {
        PdfiumNative.GetBlockCallback reader = (_, pos, pBuf, size) =>
        {
            if (pos >= (uint)jpegBytes.Length) return 0;
            int avail = jpegBytes.Length - (int)pos;
            int toCopy = Math.Min((int)size, avail);
            if (toCopy <= 0) return 0;
            Marshal.Copy(jpegBytes, (int)pos, pBuf, toCopy);
            return 1;
        };

        var fa = new PdfiumNative.FPDF_FILEACCESS
        {
            FileLen = (uint)jpegBytes.Length,
            GetBlock = Marshal.GetFunctionPointerForDelegate(reader),
            Param = IntPtr.Zero
        };

        bool ok = PdfiumNative.FPDFImageObj_LoadJpegFileInline(pageArr, pageArr.Length, imageObj, ref fa);
        GC.KeepAlive(reader);
        return ok;
    }

    private static byte[] SaveDocLocked(IntPtr doc)
    {
        using var ms = new MemoryStream(65536);
        byte[]? scratch = null;
        PdfiumNative.WriteBlockCallback writer = (_, pData, size) =>
        {
            if (size == 0) return 1;
            int len = checked((int)size);
            if (scratch is null || scratch.Length < len)
                scratch = new byte[Math.Max(len, 65536)];
            Marshal.Copy(pData, scratch, 0, len);
            ms.Write(scratch, 0, len);
            return 1;
        };

        var fw = new PdfiumNative.FPDF_FILEWRITE { Version = 1, WriteBlock = writer };
        bool ok = PdfiumNative.FPDF_SaveAsCopy(doc, ref fw, PdfiumNative.FPDF_NO_INCREMENTAL);
        GC.KeepAlive(writer);
        if (!ok)
            throw new InvalidOperationException("PDFium failed to save optimized PDF.");
        return ms.ToArray();
    }
}
