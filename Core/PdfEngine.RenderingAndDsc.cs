using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

public sealed partial class PdfEngine
{

    // 256-byte monotonic stem-darkening LUT (gamma 1.26): strengthens the edges of thin fonts & 0.5pt table borders
    // while keeping pure white (255) and pure black (0) exact with zero blur or subpixel distortion.
    private static readonly byte[] ContrastGammaLut = BuildContrastGammaLut(1.26);

    private static byte[] BuildContrastGammaLut(double gamma)
    {
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
            lut[i] = (byte)Math.Clamp((int)Math.Round(255.0 * Math.Pow(i / 255.0, gamma)), 0, 255);
        lut[0] = 0;
        lut[255] = 255;
        return lut;
    }

    public BitmapSource RenderPage(int pageIndex, int pixelWidth, int pixelHeight, int rotationSteps = 0, double dpi = 96.0, bool forPrint = false, bool lcdText = true, bool nightMode = false, bool renderAnnotations = true, bool enhanceContrast = false, CancellationToken ct = default)
    {
        return RenderPageClippedCore(
            pageIndex,
            fullPixelWidth: Math.Max(1, pixelWidth),
            fullPixelHeight: Math.Max(1, pixelHeight),
            cropX: 0,
            cropY: 0,
            cropWidth: Math.Max(1, pixelWidth),
            cropHeight: Math.Max(1, pixelHeight),
            rotationSteps: rotationSteps,
            dpi: dpi,
            forPrint: forPrint,
            lcdText: lcdText,
            nightMode: nightMode,
            renderAnnotations: renderAnnotations,
            enhanceContrast: enhanceContrast,
            coordDipW: 0,
            coordDipH: 0,
            coordMap: out _, ct: ct);
    }

    /// <summary>Renders a full page and computes its DIP↔PDF PageCoordMap in a single FPDF_LoadPage call.</summary>
    public (BitmapSource Bitmap, PageCoordMap CoordMap) RenderPageWithCoordMap(
        int pageIndex,
        int pixelWidth,
        int pixelHeight,
        double dipWidth,
        double dipHeight,
        int rotationSteps = 0,
        double dpi = 96.0,
        bool forPrint = false,
        bool lcdText = true,
        bool nightMode = false,
        bool renderAnnotations = true,
        bool enhanceContrast = false,
        CancellationToken ct = default)
    {
        BitmapSource bmp = RenderPageClippedCore(
            pageIndex,
            fullPixelWidth: Math.Max(1, pixelWidth),
            fullPixelHeight: Math.Max(1, pixelHeight),
            cropX: 0,
            cropY: 0,
            cropWidth: Math.Max(1, pixelWidth),
            cropHeight: Math.Max(1, pixelHeight),
            rotationSteps: rotationSteps,
            dpi: dpi,
            forPrint: forPrint,
            lcdText: lcdText,
            nightMode: nightMode,
            renderAnnotations: renderAnnotations,
            enhanceContrast: enhanceContrast,
            coordDipW: dipWidth,
            coordDipH: dipHeight,
            coordMap: out PageCoordMap map,
            ct: ct);
        return (bmp, map);
    }

    /// <summary>Renders a 1:1 viewport crop and optionally computes PageCoordMap in a single FPDF_LoadPage call.</summary>
    public (BitmapSource Bitmap, PageCoordMap CoordMap) RenderPageClippedWithCoordMap(
        int pageIndex,
        int fullPixelWidth,
        int fullPixelHeight,
        int cropX,
        int cropY,
        int cropWidth,
        int cropHeight,
        double dipWidth,
        double dipHeight,
        int rotationSteps = 0,
        double dpi = 96.0,
        bool forPrint = false,
        bool lcdText = true,
        bool nightMode = false,
        bool renderAnnotations = true,
        bool enhanceContrast = false,
        CancellationToken ct = default)
    {
        BitmapSource bmp = RenderPageClippedCore(
            pageIndex, fullPixelWidth, fullPixelHeight, cropX, cropY, cropWidth, cropHeight,
            rotationSteps, dpi, forPrint, lcdText, nightMode, renderAnnotations, enhanceContrast,
            coordDipW: dipWidth, coordDipH: dipHeight, coordMap: out PageCoordMap map, ct: ct);
        return (bmp, map);
    }

    /// <summary>
    /// Renders either a full page or a 1:1 device-pixel viewport crop of a high-zoom page
    /// via negative startX/startY offsets on FPDF_RenderPageBitmap, keeping
    /// FPDF_LCD_TEXT razor-sharp with bounded bitmap memory.
    /// </summary>
    public BitmapSource RenderPageClipped(
        int pageIndex,
        int fullPixelWidth,
        int fullPixelHeight,
        int cropX,
        int cropY,
        int cropWidth,
        int cropHeight,
        int rotationSteps = 0,
        double dpi = 96.0,
        bool forPrint = false,
        bool lcdText = true,
        bool nightMode = false,
        bool renderAnnotations = true,
        bool enhanceContrast = false)
        => RenderPageClippedCore(
            pageIndex, fullPixelWidth, fullPixelHeight, cropX, cropY, cropWidth, cropHeight,
            rotationSteps, dpi, forPrint, lcdText, nightMode, renderAnnotations, enhanceContrast,
            coordDipW: 0, coordDipH: 0, coordMap: out _);

    private BitmapSource RenderPageClippedCore(
        int pageIndex,
        int fullPixelWidth,
        int fullPixelHeight,
        int cropX,
        int cropY,
        int cropWidth,
        int cropHeight,
        int rotationSteps,
        double dpi,
        bool forPrint,
        bool lcdText,
        bool nightMode,
        bool renderAnnotations,
        bool enhanceContrast,
        double coordDipW,
        double coordDipH,
        out PageCoordMap coordMap,
        CancellationToken ct = default)
    {
        coordMap = default;
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (pageIndex < 0 || pageIndex >= PageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndex));

        int fullW = Math.Max(1, fullPixelWidth);
        int fullH = Math.Max(1, fullPixelHeight);
        int cx = Math.Clamp(cropX, 0, Math.Max(0, fullW - 1));
        int cy = Math.Clamp(cropY, 0, Math.Max(0, fullH - 1));
        int w = Math.Clamp(cropWidth, 1, fullW - cx);
        int h = Math.Clamp(cropHeight, 1, fullH - cy);
        int rot = NormalizeRot(rotationSteps);

