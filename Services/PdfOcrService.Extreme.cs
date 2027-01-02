using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

internal readonly record struct ExtremeScanDiagnostics(
    bool IsExtreme,
    bool HasInvertedRegions,
    bool HasChromaticBackgroundOrInk,
    bool HasSevereLowContrast,
    double MaxChromaDelta);

public static partial class PdfOcrService
{
    /// <summary>
    /// Enumerates all available offline OCR language packs across both Windows WinRT OCR
    /// and any Tesseract 5.5 *.traineddata models dropped into tessdata/.
    /// </summary>
    public static List<(string Tag, string DisplayName)> GetAllAvailableMultilingualPacks()
    {
        var list = GetLanguageChoices();
        var seenTags = new HashSet<string>(list.Select(x => x.Tag), StringComparer.OrdinalIgnoreCase);

        try
        {
            string tessDir = GetTessdataDirectory();
            if (Directory.Exists(tessDir))
            {
                foreach (string file in Directory.EnumerateFiles(tessDir, "*.traineddata"))
                {
                    string code = Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrWhiteSpace(code) || code.Equals("osd", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (code.Equals("hin", StringComparison.OrdinalIgnoreCase) || code.Equals("eng", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string tag = $"tess:{code.ToLowerInvariant()}";
                    if (seenTags.Add(tag))
                        list.Add((tag, $"Offline Tesseract Model ({code.ToUpperInvariant()})"));
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OCR", "Multilingual tessdata scan skipped", ex.Message);
        }

        return list;
    }

    /// <summary>
    /// Fast diagnostic pass detecting extreme visual conditions that defeat standard luminance OCR:
    /// inverted light-on-dark banners, iso-luminant colored ink on colored paper, or severe uneven shadow/fade.
    /// </summary>
    internal static ExtremeScanDiagnostics AnalyzeExtremeScanCondition(byte[] rawBgra, int w, int h)
    {
        if (rawBgra is null || rawBgra.Length < w * h * 4 || w < 16 || h < 16)
            return new ExtremeScanDiagnostics(false, false, false, false, 0);

        int stride = w * 4;
        int cell = Math.Clamp(Math.Min(w, h) / 14, 24, 96);
        int gw = (w + cell - 1) / cell;
        int gh = (h + cell - 1) / cell;

        int invertedCells = 0;
        int chromaticInkCells = 0;
        int totalCells = gw * gh;
        int minCellLum = 255, maxCellLum = 0;
        double maxChroma = 0;

        for (int gy = 0; gy < gh; gy++)
        {
            int y0 = gy * cell, y1 = Math.Min(h, y0 + cell);
            for (int gx = 0; gx < gw; gx++)
            {
                int x0 = gx * cell, x1 = Math.Min(w, x0 + cell);
                long sumR = 0, sumG = 0, sumB = 0;
                int cnt = 0;
                for (int y = y0; y < y1; y += 3)
                {
                    int rOff = y * stride;
                    for (int x = x0; x < x1; x += 3)
                    {
                        int o = rOff + x * 4;
                        sumB += rawBgra[o];
                        sumG += rawBgra[o + 1];
                        sumR += rawBgra[o + 2];
                        cnt++;
                    }
                }
                if (cnt == 0) continue;
                int bgR = (int)(sumR / cnt);
                int bgG = (int)(sumG / cnt);
                int bgB = (int)(sumB / cnt);
                int bgLum = (bgR * 77 + bgG * 150 + bgB * 29) >> 8;
                if (bgLum < minCellLum) minCellLum = bgLum;
                if (bgLum > maxCellLum) maxCellLum = bgLum;

                int brightOnDark = 0;
                int chromaOnlyInk = 0;
                for (int y = y0; y < y1; y += 2)
                {
                    int rOff = y * stride;
                    for (int x = x0; x < x1; x += 2)
                    {
                        int o = rOff + x * 4;
                        int b = rawBgra[o], g = rawBgra[o + 1], r = rawBgra[o + 2];
                        int lum = (r * 77 + g * 150 + b * 29) >> 8;

                        if (bgLum < 120 && lum - bgLum >= 48)
                            brightOnDark++;

                        int dLum = Math.Abs(lum - bgLum);
                        double cDist = RedmeanColorDistance(r, g, b, bgR, bgG, bgB);
                        if (cDist > maxChroma) maxChroma = cDist;
                        // Iso-luminant colored text on colored background: high color delta but weak luminance delta
                        if (cDist >= 34.0 && dLum < 26)
                            chromaOnlyInk++;
                    }
                }

                int sampleArea = Math.Max(1, ((y1 - y0 + 1) / 2) * ((x1 - x0 + 1) / 2));
                if (bgLum < 120 && brightOnDark >= Math.Max(6, sampleArea / 60))
                    invertedCells++;
                if (chromaOnlyInk >= Math.Max(6, sampleArea / 65))
                    chromaticInkCells++;
            }
        }

        bool hasInverted = invertedCells >= Math.Max(1, totalCells / 50);
        bool hasChromatic = chromaticInkCells >= Math.Max(1, totalCells / 45);
        bool hasSevereGradient = (maxCellLum - minCellLum) >= 75;
        bool isExtreme = hasInverted || hasChromatic || (hasSevereGradient && maxChroma >= 45.0);
        return new ExtremeScanDiagnostics(isExtreme, hasInverted, hasChromatic, hasSevereGradient, maxChroma);
    }

    private static double RedmeanColorDistance(int r1, int g1, int b1, int r2, int g2, int b2)
    {
        double rMean = (r1 + r2) * 0.5;
        double dr = r1 - r2;
        double dg = g1 - g2;
        double db = b1 - b2;
        double wR = 2.0 + rMean / 256.0;
        double wB = 2.0 + (255.0 - rMean) / 256.0;
        return Math.Sqrt((wR * dr * dr + 4.0 * dg * dg + wB * db * db) / 9.0);
    }

    /// <summary>
    /// Polarity-agnostic, color-channel-separating extreme OCR preprocessor:
    /// converts ANY ink color on ANY background color (white-on-navy, red-on-green, blue-on-yellow,
    /// yellow-on-black, faded gray-on-shadow) into crisp dark ink on pure white paper using
    /// per-cell dominant RGB estimation + O(W*H) integral-image Sauvola local adaptive contrast.
    /// </summary>
    internal static (byte[] BgraPixels, int Width, int Height, bool HasMeaningfulInk, ExtremeScanDiagnostics Diag)
        PreprocessExtremeColorAgnostic(BitmapSource bmp)
    {
        var bgra = bmp.Format == PixelFormats.Bgra32 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int stride = w * 4;
        byte[] raw = new byte[stride * h];
        bgra.CopyPixels(raw, stride, 0);
        if (w < 8 || h < 8)
            return (raw, w, h, false, new ExtremeScanDiagnostics(false, false, false, false, 0));

        ExtremeScanDiagnostics diag = AnalyzeExtremeScanCondition(raw, w, h);
        (byte[] outPx, bool hasInk) = BuildColorAgnosticInkMap(raw, w, h);
        return (outPx, w, h, hasInk, diag);
    }

    internal static (byte[] BgraPixels, bool HasMeaningfulInk) BuildColorAgnosticInkMap(byte[] rawBgra, int w, int h)
    {
        int stride = w * 4;
        int cell = Math.Clamp(Math.Min(w, h) / 14, 20, 80);
        int gw = (w + cell - 1) / cell;
        int gh = (h + cell - 1) / cell;

        byte[] bgRGrid = new byte[gw * gh];
        byte[] bgGGrid = new byte[gw * gh];
        byte[] bgBGrid = new byte[gw * gh];

        // 16-bin per-channel mode picks the dominant background color in each cell, immune to text strokes of any polarity.
        int[] binR = new int[16], binG = new int[16], binB = new int[16];
        long[] sumBinR = new long[16], sumBinG = new long[16], sumBinB = new long[16];

        for (int gy = 0; gy < gh; gy++)
        {
            int y0 = gy * cell, y1 = Math.Min(h, y0 + cell);
            for (int gx = 0; gx < gw; gx++)
            {
                int x0 = gx * cell, x1 = Math.Min(w, x0 + cell);
                Array.Clear(binR); Array.Clear(binG); Array.Clear(binB);
                Array.Clear(sumBinR); Array.Clear(sumBinG); Array.Clear(sumBinB);

                for (int y = y0; y < y1; y += 2)
                {
                    int rOff = y * stride;
                    for (int x = x0; x < x1; x += 2)
                    {
                        int o = rOff + x * 4;
                        byte b = rawBgra[o], g = rawBgra[o + 1], r = rawBgra[o + 2];
                        int br = r >> 4, bg = g >> 4, bb = b >> 4;
                        binR[br]++; sumBinR[br] += r;
                        binG[bg]++; sumBinG[bg] += g;
                        binB[bb]++; sumBinB[bb] += b;
                    }
                }

                static byte DominantChannel(int[] counts, long[] sums)
                {
                    int bestIdx = 15, bestCnt = -1;
                    for (int i = 0; i < 16; i++)
                    {
                        if (counts[i] > bestCnt) { bestCnt = counts[i]; bestIdx = i; }
                    }
                    return bestCnt > 0 ? (byte)Math.Clamp(sums[bestIdx] / bestCnt, 0, 255) : (byte)255;
                }

                int cIdx = gy * gw + gx;
                bgRGrid[cIdx] = DominantChannel(binR, sumBinR);
                bgGGrid[cIdx] = DominantChannel(binG, sumBinG);
                bgBGrid[cIdx] = DominantChannel(binB, sumBinB);
            }
        }

        // Compute perceptual distance from local background RGB for every pixel + integral image for adaptive local floor
        byte[] distMap = new byte[w * h];
        long[] integral = new long[(w + 1) * (h + 1)];
        int iw = w + 1;
        double invCell = 1.0 / cell;

        for (int y = 0; y < h; y++)
        {
            double fy = (y + 0.5) * invCell - 0.5;
            int gy0 = Math.Clamp((int)Math.Floor(fy), 0, gh - 1);
            int gy1 = Math.Min(gh - 1, gy0 + 1);
            double wy = Math.Clamp(fy - gy0, 0.0, 1.0);
            int row0 = gy0 * gw, row1 = gy1 * gw;

            int rOff = y * stride;
            int dOff = y * w;
            long rowAcc = 0;
            int intRow = (y + 1) * iw;
            int prevRow = y * iw;

            for (int x = 0; x < w; x++)
            {
                double fx = (x + 0.5) * invCell - 0.5;
                int gx0 = Math.Clamp((int)Math.Floor(fx), 0, gw - 1);
                int gx1 = Math.Min(gw - 1, gx0 + 1);
                double wx = Math.Clamp(fx - gx0, 0.0, 1.0);

                double w00 = (1.0 - wx) * (1.0 - wy);
                double w10 = wx * (1.0 - wy);
                double w01 = (1.0 - wx) * wy;
                double w11 = wx * wy;

                int i00 = row0 + gx0, i10 = row0 + gx1, i01 = row1 + gx0, i11 = row1 + gx1;
                int bgR = (int)(bgRGrid[i00] * w00 + bgRGrid[i10] * w10 + bgRGrid[i01] * w01 + bgRGrid[i11] * w11);
                int bgG = (int)(bgGGrid[i00] * w00 + bgGGrid[i10] * w10 + bgGGrid[i01] * w01 + bgGGrid[i11] * w11);
                int bgB = (int)(bgBGrid[i00] * w00 + bgBGrid[i10] * w10 + bgBGrid[i01] * w01 + bgBGrid[i11] * w11);

                int o = rOff + x * 4;
                double d = RedmeanColorDistance(rawBgra[o + 2], rawBgra[o + 1], rawBgra[o], bgR, bgG, bgB);
                byte db = (byte)Math.Clamp((int)Math.Round(d * 1.45), 0, 255);
                distMap[dOff + x] = db;
                rowAcc += db;
                integral[intRow + x + 1] = integral[prevRow + x + 1] + rowAcc;
            }
        }

        // Convert distance map into crisp anti-aliased dark-ink-on-white BGRA using local adaptive baseline subtraction
        byte[] outPx = new byte[stride * h];
        int halfWin = Math.Clamp(Math.Min(w, h) / 36, 10, 28);
        int inkPixels = 0;

        for (int y = 0; y < h; y++)
        {
            int y1 = Math.Max(0, y - halfWin);
            int y2 = Math.Min(h, y + halfWin + 1);
            int rOff = y * stride;
            int dOff = y * w;
            int intY1 = y1 * iw;
            int intY2 = y2 * iw;

            for (int x = 0; x < w; x++)
            {
                int x1 = Math.Max(0, x - halfWin);
                int x2 = Math.Min(w, x + halfWin + 1);
                long sum = integral[intY2 + x2] - integral[intY1 + x2] - integral[intY2 + x1] + integral[intY1 + x1];
                int localMean = (int)(sum / Math.Max(1, (x2 - x1) * (y2 - y1)));

                int rawDist = distMap[dOff + x];
                int floor = Math.Clamp(localMean + 10, 18, 52);
                byte gray;
                if (rawDist <= floor)
                {
                    gray = 255;
                }
                else
                {
                    double strength = Math.Clamp((rawDist - floor) / 56.0, 0.0, 1.0);
                    gray = (byte)Math.Clamp(Math.Round((1.0 - Math.Pow(strength, 0.85)) * 255.0), 0, 255);
                    if (gray < 150) inkPixels++;
                }

                int o = rOff + x * 4;
                outPx[o] = gray;
                outPx[o + 1] = gray;
                outPx[o + 2] = gray;
                outPx[o + 3] = 255;
            }
        }

        bool hasInk = inkPixels >= Math.Max(18, (int)(w * h * 0.0004));
        return (outPx, hasInk);
    }

    internal readonly record struct CroppedRescueStrip(byte[] Pixels, int OffsetX, int OffsetY, int Width, int Height);

    /// <summary>
    /// Isolates ONLY inverted dark banner/header regions (light text on dark background), tightly
    /// cropped to the dark-region bounding box so OCR scans a tiny strip instead of the full page.
    /// </summary>
    internal static CroppedRescueStrip? BuildInvertedBannerRescueBgra(byte[] rawBgra, int w, int h)
    {
        if (rawBgra is null || rawBgra.Length < w * h * 4 || w < 16 || h < 16) return null;
        int stride = w * 4;
        int cell = Math.Clamp(Math.Min(w, h) / 16, 16, 64);
        int gw = (w + cell - 1) / cell;
        int gh = (h + cell - 1) / cell;

        bool[] darkCell = new bool[gw * gh];
        int darkCellCount = 0;
        int minGx = gw, maxGx = -1, minGy = gh, maxGy = -1;
        for (int gy = 0; gy < gh; gy++)
        {
            int y0 = gy * cell, y1 = Math.Min(h, y0 + cell);
            for (int gx = 0; gx < gw; gx++)
            {
                int x0 = gx * cell, x1 = Math.Min(w, x0 + cell);
                long lumSum = 0;
                int cnt = 0;
                for (int y = y0; y < y1; y += 2)
                {
                    int rOff = y * stride;
                    for (int x = x0; x < x1; x += 2)
                    {
                        int o = rOff + x * 4;
                        lumSum += (rawBgra[o + 2] * 77 + rawBgra[o + 1] * 150 + rawBgra[o] * 29) >> 8;
                        cnt++;
                    }
                }
                if (cnt > 0 && (lumSum / cnt) < 122)
                {
                    darkCell[gy * gw + gx] = true;
                    darkCellCount++;
                    if (gx < minGx) minGx = gx;
                    if (gx > maxGx) maxGx = gx;
                    if (gy < minGy) minGy = gy;
                    if (gy > maxGy) maxGy = gy;
                }
            }
        }
        if (darkCellCount == 0 || maxGx < minGx || maxGy < minGy) return null;

        int pad = 8;
        int rx0 = Math.Max(0, minGx * cell - pad);
        int ry0 = Math.Max(0, minGy * cell - pad);
        int rx1 = Math.Min(w, (maxGx + 1) * cell + pad);
        int ry1 = Math.Min(h, (maxGy + 1) * cell + pad);
        int rw = rx1 - rx0;
        int rh = ry1 - ry0;
        if (rw < 16 || rh < 12) return null;

        int dstStride = rw * 4;
        byte[] inv = new byte[dstStride * rh];
        Array.Fill(inv, (byte)255);
        int inkPx = 0;
        for (int y = 0; y < rh; y++)
        {
            int srcY = ry0 + y;
            int gy = Math.Min(gh - 1, srcY / cell);
            int srcRow = srcY * stride;
            int dstRow = y * dstStride;
            for (int x = 0; x < rw; x++)
            {
                int srcX = rx0 + x;
                int gx = Math.Min(gw - 1, srcX / cell);
                if (!darkCell[gy * gw + gx]) continue;
                int so = srcRow + srcX * 4;
                int lum = (rawBgra[so + 2] * 77 + rawBgra[so + 1] * 150 + rawBgra[so] * 29) >> 8;
                byte inverted = (byte)Math.Clamp(255 - lum, 0, 255);
                byte clean = inverted >= 145 ? (byte)255 : (byte)Math.Clamp((inverted * 255) / 145, 0, 255);
                if (clean < 140) inkPx++;
                int doff = dstRow + x * 4;
                inv[doff] = clean;
                inv[doff + 1] = clean;
                inv[doff + 2] = clean;
                inv[doff + 3] = 255;
            }
        }
        return inkPx >= 24 ? new CroppedRescueStrip(inv, rx0, ry0, rw, rh) : null;
    }

    /// <summary>
    /// Refines OCR word bounding boxes so they strictly hug each word's glyphs and NEVER bleed into
    /// adjacent words: (1) splits label:value glued tokens (e.g., PAN:ABCPE1234F -> PAN: + ABCPE1234F),
    /// (2) trims empty whitespace padding using the normalized ink map, and
    /// (3) resolves horizontal overlap between adjacent same-line boxes at the exact minimum-ink valley.
    /// </summary>
    internal static List<OcrWordBox> RefineAndIsolateWordBoxes(
        IReadOnlyList<OcrWordBox> rawWords,
        byte[]? normalizedBgra,
        int pxW,
        int pxH)
    {
        if (rawWords.Count == 0) return [];
        bool hasImg = normalizedBgra is not null && normalizedBgra.Length >= pxW * pxH * 4 && pxW > 4 && pxH > 4;

        var expanded = new List<OcrWordBox>(rawWords.Count + 8);
        foreach (OcrWordBox w in rawWords)
        {
            if (string.IsNullOrWhiteSpace(w.Text) || w.Width <= 0.5 || w.Height <= 0.5) continue;
            SplitGluedWordBoxInto(w, normalizedBgra, pxW, pxH, hasImg, expanded);
        }

        if (hasImg)
        {
            for (int i = 0; i < expanded.Count; i++)
                expanded[i] = TrimWordBoxToInk(expanded[i], normalizedBgra!, pxW, pxH);
        }

        List<OcrWordBox> ordered = SortWordsIntoReadingOrder(expanded);
        for (int i = 1; i < ordered.Count; i++)
        {
            OcrWordBox prev = ordered[i - 1];
            OcrWordBox cur = ordered[i];
            double midPrev = prev.Y + prev.Height * 0.5;
            double midCur = cur.Y + cur.Height * 0.5;
            double minH = Math.Min(prev.Height, cur.Height);
            if (Math.Abs(midPrev - midCur) > Math.Max(4.0, minH * 0.55)) continue;

            double prevRight = prev.X + prev.Width;
            if (prevRight <= cur.X + 0.5) continue;
            if (cur.X < prev.X + 2.0) continue;

            double overlapL = cur.X;
            double overlapR = Math.Min(prevRight, cur.X + cur.Width - 2.0);
            if (overlapR <= overlapL + 0.5) continue;

            double splitX = hasImg
                ? FindMinInkColumnX(normalizedBgra!, pxW, pxH, overlapL, overlapR, Math.Min(prev.Y, cur.Y), Math.Max(prev.Y + prev.Height, cur.Y + cur.Height))
                : (overlapL + overlapR) * 0.5;

            double newPrevW = Math.Max(2.0, splitX - 0.5 - prev.X);
            double newCurX = Math.Min(cur.X + cur.Width - 2.0, splitX + 0.5);
            double newCurW = Math.Max(2.0, (cur.X + cur.Width) - newCurX);

            ordered[i - 1] = prev with { Width = newPrevW };
            ordered[i] = cur with { X = newCurX, Width = newCurW };
        }

        return ordered;
    }

    internal static void SplitGluedWordBoxInto(
        OcrWordBox word,
        byte[]? normalizedBgra,
        int pxW,
        int pxH,
        bool hasImg,
        List<OcrWordBox> target)
    {
        string txt = word.Text.Trim();
        if (txt.Length < 5 || word.Turn != 0)
        {
            target.Add(word with { Text = txt });
            return;
        }

        if (txt.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            txt.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            txt.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            target.Add(word with { Text = txt });
            return;
        }

        int splitIdx = -1;
        for (int i = 1; i < txt.Length - 2; i++)
        {
            char c = txt[i];
            if (c is not (':' or '=' or '|')) continue;
            if (c == ':' && char.IsDigit(txt[i - 1]) && char.IsDigit(txt[i + 1])) continue;
            string leftPart = txt[..(i + 1)];
            string rightPart = txt[(i + 1)..].TrimStart();
            if (rightPart.Length < 3) continue;
            if (leftPart.Any(char.IsLetter))
            {
                splitIdx = i;
                break;
            }
        }

        if (splitIdx < 0)
        {
            target.Add(word with { Text = txt });
            return;
        }

        string leftTok = txt[..(splitIdx + 1)];
        string rightTok = txt[(splitIdx + 1)..].TrimStart();
        double propRatio = (splitIdx + 1.0) / txt.Length;
        double estSplitX = word.X + word.Width * propRatio;

        double splitX = estSplitX;
        if (hasImg && normalizedBgra is not null && word.Width >= 14.0)
        {
            double searchSpan = Math.Max(3.0, word.Width * 0.12);
            double sL = Math.Max(word.X + 2.0, estSplitX - searchSpan);
            double sR = Math.Min(word.X + word.Width - 2.0, estSplitX + searchSpan);
            if (sR > sL + 1.0)
                splitX = FindMinInkColumnX(normalizedBgra, pxW, pxH, sL, sR, word.Y, word.Y + word.Height);
        }

        double leftW = Math.Max(2.0, splitX - word.X);
        double rightX = Math.Min(word.X + word.Width - 2.0, splitX + 0.5);
        double rightW = Math.Max(2.0, (word.X + word.Width) - rightX);

        target.Add(new OcrWordBox(leftTok, word.X, word.Y, leftW, word.Height, 0, word.Confidence));
        SplitGluedWordBoxInto(new OcrWordBox(rightTok, rightX, word.Y, rightW, word.Height, 0, word.Confidence), normalizedBgra, pxW, pxH, hasImg, target);
    }

    private static OcrWordBox TrimWordBoxToInk(OcrWordBox wb, byte[] bgra, int pxW, int pxH)
    {
        if (pxW <= 0 || pxH <= 0 || bgra is null || bgra.Length < pxW * pxH * 4) return wb;
        int x0 = Math.Clamp((int)Math.Floor(wb.X), 0, pxW - 1);
        int y0 = Math.Clamp((int)Math.Floor(wb.Y), 0, pxH - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(wb.X + wb.Width), x0 + 1, pxW);
        int y1 = Math.Clamp((int)Math.Ceiling(wb.Y + wb.Height), y0 + 1, pxH);
        int bw = x1 - x0;
        int bh = y1 - y0;
        if (bw < 6 || bh < 6) return wb;

        int stride = pxW * 4;
        int minX = x1, maxX = x0 - 1, minY = y1, maxY = y0 - 1;
        int Dark(int y)
        {
            int n = 0;
            for (int x = x0, o = y * stride + x0 * 4; x < x1; x++, o += 4) if (bgra[o] < 210 || bgra[o + 1] < 210 || bgra[o + 2] < 210) n++;
            return n;
        }
        // The line of a table above or below the word is not part of it: it crosses the whole box, and there is white between it and the letters
        int from = y0, to = y1;
        for (int y = y0, rule = -1; y < y0 + bh * 0.35; y++)
        {
            int n = Dark(y);
            if (n >= bw * 0.92) rule = y;
            else if (n == 0 && rule >= 0) { from = y; break; }
            else if (n > 0 && rule >= 0 && n < bw * 0.5) break;
        }
        for (int y = y1 - 1, rule = -1; y > y1 - 1 - bh * 0.35; y--)
        {
            int n = Dark(y);
            if (n >= bw * 0.92) rule = y;
            else if (n == 0 && rule >= 0) { to = y + 1; break; }
            else if (n > 0 && rule >= 0 && n < bw * 0.5) break;
        }
        for (int y = from; y < to; y++)
        {
            int rOff = y * stride;
            for (int x = x0; x < x1; x++)
            {
                int o = rOff + x * 4;
                if (bgra[o] < 210 || bgra[o + 1] < 210 || bgra[o + 2] < 210)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX <= minX || maxY <= minY) return wb;

        int padX = 1, padY = 1;
        int tx0 = Math.Max(x0, minX - padX);
        int tx1 = Math.Min(x1, maxX + 1 + padX);
        int ty0 = Math.Max(y0, minY - padY);
        int ty1 = Math.Min(y1, maxY + 1 + padY);
        int nw = tx1 - tx0;
        int nh = ty1 - ty0;

        if (nw < bw * 0.50 || nh < bh * 0.50) return wb;
        return wb with { X = tx0, Y = ty0, Width = nw, Height = nh };
    }

    private static double FindMinInkColumnX(byte[] bgra, int pxW, int pxH, double xStart, double xEnd, double yStart, double yEnd)
    {
        if (pxW <= 0 || pxH <= 0 || bgra is null || bgra.Length < pxW * pxH * 4) return (xStart + xEnd) * 0.5;
        int x0 = Math.Clamp((int)Math.Floor(xStart), 0, pxW - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(xEnd), x0, pxW - 1);
        int y0 = Math.Clamp((int)Math.Floor(yStart), 0, pxH - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(yEnd), y0 + 1, pxH);
        int stride = pxW * 4;

        int bestX = (x0 + x1) / 2;
        long bestInk = long.MaxValue;
        for (int x = x0; x <= x1; x++)
        {
            long ink = 0;
            for (int y = y0; y < y1; y++)
            {
                int o = y * stride + x * 4;
                int lum = (bgra[o + 2] * 77 + bgra[o + 1] * 150 + bgra[o] * 29) >> 8;
                ink += (255 - lum);
            }
            if (ink < bestInk)
            {
                bestInk = ink;
                bestX = x;
            }
        }
        return bestX;
    }

    private static List<OcrWordBox> MergeRecoveredWordBoxes(IReadOnlyList<OcrWordBox> primary, IReadOnlyList<OcrWordBox> secondary)
    {
        if (secondary.Count == 0) return [.. primary];
        if (primary.Count == 0) return SortWordsIntoReadingOrder([.. secondary]);

        var merged = new List<OcrWordBox>(primary);
        foreach (OcrWordBox cand in secondary)
        {
            int overlapIdx = -1;
            double maxOv = 0;
            for (int i = 0; i < merged.Count; i++)
            {
                double ov = WordBoxOverlapFraction(cand, merged[i]);
                if (ov > maxOv) { maxOv = ov; overlapIdx = i; }
            }
            if (maxOv < 0.30)
            {
                merged.Add(cand);
            }
            else if (overlapIdx >= 0)
            {
                int candScore = ScoreSingleWord(cand.Text);
                int prevScore = ScoreSingleWord(merged[overlapIdx].Text);
                if (candScore > prevScore + 2)
                    merged[overlapIdx] = cand;
            }
        }
        return SortWordsIntoReadingOrder(merged);
    }

    private static int ScoreSingleWord(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        int good = 0, bad = 0;
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c) || c is >= '\u0900' and <= '\u097F') good++;
            else if (c is not ('.' or ',' or '-' or '/' or ':' or '@' or '(' or ')')) bad++;
        }
        return good * 2 - bad * 3;
    }
}
