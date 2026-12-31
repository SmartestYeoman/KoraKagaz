using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

public enum BgRemovalMode
{
    None,
    SmartAutoBorder,
    ShadowScanInk,
    SubjectSelection
}

public enum PhotoColorMode
{
    Original,
    Grayscale,
    CrispBlackInk
}

public sealed record MaskStroke(
    bool IsKeep,
    bool IsHardManual,
    double RadiusNorm,
    List<Point> PointsNorm);

public sealed record WandSeed(double XNorm, double YNorm, int Tolerance);

public sealed record ImageEditConfig(
    Rect CropNorm,
    int RotationSteps = 0,
    bool FlipH = false,
    bool FlipV = false,
    int Brightness = 0,
    int Contrast = 0,
    int Sharpness = 0,
    PhotoColorMode ColorMode = PhotoColorMode.Original,
    BgRemovalMode BgMode = BgRemovalMode.None,
    int BgTolerance = 32,
    int FeatherPx = 1,
    bool AutoCenterSubject = false,
    double Opacity = 1.0,
    IReadOnlyList<MaskStroke>? Strokes = null,
    IReadOnlyList<WandSeed>? WandSeeds = null);

// ===========================================================================
// Pure C# Photo Editor & Tough Background Removal Engine (Zero External Deps)
// ===========================================================================
public static class ImageStudioEngine
{
    public static BitmapSource ApplyTransformOnly(BitmapSource source, int rotationSteps, bool flipH, bool flipV)
    {
        int rot = ((rotationSteps % 4) + 4) % 4;
        if (rot == 0 && !flipH && !flipV)
            return EnsureBgra32(source);

        var group = new TransformGroup();
        if (rot != 0) group.Children.Add(new RotateTransform(rot * 90));
        if (flipH || flipV) group.Children.Add(new ScaleTransform(flipH ? -1 : 1, flipV ? -1 : 1));
        var tb = new TransformedBitmap(EnsureBgra32(source), group);
        tb.Freeze();
        return EnsureBgra32(tb);
    }

    public static BitmapSource RenderEdited(BitmapSource source, ImageEditConfig cfg, int maxPreviewSide = 0)
    {
        BitmapSource oriented = ApplyTransformOnly(source, cfg.RotationSteps, cfg.FlipH, cfg.FlipV);
        int ow = oriented.PixelWidth;
        int oh = oriented.PixelHeight;

        double cl = Math.Clamp(cfg.CropNorm.Left, 0.0, 0.98);
        double ct = Math.Clamp(cfg.CropNorm.Top, 0.0, 0.98);
        double cr = Math.Clamp(cfg.CropNorm.Right, cl + 0.02, 1.0);
        double cb = Math.Clamp(cfg.CropNorm.Bottom, ct + 0.02, 1.0);

        int cx = Math.Clamp((int)Math.Round(cl * ow), 0, Math.Max(0, ow - 1));
        int cy = Math.Clamp((int)Math.Round(ct * oh), 0, Math.Max(0, oh - 1));
        int cw = Math.Clamp((int)Math.Round((cr - cl) * ow), 1, ow - cx);
        int ch = Math.Clamp((int)Math.Round((cb - ct) * oh), 1, oh - cy);

        BitmapSource working;
        if (cx == 0 && cy == 0 && cw == ow && ch == oh)
        {
            working = oriented;
        }
        else
        {
            var croppedBmp = new CroppedBitmap(oriented, new Int32Rect(cx, cy, cw, ch));
            croppedBmp.Freeze();
            working = croppedBmp;
        }

        if (maxPreviewSide > 0 && Math.Max(working.PixelWidth, working.PixelHeight) > maxPreviewSide)
        {
            double sc = (double)maxPreviewSide / Math.Max(working.PixelWidth, working.PixelHeight);
            var scaled = new TransformedBitmap(working, new ScaleTransform(sc, sc));
            scaled.Freeze();
            working = EnsureBgra32(scaled);
        }
        else
        {
            working = EnsureBgra32(working);
        }

        int w = working.PixelWidth;
        int h = working.PixelHeight;
        int stride = w * 4;
        byte[] px = new byte[stride * h];
        working.CopyPixels(px, stride, 0);

        if (cfg.BgMode == BgRemovalMode.SmartAutoBorder)
        {
            ApplySmartBorderFloodRemoval(px, w, h, cfg.BgTolerance, cfg.FeatherPx);
        }
        else if (cfg.BgMode == BgRemovalMode.ShadowScanInk)
        {
            ApplyShadowScanInkExtractor(px, w, h, cfg.BgTolerance);
        }
        else if (cfg.BgMode == BgRemovalMode.SubjectSelection)
        {
            ApplySubjectSegmentation(px, w, h, cfg.Strokes ?? [], cfg.AutoCenterSubject, cfg.BgTolerance, cfg.FeatherPx);
        }

        if (cfg.WandSeeds is { Count: > 0 })
        {
            foreach (WandSeed ws in cfg.WandSeeds)
                ApplyMagicWandRemoval(px, w, h, ws.XNorm, ws.YNorm, ws.Tolerance);
        }

        if (cfg.Strokes is { Count: > 0 } && cfg.Strokes.Any(s => s.IsHardManual))
        {
            byte[] origPx = new byte[stride * h];
            working.CopyPixels(origPx, stride, 0);
            ApplyManualBrushOverrides(px, origPx, w, h, cfg.Strokes);
        }

        if (cfg.Sharpness > 0)
            ApplyUnsharpMask(px, w, h, cfg.Sharpness / 100.0);

        if (cfg.Brightness != 0 || cfg.Contrast != 0 || cfg.ColorMode != PhotoColorMode.Original || cfg.Opacity < 0.999)
            ApplyToneAndColor(px, w, h, cfg.Brightness, cfg.Contrast, cfg.ColorMode, cfg.Opacity);

        var outBmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        outBmp.Freeze();
        return outBmp;
    }

