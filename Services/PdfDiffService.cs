using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

public sealed record PdfPageDiffResult(
    int PageIndex,
    bool HasDifferences,
    double ChangedPixelPercent,
    List<string> RemovedLines,
    List<string> AddedLines,
    BitmapSource LeftImage,
    BitmapSource RightImage,
    BitmapSource DiffOverlayImage);

public sealed record RevisionForensicReport(
    bool ShadowTamperDetected,
    int PagesCompared,
    List<int> TamperedPages,
    double MaxOutsideChangePercent,
    string Summary);

public enum PdfDiffPageKind { Matched, Modified, Inserted, Deleted }

public sealed record PdfDiffPageAlignment(
    int SlotIndex,
    int LeftPageIndex,
    int RightPageIndex,
    PdfDiffPageKind Kind);

public sealed record PdfDiffSummary(
    int TotalPagesCompared,
    int PagesWithChanges,
    List<int> ChangedPageIndices,
    int TotalAddedLines,
    int TotalRemovedLines,
    List<PdfDiffPageAlignment>? Alignments = null,
    int InsertedPages = 0,
    int DeletedPages = 0);

public static class PdfDiffService
{
    /// <summary>
    /// Computes LCS page alignment between two PDFs so inserting or deleting a page near the front
    /// does not cascade false diffs across every remaining page.
    /// </summary>
    public static List<PdfDiffPageAlignment> AlignPages(PdfEngine left, PdfEngine right, List<PdfFormFieldInfo>? formsL = null, List<PdfFormFieldInfo>? formsR = null)
    {
        int n = left.PageCount, m = right.PageCount;
        var alignments = new List<PdfDiffPageAlignment>();
        if (n == 0 && m == 0) return alignments;

        string[] fpL = new string[n];
        string[] fpR = new string[m];
        for (int i = 0; i < n; i++)
            fpL[i] = BuildPageFingerprint(left, i, formsL);
        for (int j = 0; j < m; j++)
            fpR[j] = BuildPageFingerprint(right, j, formsR);

        if (n <= 250 && m <= 250 && (n != m || fpL.Zip(fpR).Count(p => p.First != p.Second) >= 2))
        {
            int[,] dp = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
            {
                for (int j = m - 1; j >= 0; j--)
                {
                    if (fpL[i] == fpR[j] && fpL[i].Length > 0)
                        dp[i, j] = dp[i + 1, j + 1] + 1;
                    else
                        dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }

            int a = 0, b = 0, slot = 0;
            while (a < n || b < m)
            {
                if (a < n && b < m && fpL[a] == fpR[b] && fpL[a].Length > 0)
                {
                    alignments.Add(new PdfDiffPageAlignment(slot++, a, b, PdfDiffPageKind.Matched));
                    a++; b++;
                }
                else
                {
                    int gapA = a, gapB = b;
                    while (gapA < n || gapB < m)
                    {
                        if (gapA < n && gapB < m && fpL[gapA] == fpR[gapB] && fpL[gapA].Length > 0) break;
                        if (gapA < n && (gapB == m || dp[gapA + 1, gapB] >= dp[gapA, gapB + 1])) gapA++;
                        else gapB++;
                    }
                    int lenA = gapA - a, lenB = gapB - b;
                    int paired = Math.Min(lenA, lenB);
                    for (int k = 0; k < paired; k++)
                        alignments.Add(new PdfDiffPageAlignment(slot++, a + k, b + k, PdfDiffPageKind.Modified));
                    for (int k = paired; k < lenA; k++)
                        alignments.Add(new PdfDiffPageAlignment(slot++, a + k, -1, PdfDiffPageKind.Deleted));
                    for (int k = paired; k < lenB; k++)
                        alignments.Add(new PdfDiffPageAlignment(slot++, -1, b + k, PdfDiffPageKind.Inserted));
                    a = gapA; b = gapB;
                }
            }
            return alignments;
        }

        int maxP = Math.Max(n, m);
        for (int p = 0; p < maxP; p++)
        {
            int lp = p < n ? p : -1;
            int rp = p < m ? p : -1;
            var kind = lp < 0 ? PdfDiffPageKind.Inserted : rp < 0 ? PdfDiffPageKind.Deleted : (fpL[lp] == fpR[rp] ? PdfDiffPageKind.Matched : PdfDiffPageKind.Modified);
            alignments.Add(new PdfDiffPageAlignment(p, lp, rp, kind));
        }
        return alignments;
    }

    private static string BuildPageFingerprint(PdfEngine eng, int pageIdx, List<PdfFormFieldInfo>? forms)
    {
        string txt = GetComparablePageText(eng, pageIdx, forms);
        string norm = string.Join("\n", NormalizeLines(txt));
        PdfPageSize sz = eng.PageSizes[pageIdx];
        if (norm.Length == 0)
        {
            ulong dhash = ComputeFastPageDhash(eng, pageIdx);
            return $"IMG:{Math.Round(sz.WidthPt)}x{Math.Round(sz.HeightPt)}:{dhash:X16}";
        }
        return $"{Math.Round(sz.WidthPt)}x{Math.Round(sz.HeightPt)}|{norm}";
    }

    private static ulong ComputeFastPageDhash(PdfEngine eng, int pageIdx)
    {
        try
        {
            BitmapSource bmp = eng.RenderPage(pageIdx, 9, 8, rotationSteps: 0, dpi: 36, forPrint: false, lcdText: false);
            byte[] px = CopyPaddedBgra(bmp, 9, 8);
            ulong hash = 0;
            int bit = 0;
            for (int y = 0; y < 8; y++)
            {
                int row = y * 9 * 4;
                for (int x = 0; x < 8; x++)
                {
                    int o1 = row + x * 4;
                    int o2 = o1 + 4;
                    int l1 = px[o1 + 2] * 30 + px[o1 + 1] * 59 + px[o1] * 11;
                    int l2 = px[o2 + 2] * 30 + px[o2 + 1] * 59 + px[o2] * 11;
                    if (l1 > l2) hash |= (1UL << bit);
                    bit++;
                }
            }
            return hash;
        }
        catch (Exception ex) { AppLogger.Warn("Compare", "Could not render a page for visual matching; pages may be aligned by size only", ex.Message); return 0UL; }
    }

    public static PdfDiffSummary ComputeQuickSummary(PdfEngine left, PdfEngine right)
    {
        List<PdfFormFieldInfo>? formsL = left.HasInteractiveForm ? left.ReadFormFields() : null;
        List<PdfFormFieldInfo>? formsR = right.HasInteractiveForm ? right.ReadFormFields() : null;
        List<PdfDiffPageAlignment> alignments = AlignPages(left, right, formsL, formsR);

        var changedPages = new List<int>();
        int totalAdded = 0, totalRemoved = 0, inserted = 0, deleted = 0;

        for (int s = 0; s < alignments.Count; s++)
        {
            PdfDiffPageAlignment al = alignments[s];
            string tL = al.LeftPageIndex >= 0 ? GetComparablePageText(left, al.LeftPageIndex, formsL) : string.Empty;
            string tR = al.RightPageIndex >= 0 ? GetComparablePageText(right, al.RightPageIndex, formsR) : string.Empty;
            var (rem, add) = DiffTextLines(tL, tR);
            totalRemoved += rem.Count;
            totalAdded += add.Count;

            if (al.Kind == PdfDiffPageKind.Inserted) { inserted++; changedPages.Add(s); continue; }
            if (al.Kind == PdfDiffPageKind.Deleted) { deleted++; changedPages.Add(s); continue; }

            bool sizeChanged = Math.Abs(left.PageSizes[al.LeftPageIndex].WidthPt - right.PageSizes[al.RightPageIndex].WidthPt) > 2.0 ||
                               Math.Abs(left.PageSizes[al.LeftPageIndex].HeightPt - right.PageSizes[al.RightPageIndex].HeightPt) > 2.0;

            if (rem.Count > 0 || add.Count > 0 || sizeChanged)
            {
                alignments[s] = al with { Kind = PdfDiffPageKind.Modified };
                changedPages.Add(s);
                continue;
            }

            BitmapSource bmpL = RenderNormalized(left, al.LeftPageIndex, 160);
            BitmapSource bmpR = RenderNormalized(right, al.RightPageIndex, 160);
            if (ComputePixelDiffRatio(bmpL, bmpR) > 0.0015)
            {
                alignments[s] = al with { Kind = PdfDiffPageKind.Modified };
                changedPages.Add(s);
            }
        }

        return new PdfDiffSummary(alignments.Count, changedPages.Count, changedPages, totalAdded, totalRemoved, alignments, inserted, deleted);
    }

    public static PdfPageDiffResult ComparePage(PdfEngine left, PdfEngine right, int pageIndex, int widthPx = 560)
        => ComparePagePair(left, right, pageIndex < left.PageCount ? pageIndex : -1, pageIndex < right.PageCount ? pageIndex : -1, pageIndex, widthPx);

    public static PdfPageDiffResult ComparePagePair(PdfEngine left, PdfEngine right, int leftPageIndex, int rightPageIndex, int displaySlotIndex = 0, int widthPx = 560)
    {
        int w = Math.Clamp(widthPx, 240, 1280);
        BitmapSource bmpL = leftPageIndex >= 0 && leftPageIndex < left.PageCount ? RenderNormalized(left, leftPageIndex, w) : CreateBlankPageBitmap(w, (int)(w * 1.414));
        BitmapSource bmpR = rightPageIndex >= 0 && rightPageIndex < right.PageCount ? RenderNormalized(right, rightPageIndex, w) : CreateBlankPageBitmap(w, (int)(w * 1.414));

        int outW = Math.Max(bmpL.PixelWidth, bmpR.PixelWidth);
        int outH = Math.Max(bmpL.PixelHeight, bmpR.PixelHeight);
        byte[] pxL = CopyPaddedBgra(bmpL, outW, outH);
        byte[] pxR = CopyPaddedBgra(bmpR, outW, outH);
        byte[] diffPx = new byte[outW * outH * 4];

        int changedPixels = 0;
        int totalPixels = outW * outH;
        for (int i = 0; i < diffPx.Length; i += 4)
        {
            int db = Math.Abs(pxL[i] - pxR[i]);
            int dg = Math.Abs(pxL[i + 1] - pxR[i + 1]);
            int dr = Math.Abs(pxL[i + 2] - pxR[i + 2]);
            int maxD = Math.Max(dr, Math.Max(dg, db));

            if (maxD > 22)
            {
                changedPixels++;
                int lumL = (pxL[i + 2] * 299 + pxL[i + 1] * 587 + pxL[i] * 114) / 1000;
                int lumR = (pxR[i + 2] * 299 + pxR[i + 1] * 587 + pxR[i] * 114) / 1000;
                if (lumR < lumL - 15)
                {
                    diffPx[i] = 92; diffPx[i + 1] = 198; diffPx[i + 2] = 28; diffPx[i + 3] = 255;
                }
                else if (lumL < lumR - 15)
                {
                    diffPx[i] = 68; diffPx[i + 1] = 56; diffPx[i + 2] = 235; diffPx[i + 3] = 255;
                }
                else
                {
                    diffPx[i] = 30; diffPx[i + 1] = 158; diffPx[i + 2] = 242; diffPx[i + 3] = 255;
                }
            }
            else
            {
                byte gray = (byte)Math.Clamp(((pxR[i + 2] * 299 + pxR[i + 1] * 587 + pxR[i] * 114) / 1000 + 255) / 2, 0, 255);
                diffPx[i] = diffPx[i + 1] = diffPx[i + 2] = gray;
                diffPx[i + 3] = 255;
            }
        }

        var diffBmp = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Bgra32, null, diffPx, outW * 4);
        diffBmp.Freeze();

        List<PdfFormFieldInfo>? formsL = left.HasInteractiveForm ? left.ReadFormFields() : null;
        List<PdfFormFieldInfo>? formsR = right.HasInteractiveForm ? right.ReadFormFields() : null;
        string tL = leftPageIndex >= 0 && leftPageIndex < left.PageCount ? GetComparablePageText(left, leftPageIndex, formsL) : string.Empty;
        string tR = rightPageIndex >= 0 && rightPageIndex < right.PageCount ? GetComparablePageText(right, rightPageIndex, formsR) : string.Empty;
        var (removed, added) = DiffTextLines(tL, tR);

        bool sizeChanged = leftPageIndex >= 0 && rightPageIndex >= 0 && leftPageIndex < left.PageCount && rightPageIndex < right.PageCount
            && (Math.Abs(left.PageSizes[leftPageIndex].WidthPt - right.PageSizes[rightPageIndex].WidthPt) > 2.0
                || Math.Abs(left.PageSizes[leftPageIndex].HeightPt - right.PageSizes[rightPageIndex].HeightPt) > 2.0);
        double pct = totalPixels > 0 ? (changedPixels * 100.0 / totalPixels) : 0.0;
        bool hasDiff = removed.Count > 0 || added.Count > 0 || sizeChanged || pct > 0.08 || leftPageIndex < 0 || rightPageIndex < 0;
        return new PdfPageDiffResult(displaySlotIndex, hasDiff, pct, removed, added, bmpL, bmpR, diffBmp);
    }