        lock (PdfiumNative.SyncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested(); // while this one waited its turn the reader may have moved on
            IntPtr page = PdfiumNative.FPDF_LoadPage(_doc, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");

            IntPtr bitmap = IntPtr.Zero;
            KeepCorners(page, pageIndex, NormalizeRot(rotationSteps));
            try
            {
                // alpha=0 (opaque BGRx32) enables PDFium's RGB LCD subpixel text rendering (FPDF_LCD_TEXT).
                bitmap = PdfiumNative.FPDFBitmap_Create(w, h, 0);
                if (bitmap == IntPtr.Zero)
                    throw new OutOfMemoryException("PDFium failed to allocate render bitmap.");

                PdfiumNative.FPDFBitmap_FillRect(bitmap, 0, 0, w, h, 0xFFFFFFFF);
                int flags = (renderAnnotations ? FpdfAnnot : 0) | FpdfForceHalftone | (forPrint ? FpdfPrinting : (lcdText ? FpdfLcdText : 0));
                if (_formHandle != IntPtr.Zero)
                    PdfiumNative.FORM_OnAfterLoadPage(page, _formHandle);
                try
                {
                    if (ct.CanBeCanceled) DrawUntilCancelled(bitmap, page, -cx, -cy, fullW, fullH, rot, flags, ct);
                    else PdfiumNative.FPDF_RenderPageBitmap(bitmap, page, -cx, -cy, fullW, fullH, rot, flags);
                    if (_formHandle != IntPtr.Zero && renderAnnotations)
                        PdfiumNative.FPDF_FFLDraw(_formHandle, bitmap, page, -cx, -cy, fullW, fullH, rot, flags);
                    else if (renderAnnotations) DrawLooseFieldsLocked(bitmap, page, pageIndex, -cx, -cy, fullW, fullH, rot, flags);
                }
                finally
                {
                    if (_formHandle != IntPtr.Zero)
                        PdfiumNative.FORM_OnBeforeClosePage(page, _formHandle);
                }

                IntPtr buffer = PdfiumNative.FPDFBitmap_GetBuffer(bitmap);
                int stride = PdfiumNative.FPDFBitmap_GetStride(bitmap);
                long byteCountLong = (long)stride * h;
                if (buffer == IntPtr.Zero || stride <= 0 || byteCountLong <= 0 || byteCountLong > int.MaxValue)
                    throw new OutOfMemoryException($"Invalid PDFium render bitmap dimensions ({w}x{h}, stride={stride}).");
                int totalBytes = (int)byteCountLong;

                BitmapSource bmp;
                if (!forPrint && (nightMode || enhanceContrast))
                {
                    var raw = new byte[totalBytes];
                    Marshal.Copy(buffer, raw, 0, totalBytes);
                    byte[] px = TuneForScreen(raw, w, h, stride, nightMode, enhanceContrast);
                    foreach (Int32Rect r in PicturesOnPage(page, -cx, -cy, fullW, fullH, rot, w, h))
                    {
                        // A photo keeps its own look, also on dark pages. A signature or table that was put in as a picture is dark on white and goes with the page.
                        if (nightMode && IsMostlyPaper(raw, stride, r)) continue;
                        for (int y = r.Y; y < r.Y + r.Height; y++)
                            Buffer.BlockCopy(raw, y * stride + r.X * 4, px, y * stride + r.X * 4, r.Width * 4);
                    }
                    bmp = BitmapSource.Create(w, h, dpi, dpi, PixelFormats.Bgr32, null, px, stride);
                }
                else
                {
                    bmp = BitmapSource.Create(w, h, dpi, dpi, PixelFormats.Bgr32, null, buffer, totalBytes, stride);
                }
                if (coordDipW > 0.5 && coordDipH > 0.5)
                {
                    double effScale = Math.Min(CoordScale, 10_000_000.0 / Math.Max(1.0, Math.Max(coordDipW, coordDipH)));
                    int sw = Math.Max(10, (int)Math.Round(coordDipW * effScale));
                    int sh = Math.Max(10, (int)Math.Round(coordDipH * effScale));
                    PdfiumNative.FPDF_DeviceToPage(page, 0, 0, sw, sh, rot, 0, 0, out double ox, out double oy);
                    PdfiumNative.FPDF_DeviceToPage(page, 0, 0, sw, sh, rot, sw, 0, out double xx, out double xy);
                    PdfiumNative.FPDF_DeviceToPage(page, 0, 0, sw, sh, rot, 0, sh, out double yx, out double yy);
                    coordMap = new PageCoordMap(coordDipW, coordDipH, new Point(ox, oy), new Point(xx, xy), new Point(yx, yy));
                }

                bmp.Freeze();
                return bmp;
            }
            finally
            {
                if (bitmap != IntPtr.Zero)
                    PdfiumNative.FPDFBitmap_Destroy(bitmap);
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    private static void DrawUntilCancelled(IntPtr bitmap, IntPtr page, int x, int y, int fullW, int fullH, int rot, int flags, CancellationToken ct)
    {
        PdfiumNative.NeedToPauseNow stop = _ => ct.IsCancellationRequested ? 1 : 0;
        var pause = new PdfiumNative.IFSDK_PAUSE { Version = 1, NeedToPauseNow = Marshal.GetFunctionPointerForDelegate(stop) };
        int state = PdfiumNative.FPDF_RenderPageBitmap_Start(bitmap, page, x, y, fullW, fullH, rot, flags, ref pause);
        PdfiumNative.FPDF_RenderPage_Close(page);
        GC.KeepAlive(stop);
        if (state == PdfiumNative.FPDF_RENDER_TOBECONTINUED) throw new OperationCanceledException(ct);
    }

    /// <summary>
    /// Thin letters and lines get darker edges, areas of one colour keep exactly the colour of the PDF. For dark pages light and dark
    /// change places while the hue stays: a red stamp stays red, a yellow marking stays yellow.
    /// </summary>
    private static byte[] TuneForScreen(byte[] raw, int w, int h, int stride, bool night, bool enhance)
    {
        var px = new byte[raw.Length];
        byte[] lut = ContrastGammaLut;
        int row4 = stride / 4;
        ReadOnlySpan<uint> src = MemoryMarshal.Cast<byte, uint>(raw);
        Span<uint> dst = MemoryMarshal.Cast<byte, uint>(px.AsSpan());
        const uint Paper = 30u << 16 | 32u << 8 | 36u; // #1E2024
        for (int y = 0; y < h; y++)
        {
            for (int i = y * row4, end = i + w, first = i; i < end; i++)
            {
                uint c = src[i];
                if ((c & 0xFFFFFF) == 0xFFFFFF) { dst[i] = night ? Paper : c; continue; }
                int b = (int)(c & 255), g = (int)(c >> 8 & 255), r = (int)(c >> 16 & 255);
                if (enhance)
                {
                    bool oneColour = i > first && i + 1 < end && y > 0 && y + 1 < h && src[i - 1] == c && src[i + 1] == c && src[i - row4] == c && src[i + row4] == c;
                    if (!oneColour) { b = lut[b]; g = lut[g]; r = lut[r]; }
                }
                if (night)
                {
                    int turn = 255 - Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                    b = 36 + (b + turn) * 204 / 255; g = 32 + (g + turn) * 204 / 255; r = 30 + (r + turn) * 204 / 255;
                }
                dst[i] = (uint)(r << 16 | g << 8 | b);
            }
        }
        return px;
    }

    // Where the photos and logos of this page are in the drawn picture. A page that is a scan as a whole, also one cut into strips, has none.
    private static List<Int32Rect> PicturesOnPage(IntPtr page, int x, int y, int fullW, int fullH, int rot, int w, int h)
    {
        const int Image = 3, Form = 5, MostObjects = 4000;
        var found = new List<Int32Rect>();
        double area = 0;
        int seen = 0;

        void Look(IntPtr obj, PdfiumNative.FS_MATRIX at, int depth)
        {
            if (obj == IntPtr.Zero || ++seen > MostObjects) return;
            int type = PdfiumNative.FPDFPageObj_GetType(obj);
            if (type == Form && depth < 4)
            {
                if (!PdfiumNative.FPDFPageObj_GetMatrix(obj, out PdfiumNative.FS_MATRIX own)) return;
                PdfiumNative.FS_MATRIX inner = PdfiumNative.FS_MATRIX.Multiply(own, at);
                int n = PdfiumNative.FPDFFormObj_CountObjects(obj);
                for (int i = 0; i < n && seen <= MostObjects; i++) Look(PdfiumNative.FPDFFormObj_GetObject(obj, i), inner, depth + 1);
                return;
            }
            if (type != Image || !PdfiumNative.FPDFPageObj_GetBounds(obj, out float l, out float bt, out float r, out float tp)) return;
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
            foreach ((float px, float py) in new[] { (l, bt), (l, tp), (r, bt), (r, tp) })
            {
                PdfiumNative.FPDF_PageToDevice(page, x, y, fullW, fullH, rot, px * at.A + py * at.C + at.E, px * at.B + py * at.D + at.F, out int dx, out int dy);
                x0 = Math.Min(x0, dx); x1 = Math.Max(x1, dx); y0 = Math.Min(y0, dy); y1 = Math.Max(y1, dy);
            }
            area += (double)(x1 - x0) * (y1 - y0);
            x0 = Math.Max(0, x0); y0 = Math.Max(0, y0); x1 = Math.Min(w, x1); y1 = Math.Min(h, y1);
            if (x1 - x0 >= 4 && y1 - y0 >= 4) found.Add(new Int32Rect(x0, y0, x1 - x0, y1 - y0));
        }

        int count = PdfiumNative.FPDFPage_CountObjects(page);
        for (int i = 0; i < count && seen <= MostObjects; i++)
            Look(PdfiumNative.FPDFPage_GetObject(page, i), new PdfiumNative.FS_MATRIX { A = 1, D = 1 }, 0);
        return area > 0.8 * fullW * fullH ? [] : found;
    }

    private static bool IsMostlyPaper(byte[] raw, int stride, Int32Rect r)
    {
        int light = 0, all = 0;
        for (int y = r.Y; y < r.Y + r.Height; y += 3)
            for (int x = r.X; x < r.X + r.Width; x += 3, all++)
            {
                int i = y * stride + x * 4;
                if (raw[i] >= 232 && raw[i + 1] >= 232 && raw[i + 2] >= 232) light++;
            }
        return light * 2 > all;
    }

    public static Size GetPaperSizePt(PrintPaperSize paper) => paper switch
    {
        PrintPaperSize.Letter => new Size(612.0, 792.0),
        PrintPaperSize.Legal => new Size(612.0, 1008.0),
        PrintPaperSize.Folio => new Size(612.0, 936.0),
        PrintPaperSize.A3 => new Size(842.0, 1191.0),
        PrintPaperSize.A5 => new Size(420.0, 595.0),
        _ => new Size(595.0, 842.0) // A4
    };

    /// <summary>Reorders page indices into folded saddle-stitch booklet spreads ([N, 1], [2, N-1], ...), padding with -1 blanks to a multiple of 4.</summary>
    public static List<int> BuildBookletPageOrder(IReadOnlyList<int> sourcePages)
    {
        if (sourcePages.Count == 0) return [];
        int padded = ((sourcePages.Count + 3) / 4) * 4;
        var slots = new int[padded];
        for (int i = 0; i < padded; i++)
            slots[i] = i < sourcePages.Count ? sourcePages[i] : -1;

        var order = new List<int>(padded);
        int left = 0, right = padded - 1;
        bool front = true;
        while (left < right)
        {
            if (front)
            {
                order.Add(slots[right]);
                order.Add(slots[left]);
            }
            else
            {
                order.Add(slots[left]);
                order.Add(slots[right]);
            }
            left++;
            right--;
            front = !front;
        }
        return order;
    }

    public static int GetEffectiveSlotsPerSide(PrintJobOptions options)
    {
        if (options.LayoutMode == PrintLayoutMode.Booklet) return 2;
        if (options.LayoutMode == PrintLayoutMode.Standard && options.PagesPerSheet <= 1) return 1;
        return options.PagesPerSheet is 2 or 4 or 6 or 9 ? options.PagesPerSheet : 1;
    }

    public static List<int> BuildEffectivePrintStream(PrintJobOptions options)
        => options.LayoutMode == PrintLayoutMode.Booklet
            ? BuildBookletPageOrder(options.PageIndices)
            : options.PageIndices.ToList();

    public static int ComputeTotalPrintSides(PrintJobOptions options)
    {
        List<int> stream = BuildEffectivePrintStream(options);
        if (stream.Count == 0) return 0;
        int slots = GetEffectiveSlotsPerSide(options);
        return (stream.Count + slots - 1) / slots;
    }

    public static bool ResolveSheetLandscape(PdfEngine engine, PrintJobOptions options, int sideIndex, int viewRotationSteps)
    {
        if (options.LayoutMode == PrintLayoutMode.Booklet) return true;
        if (options.Orientation == PrintOrientationMode.Landscape) return true;
        if (options.Orientation == PrintOrientationMode.Portrait) return false;

        int slots = GetEffectiveSlotsPerSide(options);
        List<int> stream = BuildEffectivePrintStream(options);
        int start = Math.Clamp(sideIndex * slots, 0, Math.Max(0, stream.Count - 1));
        int firstPg = -1;
        for (int k = start; k < Math.Min(stream.Count, start + slots); k++)
        {
            if (stream[k] >= 0 && stream[k] < engine.PageCount) { firstPg = stream[k]; break; }
        }
        if (firstPg < 0) return slots is 2 or 6;
        PdfPageSize fsz = engine.PageSizes[firstPg];
        int rot = NormalizeRot(viewRotationSteps);
        double fw = (rot % 2 == 1) ? fsz.HeightPt : fsz.WidthPt;
        double fh = (rot % 2 == 1) ? fsz.WidthPt : fsz.HeightPt;
        return slots is 2 or 6 ? (fh >= fw) : (fw > fh);
    }

    /// <summary>Renders a crisp HiDPI single-side preview bitmap, optionally reusing cached rendered PDF pages for <8ms updates.</summary>
    public BitmapSource RenderPrintSheetPreview(
        PrintJobOptions options,
        int sideIndex,
        int viewRotationSteps,
        int previewWidthPx = 760,
        bool showGuides = false,
        bool rotate180ForPhysicalBack = false,
        Func<int, int, bool, BitmapSource>? cachedPageProvider = null)
    {
        int totalSides = Math.Max(1, ComputeTotalPrintSides(options));
        int safeSide = Math.Clamp(sideIndex, 0, totalSides - 1);

        Size basePaper = GetPaperSizePt(options.PaperSize);
        bool landscape = ResolveSheetLandscape(this, options, safeSide, viewRotationSteps);
        double paperW = landscape ? basePaper.Height : basePaper.Width;
        double paperH = landscape ? basePaper.Width : basePaper.Height;

        int pxW = Math.Clamp(previewWidthPx, 240, 1600);
        int pxH = Math.Max(180, (int)Math.Round(pxW * (paperH / paperW)));
        double previewDpi = Math.Clamp(pxW / (paperW / 72.0) * 1.25, 160.0, 260.0);

        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        using (DrawingContext dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, pxW, pxH));
            if (rotate180ForPhysicalBack)
                dc.PushTransform(new RotateTransform(180.0, pxW * 0.5, pxH * 0.5));

            DrawSheetOntoContext(
                this, dc, options, safeSide, new Size(pxW, pxH),
                NormalizeRot(viewRotationSteps), renderDpi: previewDpi,
                paperPt: new Size(paperW, paperH), isPreview: true,
                cachedPageProvider: cachedPageProvider);

            if (showGuides)
                DrawPrintPreviewGuides(dc, options, safeSide, pxW, pxH, paperW, paperH);

            if (rotate180ForPhysicalBack)
                dc.Pop();
        }

        var rtb = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>
    /// Renders a studio-framed, razor-sharp physical sheet preview showing exact direction, orientation &amp; print order:
    /// - Simplex: framed paper sheet in exact Portrait/Landscape orientation + page &amp; order header.
    /// - Duplex Long-Edge: Front + Back upright side-by-side with Blue Book Spine hinge &amp; left/right turn indicator.
    /// - Duplex Short-Edge: Front + Back (physically inverted 180° by default unless unflipShortEdgeBack=true) with Amber Top Hinge &amp; flip-up indicator.
    /// - Booklet: Front spread [N|1] &amp; Back spread [2|N-1] with dashed Center Fold line.
    /// </summary>
    public BitmapSource RenderPhysicalSheetStagePreview(
        PrintJobOptions options,
        int physicalSheetIndex,
        int viewRotationSteps,
        int stageWidthPx = 960,
        bool showGuides = true,
        bool showPhysicalExitOrientation = true,
        bool isDarkBackdrop = true,
        Func<int, int, bool, BitmapSource>? cachedPageProvider = null)
    {
        bool isDuplex = options.DuplexMode is 1 or 2 || options.LayoutMode == PrintLayoutMode.Booklet;
        int totalSides = Math.Max(1, ComputeTotalPrintSides(options));

        Color bgCol = isDarkBackdrop ? Color.FromRgb(26, 28, 33) : Color.FromRgb(236, 238, 242);
        Color txtCol = isDarkBackdrop ? Color.FromRgb(232, 235, 242) : Color.FromRgb(32, 36, 44);
        Color subCol = isDarkBackdrop ? Color.FromRgb(162, 168, 180) : Color.FromRgb(92, 98, 110);
        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var subFace = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        // --- ONE-SIDED (SIMPLEX) STUDIO FRAME ---
        if (!isDuplex)
        {
            int safeSide = Math.Clamp(physicalSheetIndex, 0, totalSides - 1);
            Size bp = GetPaperSizePt(options.PaperSize);
            bool land = ResolveSheetLandscape(this, options, safeSide, viewRotationSteps);
            double pw = land ? bp.Height : bp.Width;
            double ph = land ? bp.Width : bp.Height;

            int sheetW = land ? Math.Clamp(stageWidthPx - 64, 480, 1360) : Math.Clamp((int)(stageWidthPx * 0.66), 380, 1020);
            int sheetH = Math.Max(220, (int)Math.Round(sheetW * (ph / pw)));
            BitmapSource sheetBmp = RenderPrintSheetPreview(options, safeSide, viewRotationSteps, sheetW, showGuides, false, cachedPageProvider);

            int padX = 28, padTop = 38, padBot = 28;
            int totW = sheetW + padX * 2;
            int totH = sheetH + padTop + padBot;

            var dvS = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(dvS, BitmapScalingMode.HighQuality);
            using (DrawingContext dc = dvS.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(bgCol), null, new Rect(0, 0, totW, totH));
                string hdr = $"One side  •  {options.PaperSize}, {(land ? "landscape" : "portrait")}";
                var hFt = new FormattedText(hdr, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 12.5, new SolidColorBrush(txtCol), 1.0);
                dc.DrawText(hFt, new Point((totW - hFt.Width) * 0.5, 10));

                Rect r = new(padX, padTop, sheetW, sheetH);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(isDarkBackdrop ? (byte)115 : (byte)45, 0, 0, 0)), null, new Rect(r.X + 4, r.Y + 4, r.Width, r.Height));
                dc.DrawImage(sheetBmp, r);
                dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(185, 115, 124, 138)), Math.Clamp(sheetW / 440.0, 1.3, 2.0)), r);

                string foot = $"Sheet {safeSide + 1} of {totalSides}";
                var fFt = new FormattedText(foot, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, subFace, 11.5, new SolidColorBrush(subCol), 1.0);
                dc.DrawText(fFt, new Point((totW - fFt.Width) * 0.5, r.Bottom + 7));
            }
            var rtbS = new RenderTargetBitmap(totW, totH, 96, 96, PixelFormats.Pbgra32);
            rtbS.Render(dvS);
            rtbS.Freeze();
            return rtbS;
        }

        // --- TWO-SIDED (DUPLEX LONG-EDGE / SHORT-EDGE / BOOKLET) DUAL-SIDE STAGE ---
        int frontSide = Math.Clamp(physicalSheetIndex * 2, 0, totalSides - 1);
        int backSide = frontSide + 1;
        bool hasBack = backSide < totalSides;
        bool isShortEdge = options.DuplexMode == 2 && options.LayoutMode != PrintLayoutMode.Booklet;
        bool invertBack = isShortEdge && showPhysicalExitOrientation;

        Size basePaper = GetPaperSizePt(options.PaperSize);
        bool landscape = ResolveSheetLandscape(this, options, frontSide, viewRotationSteps);
        double paperW = landscape ? basePaper.Height : basePaper.Width;
        double paperH = landscape ? basePaper.Width : basePaper.Height;

        int singleW = Math.Clamp((stageWidthPx - 116) / 2, 300, 720);
        int singleH = Math.Max(200, (int)Math.Round(singleW * (paperH / paperW)));

        BitmapSource frontBmp = RenderPrintSheetPreview(options, frontSide, viewRotationSteps, singleW, showGuides, false, cachedPageProvider);
        BitmapSource? backBmp = hasBack
            ? RenderPrintSheetPreview(options, backSide, viewRotationSteps, singleW, showGuides, rotate180ForPhysicalBack: invertBack, cachedPageProvider: cachedPageProvider)
            : null;

        int padX2 = 22, padTop2 = 42, padBot2 = 30, gap = 68;
        int totalW = padX2 * 2 + singleW * 2 + gap;
        int totalH = padTop2 + singleH + padBot2;

        Color hingeCol = isShortEdge ? Color.FromRgb(245, 158, 11) : Color.FromRgb(59, 130, 246);
        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        using (DrawingContext dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(bgCol), null, new Rect(0, 0, totalW, totalH));
            var txtBrush = new SolidColorBrush(txtCol);
            var subBrush = new SolidColorBrush(subCol);
            var hingeBrush = new SolidColorBrush(hingeCol);

            string orientTag = landscape ? "landscape" : "portrait";
            string modeTitle = options.LayoutMode == PrintLayoutMode.Booklet
                ? $"Booklet  •  {options.PaperSize}, {orientTag}  •  fold in the middle"
                : isShortEdge
                    ? (invertBack
                        ? $"Both sides, turned upwards  •  {options.PaperSize}, {orientTag}  •  the back is printed upside down"
                        : $"Both sides, turned upwards  •  {options.PaperSize}, {orientTag}")
                    : $"Both sides, turned like a book  •  {options.PaperSize}, {orientTag}";
            var titleFt = new FormattedText(modeTitle, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 12.2, hingeBrush, 1.0);
            dc.DrawText(titleFt, new Point(Math.Max(10, (totalW - titleFt.Width) * 0.5), 11));

            Rect frontRect = new(padX2, padTop2, singleW, singleH);
            Rect backRect = new(padX2 + singleW + gap, padTop2, singleW, singleH);

            var shadowBrush = new SolidColorBrush(Color.FromArgb(isDarkBackdrop ? (byte)110 : (byte)45, 0, 0, 0));
            dc.DrawRectangle(shadowBrush, null, new Rect(frontRect.X + 4, frontRect.Y + 4, frontRect.Width, frontRect.Height));
            dc.DrawRectangle(shadowBrush, null, new Rect(backRect.X + 4, backRect.Y + 4, backRect.Width, backRect.Height));

            dc.DrawImage(frontBmp, frontRect);
            dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(185, 115, 124, 138)), Math.Clamp(singleW / 400.0, 1.3, 2.0)), frontRect);

            if (backBmp is not null)
            {
                dc.DrawImage(backBmp, backRect);
            }
            else
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(248, 249, 251)), null, backRect);
                var blankFt = new FormattedText("(Blank Back Side)", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, subFace, 13.5, new SolidColorBrush(Color.FromRgb(135, 142, 154)), 1.0);
                dc.DrawText(blankFt, new Point(backRect.X + (backRect.Width - blankFt.Width) * 0.5, backRect.Y + (backRect.Height - blankFt.Height) * 0.5));
            }
            dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromArgb(185, 115, 124, 138)), Math.Clamp(singleW / 400.0, 1.3, 2.0)), backRect);

            // Highlight physical flip/binding hinge edge on BOTH sheets
            var hingePen = new Pen(hingeBrush, 4.5);
            if (!isShortEdge)
            {
                if (options.LayoutMode == PrintLayoutMode.Booklet)
                {
                    var foldPen = new Pen(hingeBrush, 2.2) { DashStyle = DashStyles.Dash };
                    dc.DrawLine(foldPen, new Point(frontRect.X + frontRect.Width * 0.5, frontRect.Top), new Point(frontRect.X + frontRect.Width * 0.5, frontRect.Bottom));
                    dc.DrawLine(foldPen, new Point(backRect.X + backRect.Width * 0.5, backRect.Top), new Point(backRect.X + backRect.Width * 0.5, backRect.Bottom));
                }
                else
                {
                    dc.DrawLine(hingePen, new Point(frontRect.Left + 2, frontRect.Top), new Point(frontRect.Left + 2, frontRect.Bottom));
                    dc.DrawLine(hingePen, new Point(backRect.Right - 2, backRect.Top), new Point(backRect.Right - 2, backRect.Bottom));
                }
            }
            else
            {
                // Top binding bar on Front; Bottom bar on 180°-inverted Back (matches the exact same physical top edge!)
                dc.DrawLine(hingePen, new Point(frontRect.Left, frontRect.Top + 2), new Point(frontRect.Right, frontRect.Top + 2));
                double backHingeY = invertBack ? (backRect.Bottom - 2) : (backRect.Top + 2);
                dc.DrawLine(hingePen, new Point(backRect.Left, backHingeY), new Point(backRect.Right, backHingeY));
            }

            // Center Flip-Direction Diagram
            double midX = padX2 + singleW + gap * 0.5;
            double midY = padTop2 + singleH * 0.5;
            var arrowPen = new Pen(hingeBrush, 2.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (!isShortEdge)
            {
                dc.DrawLine(arrowPen, new Point(midX - 18, midY), new Point(midX + 18, midY));
                dc.DrawLine(arrowPen, new Point(midX + 11, midY - 7), new Point(midX + 18, midY));
                dc.DrawLine(arrowPen, new Point(midX + 11, midY + 7), new Point(midX + 18, midY));
                string tag = options.LayoutMode == PrintLayoutMode.Booklet ? "FOLD\nCENTER" : "FLIP\nBOOK";
                var flipLbl = new FormattedText(tag, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, hingeBrush, 1.0) { TextAlignment = TextAlignment.Center };
                dc.DrawText(flipLbl, new Point(midX - flipLbl.Width * 0.5, midY + 14));
            }
            else
            {
                dc.DrawLine(arrowPen, new Point(midX, midY + 18), new Point(midX, midY - 18));
                dc.DrawLine(arrowPen, new Point(midX - 7, midY - 11), new Point(midX, midY - 18));
                dc.DrawLine(arrowPen, new Point(midX + 7, midY - 11), new Point(midX, midY - 18));
                var flipLbl = new FormattedText(invertBack ? "FLIP UP\n(180°)" : "FLIP\nTOP", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, hingeBrush, 1.0) { TextAlignment = TextAlignment.Center };
                dc.DrawText(flipLbl, new Point(midX - flipLbl.Width * 0.5, midY + 24));
            }

            string fLabel = $"Front  ·  side {frontSide + 1} of {totalSides}";
            string bLabel = hasBack
                ? (invertBack ? $"Back  ·  side {backSide + 1} (Printed 180°)" : $"Back  ·  side {backSide + 1} of {totalSides}")
                : "BACK  •  Blank";
            var fFt = new FormattedText(fLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11.8, txtBrush, 1.0);
            var bFt = new FormattedText(bLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11.8, subBrush, 1.0);
            dc.DrawText(fFt, new Point(frontRect.X + (frontRect.Width - fFt.Width) * 0.5, frontRect.Bottom + 8));
            dc.DrawText(bFt, new Point(backRect.X + (backRect.Width - bFt.Width) * 0.5, backRect.Bottom + 8));
        }

        var rtb = new RenderTargetBitmap(totalW, totalH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static void DrawPrintPreviewGuides(DrawingContext dc, PrintJobOptions options, int sideIndex, double pxW, double pxH, double paperW, double paperH)
    {
        double safeX = 14.0 / paperW * pxW;
        double safeY = 14.0 / paperH * pxH;
        double gStroke = Math.Clamp(pxW / 440.0, 1.35, 2.2);
        var marginPen = new Pen(new SolidColorBrush(Color.FromArgb(165, 37, 99, 235)), gStroke) { DashStyle = DashStyles.Dash };
        dc.DrawRectangle(null, marginPen, new Rect(safeX, safeY, Math.Max(4, pxW - safeX * 2), Math.Max(4, pxH - safeY * 2)));

        if (options.GutterMm > 0.5)
        {
            double gutterPt = options.GutterMm * 72.0 / 25.4;
            bool isBackInLongDuplex = options.DuplexMode == 1 && (sideIndex % 2 == 1);
            var gutterFill = new SolidColorBrush(Color.FromArgb(38, 239, 68, 68));
            var gutterPen = new Pen(new SolidColorBrush(Color.FromArgb(195, 220, 38, 38)), gStroke * 1.1) { DashStyle = DashStyles.Dash };
            var punchPen = new Pen(new SolidColorBrush(Color.FromArgb(200, 220, 38, 38)), gStroke);
            double holeR = Math.Max(4.0, 8.5 / paperW * pxW);

            if (options.GutterEdge == 1)
            {
                double gH = Math.Min(pxH * 0.25, gutterPt / paperH * pxH);
                dc.DrawRectangle(gutterFill, null, new Rect(0, 0, pxW, gH));
                dc.DrawLine(gutterPen, new Point(0, gH), new Point(pxW, gH));
                dc.DrawEllipse(Brushes.White, punchPen, new Point(pxW * 0.36, gH * 0.5), holeR, holeR);
                dc.DrawEllipse(Brushes.White, punchPen, new Point(pxW * 0.64, gH * 0.5), holeR, holeR);
            }
            else
            {
                double gW = Math.Min(pxW * 0.25, gutterPt / paperW * pxW);
                double gx = isBackInLongDuplex ? (pxW - gW) : 0;
                double lineX = isBackInLongDuplex ? (pxW - gW) : gW;
                dc.DrawRectangle(gutterFill, null, new Rect(gx, 0, gW, pxH));
                dc.DrawLine(gutterPen, new Point(lineX, 0), new Point(lineX, pxH));
                double cx = gx + gW * 0.5;
                dc.DrawEllipse(Brushes.White, punchPen, new Point(cx, pxH * 0.36), holeR, holeR);
                dc.DrawEllipse(Brushes.White, punchPen, new Point(cx, pxH * 0.64), holeR, holeR);
            }
        }
    }

    internal static void DrawSheetOntoContext(
        PdfEngine engine,
        DrawingContext dc,
        PrintJobOptions options,
        int sheetIndex,
        Size canvasSize,
        int rot,
        double renderDpi,
        Size? paperPt = null,
        bool isPreview = false,
        Func<int, int, bool, BitmapSource>? cachedPageProvider = null)
    {
        List<int> stream = BuildEffectivePrintStream(options);
        if (engine.PageCount == 0 || stream.Count == 0) return;

        int slots = GetEffectiveSlotsPerSide(options);
        (int cols, int rows) = slots switch
        {
            2 => (2, 1),
            4 => (2, 2),
            6 => (3, 2),
            9 => (3, 3),
            _ => (1, 1)
        };

        double paperW = paperPt?.Width ?? (canvasSize.Width / 96.0 * 72.0);
        double paperH = paperPt?.Height ?? (canvasSize.Height / 96.0 * 72.0);
        double leftInset = 0, rightInset = 0, topInset = 0, bottomInset = 0;

        if (options.GutterMm > 0.5)
        {
            double gPt = Math.Clamp(options.GutterMm, 0.0, 35.0) * 72.0 / 25.4;
            bool isBackLongDuplex = options.DuplexMode == 1 && (sheetIndex % 2 == 1);
            if (options.GutterEdge == 1)
                topInset = gPt / Math.Max(1.0, paperH) * canvasSize.Height;
            else if (isBackLongDuplex)
                rightInset = gPt / Math.Max(1.0, paperW) * canvasSize.Width;
            else
                leftInset = gPt / Math.Max(1.0, paperW) * canvasSize.Width;
        }
        if (options.StampPrintFooter)
            bottomInset = Math.Max(16.0, canvasSize.Height * 0.028);

        double workX = leftInset;
        double workY = topInset;
        double workW = Math.Max(40.0, canvasSize.Width - leftInset - rightInset);
        double workH = Math.Max(40.0, canvasSize.Height - topInset - bottomInset);

        double gap = slots == 1 ? 0.0 : (options.LayoutMode == PrintLayoutMode.Booklet ? 2.0 : Math.Max(5.0, Math.Min(workW, workH) * 0.02));
        double cellW = Math.Max(20.0, (workW - gap * (cols + 1)) / cols);
        double cellH = Math.Max(20.0, (workH - gap * (rows + 1)) / rows);

        int startOffset = sheetIndex * slots;
        for (int slot = 0; slot < slots; slot++)
        {
            int listIdx = startOffset + slot;
            if (listIdx >= stream.Count) break;
            int pageIdx = stream[listIdx];
            if (pageIdx < 0 || pageIdx >= engine.PageCount) continue;

            PdfPageSize sz = engine.PageSizes[pageIdx];
            double wPt = (rot % 2 == 1) ? sz.HeightPt : sz.WidthPt;
            double hPt = (rot % 2 == 1) ? sz.WidthPt : sz.HeightPt;

            BitmapSource bmp;
            if (cachedPageProvider is not null)
            {
                bmp = cachedPageProvider(pageIdx, rot, options.IncludeAnnotations);
            }
            else
            {
                double rawW = wPt / 72.0 * renderDpi;
                double rawH = hPt / 72.0 * renderDpi;
                double maxSide = Math.Max(rawW, rawH);
                if (maxSide > 4200.0)
                {
                    double shrink = 4200.0 / maxSide;
                    rawW *= shrink; rawH *= shrink;
                }
                int bmpW = Math.Max(64, (int)Math.Round(rawW));
                int bmpH = Math.Max(64, (int)Math.Round(rawH));
                bmp = engine.RenderPage(
                    pageIdx, bmpW, bmpH, rotationSteps: rot, dpi: renderDpi,
                    forPrint: true, lcdText: false, nightMode: false,
                    renderAnnotations: options.IncludeAnnotations);
            }

            if (options.ColorMode != PrintColorMode.Color)
                bmp = ApplyPrintColorMode(bmp, options.ColorMode);

            double baseW = paperPt is Size pp ? (wPt / pp.Width * canvasSize.Width) : (wPt / 72.0 * 96.0);
            double baseH = paperPt is Size pp2 ? (hPt / pp2.Height * canvasSize.Height) : (hPt / 72.0 * 96.0);

            double fitScale = Math.Min(cellW / Math.Max(1.0, baseW), cellH / Math.Max(1.0, baseH));
            double scale = options.Scaling switch
            {
                PrintScalingMode.ActualSize when slots == 1 => 1.0,
                PrintScalingMode.ShrinkOversized when slots == 1 => Math.Min(1.0, fitScale),
                PrintScalingMode.CustomPercent when slots == 1 => Math.Clamp(options.CustomScalePercent, 25, 400) / 100.0,
                _ => fitScale
            };

            double drawW = baseW * scale;
            double drawH = baseH * scale;

            int col = options.NUpVerticalOrder && slots > 2 ? (slot / rows) : (slot % cols);
            int row = options.NUpVerticalOrder && slots > 2 ? (slot % rows) : (slot / cols);
            double cellX = workX + gap + col * (cellW + gap);
            double cellY = workY + gap + row * (cellH + gap);
            double ox = cellX + (cellW - drawW) * 0.5;
            double oy = cellY + (cellH - drawH) * 0.5;

            dc.PushClip(new RectangleGeometry(new Rect(cellX, cellY, cellW, cellH)));
            dc.DrawImage(bmp, new Rect(ox, oy, drawW, drawH));
            if (options.DrawPageBorders || (slots > 1 && isPreview && options.LayoutMode != PrintLayoutMode.Booklet))
                dc.DrawRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(180, 186, 196)), 0.8), new Rect(ox, oy, drawW, drawH));

            // Show subtle page-number order badge on multi-page / booklet previews so exact print order is unmistakable
            if (isPreview && slots > 1)
            {
                var pFt = new FormattedText($"p.{pageIdx + 1}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                    Math.Clamp(cellH * 0.055, 8.5, 11.5), Brushes.White, 1.0);
                double bw = pFt.Width + 8, bh = pFt.Height + 3;
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(205, 37, 99, 235)), null, new Rect(ox + 4, oy + 4, bw, bh), 3, 3);
                dc.DrawText(pFt, new Point(ox + 8, oy + 5.5));
            }
            dc.Pop();

            if (options.DrawCropMarks)
                DrawCornerCropMarks(dc, new Rect(ox, oy, drawW, drawH), Math.Max(6.0, Math.Min(cellW, cellH) * 0.03));
        }

        if (options.StampPrintFooter)
        {
            int totalSides = Math.Max(1, ComputeTotalPrintSides(options));
            string fname = string.IsNullOrWhiteSpace(options.SourceFileName) ? engine.FileName : options.SourceFileName;
            string stamp = $"{fname}   •   Sheet {sheetIndex + 1} / {totalSides}   •   Printed {WindowsDateTime.FormatDateTime(DateTime.Now)}";
            double fSize = Math.Clamp(canvasSize.Height * 0.0125, 7.5, 11.0);
            var ft = new FormattedText(
                stamp,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                fSize,
                new SolidColorBrush(Color.FromRgb(90, 96, 108)),
                1.0);
            dc.DrawText(ft, new Point((canvasSize.Width - ft.Width) * 0.5, canvasSize.Height - bottomInset + (bottomInset - ft.Height) * 0.45));
        }
    }

    private static void DrawCornerCropMarks(DrawingContext dc, Rect r, double len)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(60, 64, 72)), 0.8);
        double off = 2.0;
        // Top-Left
        dc.DrawLine(pen, new Point(r.Left - off - len, r.Top), new Point(r.Left - off, r.Top));
        dc.DrawLine(pen, new Point(r.Left, r.Top - off - len), new Point(r.Left, r.Top - off));
        // Top-Right
        dc.DrawLine(pen, new Point(r.Right + off, r.Top), new Point(r.Right + off + len, r.Top));
        dc.DrawLine(pen, new Point(r.Right, r.Top - off - len), new Point(r.Right, r.Top - off));
        // Bottom-Left
        dc.DrawLine(pen, new Point(r.Left - off - len, r.Bottom), new Point(r.Left - off, r.Bottom));
        dc.DrawLine(pen, new Point(r.Left, r.Bottom + off), new Point(r.Left, r.Bottom + off + len));
        // Bottom-Right
        dc.DrawLine(pen, new Point(r.Right + off, r.Bottom), new Point(r.Right + off + len, r.Bottom));
        dc.DrawLine(pen, new Point(r.Right, r.Bottom + off), new Point(r.Right, r.Bottom + off + len));
    }

    private static BitmapSource ApplyPrintColorMode(BitmapSource src, PrintColorMode mode)
    {
        BitmapSource bgra = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
        byte[] px = new byte[stride * h];
        bgra.CopyPixels(px, stride, 0);

        if (mode == PrintColorMode.Grayscale)
        {
            for (int i = 0; i < px.Length; i += 4)
            {
                byte gray = (byte)Math.Clamp((px[i + 2] * 299 + px[i + 1] * 587 + px[i] * 114) / 1000, 0, 255);
                px[i] = px[i + 1] = px[i + 2] = gray;
            }
        }
        else if (mode == PrintColorMode.TonerSaver)
        {
            // Eco Toner Saver: converts to crisp monochrome and lifts heavy midtone/solid fills by ~35% while keeping dark text legible
            for (int i = 0; i < px.Length; i += 4)
            {
                int gray = (px[i + 2] * 299 + px[i + 1] * 587 + px[i] * 114) / 1000;
                byte eco = gray < 90
                    ? (byte)Math.Clamp(gray + 48, 0, 255)
                    : (byte)Math.Clamp(255 - (int)((255 - gray) * 0.58), 0, 255);
                px[i] = px[i + 1] = px[i + 2] = eco;
            }
        }

        var outBmp = BitmapSource.Create(w, h, bgra.DpiX, bgra.DpiY, PixelFormats.Bgra32, null, px, stride);
        outBmp.Freeze();
        return outBmp;
    }

    /// <summary>Saves the exact imposed print layout (Booklet / N-Up / Gutter / Toner Saver / Crop Marks) as a standalone PDF file.</summary>
    public byte[] ExportImposedPrintPdf(PrintJobOptions options, int viewRotationSteps, int dpi = 200, Action<int, int>? onPage = null, CancellationToken ct = default)
    {
        int totalSides = ComputeTotalPrintSides(options);
        if (totalSides == 0)
            throw new InvalidOperationException("No pages selected for print PDF export.");

        int rot = NormalizeRot(viewRotationSteps);
        Size basePaper = GetPaperSizePt(options.PaperSize);

        using var outDoc = new PdfSharp.Pdf.PdfDocument();
        outDoc.Options.CompressContentStreams = true;
        outDoc.Options.FlateEncodeMode = PdfSharp.Pdf.PdfFlateEncodeMode.BestCompression;

        for (int s = 0; s < totalSides; s++)
        {
            ct.ThrowIfCancellationRequested();
            onPage?.Invoke(s + 1, totalSides);
            bool landscape = ResolveSheetLandscape(this, options, s, rot);
            double paperW = landscape ? basePaper.Height : basePaper.Width;
            double paperH = landscape ? basePaper.Width : basePaper.Height;

            double rawPxW = Math.Max(400.0, paperW / 72.0 * dpi);
            double rawPxH = Math.Max(400.0, paperH / 72.0 * dpi);
            double maxDim = Math.Max(rawPxW, rawPxH);
            if (maxDim > 2600.0)
            {
                double shrink = 2600.0 / maxDim;
                rawPxW *= shrink;
                rawPxH *= shrink;
            }
            int pxW = Math.Max(120, (int)Math.Round(rawPxW));
            int pxH = Math.Max(120, (int)Math.Round(rawPxH));

            var dv = new DrawingVisual();
            using (DrawingContext dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, pxW, pxH));
                DrawSheetOntoContext(this, dc, options, s, new Size(pxW, pxH), rot, renderDpi: dpi, paperPt: new Size(paperW, paperH), isPreview: false);
            }
            var rtb = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();

            var enc = new JpegBitmapEncoder { QualityLevel = 92 };
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var imgMs = new MemoryStream();
            enc.Save(imgMs);
            imgMs.Position = 0;

            PdfSharp.Pdf.PdfPage pdfPg = outDoc.AddPage();
            pdfPg.Width = PdfSharp.Drawing.XUnit.FromPoint(paperW);
            pdfPg.Height = PdfSharp.Drawing.XUnit.FromPoint(paperH);
            using PdfSharp.Drawing.XGraphics gfx = PdfSharp.Drawing.XGraphics.FromPdfPage(pdfPg);
            using PdfSharp.Drawing.XImage ximg = PdfSharp.Drawing.XImage.FromStream(imgMs);
            gfx.DrawImage(ximg, 0, 0, paperW, paperH);
        }

        using var outMs = new MemoryStream();
        outDoc.Save(outMs, closeStream: false);
        return outMs.ToArray();
    }

    public BitmapSource RenderThumbnail(int pageIndex, int maxSidePx = 220, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int idx = Math.Clamp(pageIndex, 0, Math.Max(0, PageCount - 1));
        PdfPageSize sz = PageSizes[idx];
        double scale = Math.Max(16, maxSidePx) / Math.Max(1.0, Math.Max(sz.WidthPt, sz.HeightPt));
        int w = Math.Max(16, (int)Math.Round(sz.WidthPt * scale));
        int h = Math.Max(16, (int)Math.Round(sz.HeightPt * scale));
        return RenderPage(idx, w, h, rotationSteps: 0, dpi: 96, forPrint: false, lcdText: false);
    }

    private static int NormalizeRot(int rotationSteps) => ((rotationSteps % 4) + 4) % 4;

    private static string Utf16BufferToString(ushort[] buf, int count)
    {
        var chars = new char[count];
        for (int i = 0; i < count; i++)
            chars[i] = buf[i] == 0x00AD ? '-' : (char)buf[i];
        return new string(chars);
    }
}