    public static Rect ComputeAutoTrimCropNorm(BitmapSource rendered, Rect currentCropNorm)
    {
        BitmapSource bgra = EnsureBgra32(rendered);
        int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
        byte[] px = new byte[stride * h];
        bgra.CopyPixels(px, stride, 0);

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                if (px[row + x * 4 + 3] > 16)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX <= minX || maxY <= minY) return currentCropNorm;

        int padX = Math.Max(2, (int)Math.Round((maxX - minX) * 0.02));
        int padY = Math.Max(2, (int)Math.Round((maxY - minY) * 0.02));
        double nx0 = Math.Clamp((minX - padX) / (double)w, 0.0, 0.98);
        double ny0 = Math.Clamp((minY - padY) / (double)h, 0.0, 0.98);
        double nx1 = Math.Clamp((maxX + 1 + padX) / (double)w, nx0 + 0.02, 1.0);
        double ny1 = Math.Clamp((maxY + 1 + padY) / (double)h, ny0 + 0.02, 1.0);

        double l = Math.Clamp(currentCropNorm.Left + nx0 * currentCropNorm.Width, 0.0, 0.98);
        double t = Math.Clamp(currentCropNorm.Top + ny0 * currentCropNorm.Height, 0.0, 0.98);
        double cw = Math.Clamp((nx1 - nx0) * currentCropNorm.Width, 0.02, Math.Max(0.02, 1.0 - l));
        double ch = Math.Clamp((ny1 - ny0) * currentCropNorm.Height, 0.02, Math.Max(0.02, 1.0 - t));
        return new Rect(l, t, cw, ch);
    }

    private static void ApplySmartBorderFloodRemoval(byte[] px, int w, int h, int tolerance, int featherPx)
    {
        if (w < 2 || h < 2) return;
        int n = w * h;
        var borderSamples = new List<(byte R, byte G, byte B)>();
        int stepX = Math.Max(1, w / 60);
        int stepY = Math.Max(1, h / 60);
        for (int x = 0; x < w; x += stepX)
        {
            SampleIfOpaque(px, x, 0, w, borderSamples);
            SampleIfOpaque(px, x, h - 1, w, borderSamples);
        }
        for (int y = 0; y < h; y += stepY)
        {
            SampleIfOpaque(px, 0, y, w, borderSamples);
            SampleIfOpaque(px, w - 1, y, w, borderSamples);
        }
        if (borderSamples.Count == 0) return;

        var bgPalette = ClusterColors(borderSamples, maxClusters: 8, mergeDistSq: 28 * 28);
        double tolDist = Math.Clamp(tolerance, 5, 95) * 2.55;
        double tolSq = tolDist * tolDist;
        double stepTolSq = Math.Pow(Math.Max(18.0, tolDist * 0.48), 2);

        var visited = new byte[n];
        var isBg = new byte[n];
        var queue = new int[n];
        int qHead = 0, qTail = 0;

        void TrySeed(int idx)
        {
            if (visited[idx] != 0) return;
            int off = idx * 4;
            if (px[off + 3] == 0)
            {
                visited[idx] = 1; isBg[idx] = 1; queue[qTail++] = idx;
                return;
            }
            if (MinColorDistSq(px[off + 2], px[off + 1], px[off], bgPalette) <= tolSq)
            {
                visited[idx] = 1; isBg[idx] = 1; queue[qTail++] = idx;
            }
        }

        for (int x = 0; x < w; x++) { TrySeed(x); TrySeed((h - 1) * w + x); }
        for (int y = 0; y < h; y++) { TrySeed(y * w); TrySeed(y * w + (w - 1)); }

        ReadOnlySpan<int> dxs = [-1, 1, 0, 0, -1, 1, -1, 1];
        ReadOnlySpan<int> dys = [0, 0, -1, 1, -1, -1, 1, 1];

        while (qHead < qTail)
        {
            int cur = queue[qHead++];
            int cx = cur % w, cy = cur / w;
            int cOff = cur * 4;
            byte cR = px[cOff + 2], cG = px[cOff + 1], cB = px[cOff];

            for (int d = 0; d < 8; d++)
            {
                int nx = cx + dxs[d], ny = cy + dys[d];
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                int ni = ny * w + nx;
                if (visited[ni] != 0) continue;

                int nOff = ni * 4;
                if (px[nOff + 3] == 0)
                {
                    visited[ni] = 1; isBg[ni] = 1; queue[qTail++] = ni;
                    continue;
                }
                byte nR = px[nOff + 2], nG = px[nOff + 1], nB = px[nOff];
                if (MinColorDistSq(nR, nG, nB, bgPalette) <= tolSq &&
                    ColorDistSq(cR, cG, cB, nR, nG, nB) <= stepTolSq * 2.2)
                {
                    visited[ni] = 1; isBg[ni] = 1; queue[qTail++] = ni;
                }
            }
        }

        var alpha = new byte[n];
        for (int i = 0; i < n; i++)
            alpha[i] = isBg[i] != 0 ? (byte)0 : px[i * 4 + 3];

        double softTolSq = Math.Pow(tolDist * 1.45, 2);
        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                if (alpha[i] == 0) continue;
                if (isBg[i - 1] == 0 && isBg[i + 1] == 0 && isBg[i - w] == 0 && isBg[i + w] == 0) continue;
                int off = i * 4;
                double d = MinColorDistSq(px[off + 2], px[off + 1], px[off], bgPalette);
                if (d < softTolSq)
                {
                    double frac = Math.Clamp((Math.Sqrt(d) - tolDist * 0.75) / Math.Max(1.0, tolDist * 0.70), 0.0, 1.0);
                    alpha[i] = (byte)Math.Round(alpha[i] * frac);
                }
            }
        }

        if (featherPx > 0)
            SmoothEdgeAlpha(alpha, w, h, Math.Clamp(featherPx, 1, 3));

        for (int i = 0; i < n; i++)
            px[i * 4 + 3] = alpha[i];

        DefringeEdgeColors(px, w, h);
    }

    private static void ApplyShadowScanInkExtractor(byte[] px, int w, int h, int tolerance)
    {
        if (w < 2 || h < 2) return;
        int sw = w + 1;
        var satR = new long[sw * (h + 1)];
        var satG = new long[sw * (h + 1)];
        var satB = new long[sw * (h + 1)];

        for (int y = 0; y < h; y++)
        {
            long runR = 0, runG = 0, runB = 0;
            int rowOff = y * w * 4;
            int satCur = (y + 1) * sw;
            int satPrev = y * sw;
            for (int x = 0; x < w; x++)
            {
                int off = rowOff + x * 4;
                runB += px[off]; runG += px[off + 1]; runR += px[off + 2];
                satR[satCur + x + 1] = satR[satPrev + x + 1] + runR;
                satG[satCur + x + 1] = satG[satPrev + x + 1] + runG;
                satB[satCur + x + 1] = satB[satPrev + x + 1] + runB;
            }
        }

        int rad = Math.Clamp(Math.Min(w, h) / 14, 10, 44);
        double lowCut = Math.Clamp(14.0 + tolerance * 0.65, 16.0, 78.0);
        double highCut = lowCut + 42.0;

        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Max(0, y - rad);
            int y1 = Math.Min(h - 1, y + rad);
            int r0 = y0 * sw, r1 = (y1 + 1) * sw;

            for (int x = 0; x < w; x++)
            {
                int off = (y * w + x) * 4;
                if (px[off + 3] == 0) continue;

                int x0 = Math.Max(0, x - rad);
                int x1 = Math.Min(w - 1, x + rad);
                long area = (long)(x1 - x0 + 1) * (y1 - y0 + 1);

                double bgR = (satR[r1 + x1 + 1] - satR[r0 + x1 + 1] - satR[r1 + x0] + satR[r0 + x0]) / (double)area;
                double bgG = (satG[r1 + x1 + 1] - satG[r0 + x1 + 1] - satG[r1 + x0] + satG[r0 + x0]) / (double)area;
                double bgB = (satB[r1 + x1 + 1] - satB[r0 + x1 + 1] - satB[r1 + x0] + satB[r0 + x0]) / (double)area;

                double nr = Math.Clamp(px[off + 2] * 255.0 / Math.Max(24.0, bgR), 0.0, 255.0);
                double ng = Math.Clamp(px[off + 1] * 255.0 / Math.Max(24.0, bgG), 0.0, 255.0);
                double nb = Math.Clamp(px[off] * 255.0 / Math.Max(24.0, bgB), 0.0, 255.0);

                double lum = 0.299 * nr + 0.587 * ng + 0.114 * nb;
                double chroma = Math.Max(nr, Math.Max(ng, nb)) - Math.Min(nr, Math.Min(ng, nb));
                double inkStrength = (255.0 - lum) + chroma * 0.55;

                double aFrac = Math.Clamp((inkStrength - lowCut) / Math.Max(1.0, highCut - lowCut), 0.0, 1.0);
                byte newA = (byte)Math.Clamp(Math.Round(aFrac * px[off + 3]), 0, 255);
                px[off + 3] = newA;

                if (newA > 0)
                {
                    px[off + 2] = (byte)Math.Clamp(Math.Round(nr), 0, 255);
                    px[off + 1] = (byte)Math.Clamp(Math.Round(ng), 0, 255);
                    px[off] = (byte)Math.Clamp(Math.Round(nb), 0, 255);
                }
            }
        }
    }

    private static void ApplySubjectSegmentation(
        byte[] px, int w, int h,
        IReadOnlyList<MaskStroke> strokes,
        bool autoCenterSubject,
        int tolerance,
        int featherPx)
    {
        var fgStrokes = strokes.Where(s => !s.IsHardManual && s.IsKeep && s.PointsNorm.Count > 0).ToList();
        var bgStrokes = strokes.Where(s => !s.IsHardManual && !s.IsKeep && s.PointsNorm.Count > 0).ToList();
        if (fgStrokes.Count == 0 && bgStrokes.Count == 0 && !autoCenterSubject)
            return;

        // shortcut: geodesic solver runs on max-280px grid for <35ms interactive responsiveness, then upsamples smoothly.
        const int maxWork = 280;
        double scale = Math.Min(1.0, (double)maxWork / Math.Max(w, h));
        int sw = Math.Max(16, (int)Math.Round(w * scale));
        int sh = Math.Max(16, (int)Math.Round(h * scale));
        int sn = sw * sh;

        var sR = new byte[sn];
        var sG = new byte[sn];
        var sB = new byte[sn];
        for (int y = 0; y < sh; y++)
        {
            int sy = Math.Clamp((int)((y + 0.5) * h / sh), 0, h - 1);
            for (int x = 0; x < sw; x++)
            {
                int sx = Math.Clamp((int)((x + 0.5) * w / sw), 0, w - 1);
                int off = (sy * w + sx) * 4;
                int si = y * sw + x;
                sB[si] = px[off]; sG[si] = px[off + 1]; sR[si] = px[off + 2];
            }
        }

        var seeds = new byte[sn];
        int minSide = Math.Min(sw, sh);

        void RasterizeStroke(MaskStroke st, byte tag)
        {
            double rad = Math.Max(2.0, st.RadiusNorm * minSide);
            double radSq = rad * rad;
            for (int k = 0; k < st.PointsNorm.Count; k++)
            {
                Point p0 = st.PointsNorm[k];
                Point p1 = k + 1 < st.PointsNorm.Count ? st.PointsNorm[k + 1] : p0;
                double x0 = p0.X * sw, y0 = p0.Y * sh;
                double x1 = p1.X * sw, y1 = p1.Y * sh;
                double len = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
                int steps = Math.Max(1, (int)Math.Ceiling(len / Math.Max(1.0, rad * 0.45)));
                for (int t = 0; t <= steps; t++)
                {
                    double cx = x0 + (x1 - x0) * (t / (double)steps);
                    double cy = y0 + (y1 - y0) * (t / (double)steps);
                    int bx0 = Math.Clamp((int)Math.Floor(cx - rad), 0, sw - 1);
                    int bx1 = Math.Clamp((int)Math.Ceiling(cx + rad), 0, sw - 1);
                    int by0 = Math.Clamp((int)Math.Floor(cy - rad), 0, sh - 1);
                    int by1 = Math.Clamp((int)Math.Ceiling(cy + rad), 0, sh - 1);
                    for (int py = by0; py <= by1; py++)
                    {
                        double dy = py - cy;
                        for (int px2 = bx0; px2 <= bx1; px2++)
                        {
                            double dx = px2 - cx;
                            if (dx * dx + dy * dy <= radSq)
                                seeds[py * sw + px2] = tag;
                        }
                    }
                }
            }
        }

        if (bgStrokes.Count == 0 || autoCenterSubject)
        {
            int border = Math.Max(2, minSide / 24);
            for (int y = 0; y < sh; y++)
                for (int x = 0; x < sw; x++)
                    if (x < border || x >= sw - border || y < border || y >= sh - border)
                        seeds[y * sw + x] = 2;
        }
        if (fgStrokes.Count == 0 && autoCenterSubject)
        {
            double cx = sw * 0.5, cy = sh * 0.5, rx = sw * 0.22, ry = sh * 0.24;
            for (int y = 0; y < sh; y++)
                for (int x = 0; x < sw; x++)
                {
                    double nx = (x - cx) / Math.Max(1.0, rx);
                    double ny = (y - cy) / Math.Max(1.0, ry);
                    if (nx * nx + ny * ny <= 1.0) seeds[y * sw + x] = 1;
                }
        }

        foreach (MaskStroke st in strokes)
        {
            if (st.IsHardManual || st.PointsNorm.Count == 0) continue;
            RasterizeStroke(st, st.IsKeep ? (byte)1 : (byte)2);
        }

        var fgSamples = new List<(byte R, byte G, byte B)>();
        var bgSamples = new List<(byte R, byte G, byte B)>();
        for (int i = 0; i < sn; i++)
        {
            if (seeds[i] == 1) fgSamples.Add((sR[i], sG[i], sB[i]));
            else if (seeds[i] == 2) bgSamples.Add((sR[i], sG[i], sB[i]));
        }
        if (fgSamples.Count == 0 || bgSamples.Count == 0) return;

        var fgClusters = ClusterColors(fgSamples, maxClusters: 14, mergeDistSq: 22 * 22);
        var bgClusters = ClusterColors(bgSamples, maxClusters: 16, mergeDistSq: 22 * 22);

        float[] distFg = ComputeGeodesicField(sR, sG, sB, sw, sh, seeds, targetSeed: 1, fgClusters, bgClusters, isFg: true);
        float[] distBg = ComputeGeodesicField(sR, sG, sB, sw, sh, seeds, targetSeed: 2, fgClusters, bgClusters, isFg: false);

        double bias = (tolerance - 32) * 0.004;
        var matteSmall = new float[sn];
        for (int i = 0; i < sn; i++)
        {
            if (seeds[i] == 1) { matteSmall[i] = 1f; continue; }
            if (seeds[i] == 2) { matteSmall[i] = 0f; continue; }

            double df = distFg[i], db = distBg[i];
            double geoProb = (df + db) > 1e-4 ? (db / (df + db)) : 0.5;
            double cf = Math.Sqrt(MinColorDistSq(sR[i], sG[i], sB[i], fgClusters));
            double cb = Math.Sqrt(MinColorDistSq(sR[i], sG[i], sB[i], bgClusters));
            double colProb = (cf + cb) > 1e-4 ? (cb / (cf + cb)) : 0.5;

            double score = geoProb * 0.68 + colProb * 0.32 - bias;
            matteSmall[i] = (float)Math.Clamp((score - 0.44) / 0.12, 0.0, 1.0);
        }

        matteSmall = EdgeAwareSmoothMatte(matteSmall, sR, sG, sB, sw, sh, passes: 2);

        var alpha = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            double gy = (y + 0.5) * sh / h - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(gy), 0, sh - 1);
            int y1 = Math.Clamp(y0 + 1, 0, sh - 1);
            double fy = Math.Clamp(gy - y0, 0.0, 1.0);

            for (int x = 0; x < w; x++)
            {
                double gx = (x + 0.5) * sw / w - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(gx), 0, sw - 1);
                int x1 = Math.Clamp(x0 + 1, 0, sw - 1);
                double fx = Math.Clamp(gx - x0, 0.0, 1.0);

                double m00 = matteSmall[y0 * sw + x0];
                double m10 = matteSmall[y0 * sw + x1];
                double m01 = matteSmall[y1 * sw + x0];
                double m11 = matteSmall[y1 * sw + x1];
                double m = (m00 * (1 - fx) + m10 * fx) * (1 - fy) + (m01 * (1 - fx) + m11 * fx) * fy;

                int idx = y * w + x;
                alpha[idx] = (byte)Math.Clamp(Math.Round(m * px[idx * 4 + 3]), 0, 255);
            }
        }

        // Full-resolution edge-guided alpha refinement on high-res images: keeps geodesic topology intact
        // in solid interiors while snapping boundary halo pixels to exact full-resolution RGB color transitions.
        if (Math.Max(w, h) > maxWork)
            RefineAlphaBoundaryFullRes(px, alpha, w, h, fgClusters, bgClusters, bias);

        if (featherPx > 0)
            SmoothEdgeAlpha(alpha, w, h, Math.Clamp(featherPx, 1, 2));

        for (int i = 0; i < alpha.Length; i++)
            px[i * 4 + 3] = alpha[i];

        DefringeEdgeColors(px, w, h);
    }

    private static void RefineAlphaBoundaryFullRes(
        byte[] px,
        byte[] alpha,
        int w,
        int h,
        List<(byte R, byte G, byte B)> fgClusters,
        List<(byte R, byte G, byte B)> bgClusters,
        double bias)
    {
        int n = w * h;
        var inBand = new bool[n];
        for (int y = 1; y < h - 1; y++)
        {
            int row = y * w;
            for (int x = 1; x < w - 1; x++)
            {
                int i = row + x;
                byte a = alpha[i];
                if (a > 6 && a < 249)
                {
                    inBand[i] = true;
                    continue;
                }
                int minN = Math.Min(Math.Min(alpha[i - 1], alpha[i + 1]), Math.Min(alpha[i - w], alpha[i + w]));
                int maxN = Math.Max(Math.Max(alpha[i - 1], alpha[i + 1]), Math.Max(alpha[i - w], alpha[i + w]));
                if (maxN - minN >= 48) inBand[i] = true;
            }
        }

        // Dilate uncertain band by 2 pixels so slightly blurred upsampled edges can snap sharply onto full-res ink strokes
        var dilated = new bool[n];
        for (int y = 2; y < h - 2; y++)
        {
            int row = y * w;
            for (int x = 2; x < w - 2; x++)
            {
                int i = row + x;
                if (inBand[i] || inBand[i - 1] || inBand[i + 1] || inBand[i - w] || inBand[i + w]
                    || inBand[i - 2] || inBand[i + 2] || inBand[i - 2 * w] || inBand[i + 2 * w])
                {
                    dilated[i] = true;
                }
            }
        }

        for (int i = 0; i < n; i++)
        {
            if (!dilated[i]) continue;
            int off = i * 4;
            byte origA = px[off + 3];
            if (origA == 0) { alpha[i] = 0; continue; }

            double prior = alpha[i] / (double)origA;
            double cf = Math.Sqrt(MinColorDistSq(px[off + 2], px[off + 1], px[off], fgClusters));
            double cb = Math.Sqrt(MinColorDistSq(px[off + 2], px[off + 1], px[off], bgClusters));
            double colProb = (cf + cb) > 1e-4 ? (cb / (cf + cb)) : prior;

            double combined = colProb * 0.72 + prior * 0.28 - bias * 0.5;
            double sharp = Math.Clamp((combined - 0.43) / 0.14, 0.0, 1.0);
            alpha[i] = (byte)Math.Clamp(Math.Round(sharp * origA), 0, 255);
        }
    }

    private static float[] ComputeGeodesicField(
        byte[] sR, byte[] sG, byte[] sB, int w, int h,
        byte[] seeds, byte targetSeed,
        List<(byte R, byte G, byte B)> fgClusters,
        List<(byte R, byte G, byte B)> bgClusters,
        bool isFg)
    {
        int n = w * h;
        var dist = new float[n];
        Array.Fill(dist, 1e9f);
        var pq = new PriorityQueue<int, float>(n / 2);

        for (int i = 0; i < n; i++)
        {
            if (seeds[i] == targetSeed)
            {
                dist[i] = 0f;
                pq.Enqueue(i, 0f);
            }
        }

        var colorPenalty = new float[n];
        for (int i = 0; i < n; i++)
        {
            double df = Math.Sqrt(MinColorDistSq(sR[i], sG[i], sB[i], fgClusters));
            double db = Math.Sqrt(MinColorDistSq(sR[i], sG[i], sB[i], bgClusters));
            double ratio = isFg ? (df / Math.Max(1.0, df + db)) : (db / Math.Max(1.0, df + db));
            colorPenalty[i] = (float)(ratio * 18.0);
        }

        ReadOnlySpan<int> dxs = [-1, 1, 0, 0];
        ReadOnlySpan<int> dys = [0, 0, -1, 1];
        byte oppositeSeed = targetSeed == 1 ? (byte)2 : (byte)1;

        while (pq.TryDequeue(out int cur, out float curD))
        {
            if (curD > dist[cur]) continue;
            int cx = cur % w, cy = cur / w;
            byte cR = sR[cur], cG = sG[cur], cB = sB[cur];

            for (int d = 0; d < 4; d++)
            {
                int nx = cx + dxs[d], ny = cy + dys[d];
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                int ni = ny * w + nx;
                if (seeds[ni] == oppositeSeed) continue;

                float grad = (float)Math.Sqrt(ColorDistSq(cR, cG, cB, sR[ni], sG[ni], sB[ni]));
                float nd = curD + 0.5f + grad * 1.15f + colorPenalty[ni] * 0.35f;
                if (nd < dist[ni])
                {
                    dist[ni] = nd;
                    pq.Enqueue(ni, nd);
                }
            }
        }
        return dist;
    }

    private static float[] EdgeAwareSmoothMatte(float[] src, byte[] sR, byte[] sG, byte[] sB, int w, int h, int passes)
    {
        float[] cur = src;
        var next = new float[w * h];
        for (int pass = 0; pass < passes; pass++)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int ci = y * w + x;
                    byte cR = sR[ci], cG = sG[ci], cB = sB[ci];
                    double sumW = 0, sumM = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = Math.Clamp(y + dy, 0, h - 1);
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = Math.Clamp(x + dx, 0, w - 1);
                            int ni = ny * w + nx;
                            double d2 = ColorDistSq(cR, cG, cB, sR[ni], sG[ni], sB[ni]);
                            double wt = Math.Exp(-d2 / (2.0 * 32.0 * 32.0));
                            sumW += wt;
                            sumM += wt * cur[ni];
                        }
                    }
                    next[ci] = (float)(sumW > 0 ? sumM / sumW : cur[ci]);
                }
            }
            (cur, next) = (next, cur);
        }
        return cur;
    }

    private static void ApplyMagicWandRemoval(byte[] px, int w, int h, double xNorm, double yNorm, int tolerance)
    {
        if (w < 2 || h < 2) return;
        int sx = Math.Clamp((int)Math.Round(xNorm * (w - 1)), 0, w - 1);
        int sy = Math.Clamp((int)Math.Round(yNorm * (h - 1)), 0, h - 1);
        int seedIdx = sy * w + sx;
        int seedOff = seedIdx * 4;
        if (px[seedOff + 3] == 0) return;

        byte tR = px[seedOff + 2], tG = px[seedOff + 1], tB = px[seedOff];
        double tolSq = Math.Pow(Math.Clamp(tolerance, 5, 95) * 2.55, 2);

        int n = w * h;
        var visited = new byte[n];
        var queue = new int[n];
        int qh = 0, qt = 0;
        visited[seedIdx] = 1;
        queue[qt++] = seedIdx;

        ReadOnlySpan<int> dxs = [-1, 1, 0, 0];
        ReadOnlySpan<int> dys = [0, 0, -1, 1];
        while (qh < qt)
        {
            int cur = queue[qh++];
            px[cur * 4 + 3] = 0;
            int cx = cur % w, cy = cur / w;
            for (int d = 0; d < 4; d++)
            {
                int nx = cx + dxs[d], ny = cy + dys[d];
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                int ni = ny * w + nx;
                if (visited[ni] != 0) continue;
                int nOff = ni * 4;
                if (px[nOff + 3] == 0) continue;
                if (ColorDistSq(tR, tG, tB, px[nOff + 2], px[nOff + 1], px[nOff]) <= tolSq)
                {
                    visited[ni] = 1;
                    queue[qt++] = ni;
                }
            }
        }
    }

    private static void ApplyManualBrushOverrides(byte[] px, byte[] origPx, int w, int h, IReadOnlyList<MaskStroke> strokes)
    {
        int minSide = Math.Min(w, h);
        foreach (MaskStroke st in strokes)
        {
            if (!st.IsHardManual || st.PointsNorm.Count == 0) continue;
            double rad = Math.Max(2.0, st.RadiusNorm * minSide);
            double innerRad = rad * 0.78;
            for (int k = 0; k < st.PointsNorm.Count; k++)
            {
                Point p0 = st.PointsNorm[k];
                Point p1 = k + 1 < st.PointsNorm.Count ? st.PointsNorm[k + 1] : p0;
                double x0 = p0.X * w, y0 = p0.Y * h;
                double x1 = p1.X * w, y1 = p1.Y * h;
                double len = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
                int steps = Math.Max(1, (int)Math.Ceiling(len / Math.Max(1.0, rad * 0.35)));
                for (int t = 0; t <= steps; t++)
                {
                    double cx = x0 + (x1 - x0) * (t / (double)steps);
                    double cy = y0 + (y1 - y0) * (t / (double)steps);
                    int bx0 = Math.Clamp((int)Math.Floor(cx - rad), 0, w - 1);
                    int bx1 = Math.Clamp((int)Math.Ceiling(cx + rad), 0, w - 1);
                    int by0 = Math.Clamp((int)Math.Floor(cy - rad), 0, h - 1);
                    int by1 = Math.Clamp((int)Math.Ceiling(cy + rad), 0, h - 1);
                    for (int py = by0; py <= by1; py++)
                    {
                        double dy = py - cy;
                        for (int px2 = bx0; px2 <= bx1; px2++)
                        {
                            double dist = Math.Sqrt((px2 - cx) * (px2 - cx) + dy * dy);
                            if (dist > rad) continue;
                            double soft = dist <= innerRad ? 1.0 : Math.Clamp((rad - dist) / Math.Max(0.5, rad - innerRad), 0.0, 1.0);
                            int off = (py * w + px2) * 4;
                            if (st.IsKeep)
                            {
                                px[off] = origPx[off];
                                px[off + 1] = origPx[off + 1];
                                px[off + 2] = origPx[off + 2];
                                px[off + 3] = (byte)Math.Max(px[off + 3], (int)Math.Round(origPx[off + 3] * soft));
                            }
                            else
                            {
                                px[off + 3] = (byte)Math.Round(px[off + 3] * (1.0 - soft));
                            }
                        }
                    }
                }
            }
        }
    }

    private static void ApplyUnsharpMask(byte[] px, int w, int h, double amount)
    {
        if (w < 3 || h < 3 || amount <= 0.01) return;
        byte[] copy = (byte[])px.Clone();
        double strength = amount * 1.45;
        int stride = w * 4;
        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                int off = y * stride + x * 4;
                if (copy[off + 3] == 0) continue;
                for (int c = 0; c < 3; c++)
                {
                    int blur = (
                        copy[off - stride - 4 + c] + 2 * copy[off - stride + c] + copy[off - stride + 4 + c] +
                        2 * copy[off - 4 + c] + 4 * copy[off + c] + 2 * copy[off + 4 + c] +
                        copy[off + stride - 4 + c] + 2 * copy[off + stride + c] + copy[off + stride + 4 + c]) / 16;
                    double sharpened = copy[off + c] + (copy[off + c] - blur) * strength;
                    px[off + c] = (byte)Math.Clamp(Math.Round(sharpened), 0, 255);
                }
            }
        }
    }

    private static void ApplyToneAndColor(byte[] px, int w, int h, int brightness, int contrast, PhotoColorMode colorMode, double opacity)
    {
        double bShift = brightness * 2.2;
        double cFactor = Math.Pow((100.0 + contrast) / 100.0, 2.0);
        double op = Math.Clamp(opacity, 0.1, 1.0);
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double v = ((i - 128.0) * cFactor) + 128.0 + bShift;
            lut[i] = (byte)Math.Clamp(Math.Round(v), 0, 255);
        }

        int len = w * h * 4;
        for (int i = 0; i < len; i += 4)
        {
            byte a = px[i + 3];
            if (a == 0) continue;
            byte b = lut[px[i]];
            byte g = lut[px[i + 1]];
            byte r = lut[px[i + 2]];

            if (colorMode == PhotoColorMode.Grayscale)
            {
                byte gray = (byte)Math.Clamp((r * 299 + g * 587 + b * 114) / 1000, 0, 255);
                r = g = b = gray;
            }
            else if (colorMode == PhotoColorMode.CrispBlackInk)
            {
                int gray = (r * 299 + g * 587 + b * 114) / 1000;
                byte ink = gray < 190 ? (byte)15 : (byte)255;
                r = g = b = ink;
                if (gray >= 225) a = 0;
            }

            px[i] = b; px[i + 1] = g; px[i + 2] = r;
            px[i + 3] = (byte)Math.Clamp(Math.Round(a * op), 0, 255);
        }
    }

    private static void SmoothEdgeAlpha(byte[] alpha, int w, int h, int passes)
    {
        var tmp = new byte[alpha.Length];
        for (int p = 0; p < passes; p++)
        {
            Buffer.BlockCopy(alpha, 0, tmp, 0, alpha.Length);
            for (int y = 1; y < h - 1; y++)
            {
                for (int x = 1; x < w - 1; x++)
                {
                    int i = y * w + x;
                    int a = tmp[i];
                    int minN = Math.Min(Math.Min(tmp[i - 1], tmp[i + 1]), Math.Min(tmp[i - w], tmp[i + w]));
                    int maxN = Math.Max(Math.Max(tmp[i - 1], tmp[i + 1]), Math.Max(tmp[i - w], tmp[i + w]));
                    if (minN == maxN) continue;
                    int avg = (tmp[i - w - 1] + 2 * tmp[i - w] + tmp[i - w + 1] +
                               2 * tmp[i - 1] + 4 * a + 2 * tmp[i + 1] +
                               tmp[i + w - 1] + 2 * tmp[i + w] + tmp[i + w + 1]) / 16;
                    alpha[i] = (byte)avg;
                }
            }
        }
    }

    private static void DefringeEdgeColors(byte[] px, int w, int h)
    {
        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                int off = (y * w + x) * 4;
                byte a = px[off + 3];
                if (a is 0 or >= 235) continue;
                int sumR = 0, sumG = 0, sumB = 0, cnt = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nOff = ((y + dy) * w + (x + dx)) * 4;
                        if (px[nOff + 3] >= 220)
                        {
                            sumB += px[nOff]; sumG += px[nOff + 1]; sumR += px[nOff + 2]; cnt++;
                        }
                    }
                }
                if (cnt > 0)
                {
                    px[off] = (byte)(sumB / cnt);
                    px[off + 1] = (byte)(sumG / cnt);
                    px[off + 2] = (byte)(sumR / cnt);
                }
            }
        }
    }

    private static void SampleIfOpaque(byte[] px, int x, int y, int w, List<(byte R, byte G, byte B)> dst)
    {
        int off = (y * w + x) * 4;
        if (px[off + 3] > 200) dst.Add((px[off + 2], px[off + 1], px[off]));
    }

    private static List<(byte R, byte G, byte B)> ClusterColors(List<(byte R, byte G, byte B)> samples, int maxClusters, double mergeDistSq)
    {
        var sums = new List<(long R, long G, long B, int Count)>();
        int step = Math.Max(1, samples.Count / 600);
        for (int i = 0; i < samples.Count; i += step)
        {
            var (r, g, b) = samples[i];
            int best = -1;
            double bestD = mergeDistSq;
            for (int c = 0; c < sums.Count; c++)
            {
                var s = sums[c];
                double d = ColorDistSq(r, g, b, (byte)(s.R / s.Count), (byte)(s.G / s.Count), (byte)(s.B / s.Count));
                if (d < bestD) { bestD = d; best = c; }
            }
            if (best >= 0)
            {
                var s = sums[best];
                sums[best] = (s.R + r, s.G + g, s.B + b, s.Count + 1);
            }
            else if (sums.Count < maxClusters)
            {
                sums.Add((r, g, b, 1));
            }
        }
        return sums.OrderByDescending(s => s.Count).Select(s => ((byte)(s.R / s.Count), (byte)(s.G / s.Count), (byte)(s.B / s.Count))).ToList();
    }

    private static double MinColorDistSq(byte r, byte g, byte b, List<(byte R, byte G, byte B)> clusters)
    {
        double best = double.MaxValue;
        for (int i = 0; i < clusters.Count; i++)
        {
            var c = clusters[i];
            double d = ColorDistSq(r, g, b, c.R, c.G, c.B);
            if (d < best) best = d;
        }
        return best;
    }

    private static double ColorDistSq(byte r1, byte g1, byte b1, byte r2, byte g2, byte b2)
    {
        int rMean = (r1 + r2) >> 1;
        int dr = r1 - r2;
        int dg = g1 - g2;
        int db = b1 - b2;
        return (((512 + rMean) * dr * dr) >> 8) + 4 * dg * dg + (((767 - rMean) * db * db) >> 8);
    }

    private static BitmapSource EnsureBgra32(BitmapSource src)
    {
        if (src.Format == PixelFormats.Bgra32) return src;
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        conv.Freeze();
        return conv;
    }
}