    public static (List<string> Removed, List<string> Added) DiffTextLines(string leftText, string rightText)
    {
        string[] a = NormalizeLines(leftText);
        string[] b = NormalizeLines(rightText);

        var countA = new Dictionary<string, int>(StringComparer.Ordinal);
        var countB = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string s in a) countA[s] = countA.TryGetValue(s, out int c) ? c + 1 : 1;
        foreach (string s in b) countB[s] = countB.TryGetValue(s, out int c) ? c + 1 : 1;

        var removed = new List<string>();
        var added = new List<string>();
        var usedB = new Dictionary<string, int>(countB, StringComparer.Ordinal);
        foreach (string s in a)
        {
            if (usedB.TryGetValue(s, out int rem) && rem > 0) usedB[s] = rem - 1;
            else removed.Add(s);
        }
        var usedA = new Dictionary<string, int>(countA, StringComparer.Ordinal);
        foreach (string s in b)
        {
            if (usedA.TryGetValue(s, out int rem) && rem > 0) usedA[s] = rem - 1;
            else added.Add(s);
        }
        return (removed, added);
    }

    private static string GetComparablePageText(PdfEngine engine, int pageIndex, List<PdfFormFieldInfo>? allFields)
    {
        string baseText = engine.GetPageText(pageIndex);
        if (allFields is null || allFields.Count == 0) return baseText;

        var sb = new System.Text.StringBuilder(baseText);
        var seenRadios = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PdfFormFieldInfo f in allFields)
        {
            if (f.PageIndex != pageIndex) continue;
            string label = string.IsNullOrWhiteSpace(f.Name) ? f.Tooltip : f.Name;
            if (string.IsNullOrWhiteSpace(label)) continue;

            if (f.Kind == PdfFormFieldKind.RadioButton)
            {
                if (!f.IsChecked || !seenRadios.Add(label)) continue;
                string opt = string.IsNullOrEmpty(f.ExportValue) ? f.Value : f.ExportValue;
                sb.AppendLine().Append("[Field] ").Append(label).Append(": ").Append(opt);
            }
            else if (f.Kind == PdfFormFieldKind.CheckBox)
            {
                sb.AppendLine().Append("[Field] ").Append(label).Append(": ").Append(f.IsChecked ? "Checked" : "Unchecked");
            }
            else
            {
                sb.AppendLine().Append("[Field] ").Append(label).Append(": ").Append(f.Value);
            }
        }
        return sb.ToString();
    }

    private static string[] NormalizeLines(string text)
        => (text ?? string.Empty)
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToArray();

    private static BitmapSource RenderNormalized(PdfEngine eng, int pageIdx, int widthPx)
    {
        PdfPageSize sz = eng.PageSizes[pageIdx];
        int h = Math.Clamp((int)Math.Round(widthPx * (sz.HeightPt / Math.Max(1.0, sz.WidthPt))), 64, 3600);
        return eng.RenderPage(pageIdx, widthPx, h, rotationSteps: 0, dpi: 180, forPrint: false, lcdText: false);
    }

    private static BitmapSource CreateBlankPageBitmap(int w, int h)
    {
        byte[] px = new byte[w * h * 4];
        Array.Fill(px, (byte)245);
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        bmp.Freeze();
        return bmp;
    }

    private static byte[] CopyPaddedBgra(BitmapSource src, int targetW, int targetH)
    {
        BitmapSource bgra = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int sw = bgra.PixelWidth, sh = bgra.PixelHeight;
        byte[] srcPx = new byte[sw * sh * 4];
        bgra.CopyPixels(srcPx, sw * 4, 0);
        if (sw == targetW && sh == targetH) return srcPx;

        byte[] dst = new byte[targetW * targetH * 4];
        Array.Fill(dst, (byte)255);
        int copyW = Math.Min(sw, targetW) * 4;
        int copyH = Math.Min(sh, targetH);
        for (int y = 0; y < copyH; y++)
            Buffer.BlockCopy(srcPx, y * sw * 4, dst, y * targetW * 4, copyW);
        return dst;
    }

    private static double ComputePixelDiffRatio(BitmapSource a, BitmapSource b)
    {
        int w = Math.Max(a.PixelWidth, b.PixelWidth);
        int h = Math.Max(a.PixelHeight, b.PixelHeight);
        byte[] pA = CopyPaddedBgra(a, w, h);
        byte[] pB = CopyPaddedBgra(b, w, h);
        int diff = 0;
        for (int i = 0; i < pA.Length; i += 4)
        {
            if (Math.Abs(pA[i] - pB[i]) > 25 || Math.Abs(pA[i + 1] - pB[i + 1]) > 25 || Math.Abs(pA[i + 2] - pB[i + 2]) > 25)
                diff++;
        }
        return diff / (double)Math.Max(1, w * h);
    }

    /// <summary>
    /// Forensic pixel-level diff between a prior signed revision (bytes 0..signedRevisionEndOffset) and the final PDF,
    /// masking out only the visual rectangles of subsequent co-signatures. Detects deliberate shadow attacks that alter
    /// page content/numbers outside co-signature stamps.
    /// </summary>
    public static RevisionForensicReport InspectSignedRevisionForShadowTamper(
        byte[] fullPdfBytes,
        string? password,
        long signedRevisionEndOffset,
        IReadOnlyList<SignatureVerificationResult> laterSignatures,
        int renderWidthPx = 620)
    {
        if (fullPdfBytes is null || fullPdfBytes.Length == 0 || signedRevisionEndOffset <= 32 || signedRevisionEndOffset >= fullPdfBytes.LongLength)
            return new RevisionForensicReport(false, 0, [], 0.0, "Revision covers full document (no subsequent bytes to inspect).");

        byte[] revBytes = fullPdfBytes[..(int)signedRevisionEndOffset];
        using var revEng = PdfEngine.OpenBytes(revBytes, "rev.pdf", "rev.pdf", password);
        using var curEng = PdfEngine.OpenBytes(fullPdfBytes, "cur.pdf", "cur.pdf", password);

        if (revEng.PageCount != curEng.PageCount)
        {
            return new RevisionForensicReport(
                ShadowTamperDetected: true,
                PagesCompared: Math.Max(revEng.PageCount, curEng.PageCount),
                TamperedPages: [Math.Min(revEng.PageCount, curEng.PageCount)],
                MaxOutsideChangePercent: 100.0,
                Summary: $"SHADOW TAMPER DETECTED: Page count changed from {revEng.PageCount} to {curEng.PageCount} after signing.");
        }

        int wPx = Math.Clamp(renderWidthPx, 360, 800);
        var tamperedPages = new List<int>();
        double maxPct = 0.0;

        for (int p = 0; p < revEng.PageCount; p++)
        {
            PdfPageSize szR = revEng.PageSizes[p];
            PdfPageSize szC = curEng.PageSizes[p];
            if (Math.Abs(szR.WidthPt - szC.WidthPt) > 2.0 || Math.Abs(szR.HeightPt - szC.HeightPt) > 2.0)
            {
                tamperedPages.Add(p);
                maxPct = 100.0;
                continue;
            }

            int hPx = Math.Clamp((int)Math.Round(wPx * (szR.HeightPt / Math.Max(1.0, szR.WidthPt))), 64, 3600);
            BitmapSource bmpR = revEng.RenderPage(p, wPx, hPx, rotationSteps: 0, dpi: 120, forPrint: false, lcdText: false);
            BitmapSource bmpC = curEng.RenderPage(p, wPx, hPx, rotationSteps: 0, dpi: 120, forPrint: false, lcdText: false);

            // Convert later co-signature rectangles on this page into masked pixel rectangles (+5 px anti-aliasing margin)
            PageCoordMap map = curEng.GetPageCoordMap(p, wPx, hPx, 0);
            var masks = new List<Int32Rect>();
            if (map.IsValid)
            {
                foreach (SignatureVerificationResult ls in laterSignatures)
                {
                    if (ls.PageIndex != p || ls.VisibleRect is not PdfRect sr) continue;
                    Rect dip = map.PdfRectToDip(sr);
                    if (dip.IsEmpty) continue;
                    int x1 = Math.Clamp((int)Math.Floor(dip.Left) - 5, 0, wPx);
                    int y1 = Math.Clamp((int)Math.Floor(dip.Top) - 5, 0, hPx);
                    int x2 = Math.Clamp((int)Math.Ceiling(dip.Right) + 5, 0, wPx);
                    int y2 = Math.Clamp((int)Math.Ceiling(dip.Bottom) + 5, 0, hPx);
                    if (x2 > x1 && y2 > y1) masks.Add(new Int32Rect(x1, y1, x2 - x1, y2 - y1));
                }
            }

            byte[] pR = CopyPaddedBgra(bmpR, wPx, hPx);
            byte[] pC = CopyPaddedBgra(bmpC, wPx, hPx);

            int outsideChanged = 0;
            int outsideTotal = 0;
            for (int y = 0; y < hPx; y++)
            {
                int rowOff = y * wPx * 4;
                for (int x = 0; x < wPx; x++)
                {
                    bool masked = false;
                    for (int m = 0; m < masks.Count; m++)
                    {
                        Int32Rect mr = masks[m];
                        if (x >= mr.X && x < mr.X + mr.Width && y >= mr.Y && y < mr.Y + mr.Height)
                        {
                            masked = true;
                            break;
                        }
                    }
                    if (masked) continue;
                    outsideTotal++;

                    int o = rowOff + x * 4;
                    if (Math.Abs(pR[o] - pC[o]) > 24 || Math.Abs(pR[o + 1] - pC[o + 1]) > 24 || Math.Abs(pR[o + 2] - pC[o + 2]) > 24)
                        outsideChanged++;
                }
            }

            double pct = outsideChanged * 100.0 / Math.Max(1, outsideTotal);
            if (pct > maxPct) maxPct = pct;
            // Even a single altered figure/digit produces > 25 changed pixels outside signature boxes!
            if (outsideChanged >= 25 && pct >= 0.005)
                tamperedPages.Add(p);
        }

        if (tamperedPages.Count > 0)
        {
            string pgList = string.Join(", ", tamperedPages.Select(p => $"p.{p + 1}"));
            return new RevisionForensicReport(
                ShadowTamperDetected: true,
                PagesCompared: revEng.PageCount,
                TamperedPages: tamperedPages,
                MaxOutsideChangePercent: Math.Round(maxPct, 4),
                Summary: $"SHADOW TAMPER DETECTED on {pgList} ({maxPct:0.###}% pixels altered outside later signature boxes!).");
        }

        return new RevisionForensicReport(
            ShadowTamperDetected: false,
            PagesCompared: revEng.PageCount,
            TamperedPages: [],
            MaxOutsideChangePercent: Math.Round(maxPct, 4),
            Summary: $"CLEAN: Checked all {Words.N(revEng.PageCount, "page")} pixel-for-pixel outside co-signature boxes — 0 shadow alterations detected.");
    }
}
