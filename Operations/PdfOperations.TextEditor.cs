using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;

namespace KoraKagaz;

public static partial class PdfOperations
{
    // -----------------------------------------------------------------------
    // Unicode TrueType CID Font Loader
    // -----------------------------------------------------------------------
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]?> FontBytesCache = new(StringComparer.OrdinalIgnoreCase);

    internal static bool ContainsNonAscii(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char ch in s)
            if (ch > 127) return true;
        return false;
    }

    internal static bool ContainsIndic(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char ch in s)
            if (ch >= '\u0900' && ch <= '\u0D7F') return true;
        return false;
    }

    private static byte[]? TryReadWindowsFontBytes(bool boldFace, params string[] candidateFiles)
    {
        string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        foreach (string file in candidateFiles)
        {
            string cacheKey = $"{file}#{(boldFace ? 1 : 0)}";
            if (FontBytesCache.TryGetValue(cacheKey, out byte[]? cached))
            {
                if (cached is not null) return cached;
                continue;
            }
            byte[]? loaded = null;
            try
            {
                string full = Path.Combine(fontsDir, file);
                if (File.Exists(full))
                {
                    byte[] raw = File.ReadAllBytes(full);
                    loaded = ExtractStandaloneTtfFromTtc(raw, boldFace ? 1 : 0);
                }
            }
            catch (Exception ex) { AppLogger.Warn("PdfOps", $"System font load fallback ({cacheKey})", ex.Message); }
            FontBytesCache[cacheKey] = loaded;
            if (loaded is not null) return loaded;
        }
        return null;
    }

    /// <summary>A PDF writes "BookmanOldStyle" or "Trebuchet-MS", Windows "Bookman Old Style" and "Trebuchet MS".</summary>
    private static string PlainFontKey(string family) => string.Concat(family.Where(char.IsLetterOrDigit)).ToLowerInvariant() switch
    {
        "times" or "timesnewromanps" or "timesnewromanpsmt" => "timesnewroman",
        "helvetica" or "arialmt" => "arial",
        "courier" => "couriernew",
        "franklingothic" => "franklingothicmedium",
        string plain => plain
    };

    private static readonly Lazy<Dictionary<string, System.Windows.Media.FontFamily>> InstalledFonts = new(() =>
        Fonts.SystemFontFamilies.GroupBy(f => PlainFontKey(f.Source.Split('#')[^1])).ToDictionary(g => g.Key, g => g.First()));

    internal static bool IsInstalled(string family) => InstalledFonts.Value.ContainsKey(PlainFontKey(family));

    /// <summary>The font of Windows with this name, if it is there, may be put into a document and has every letter of the text.</summary>
    private static byte[]? InstalledFontBytes(string key, bool bold, bool italic, string? text)
    {
        try
        {
            if (!InstalledFonts.Value.TryGetValue(key, out System.Windows.Media.FontFamily? family)) return null;
            var face = new Typeface(family, italic ? FontStyles.Italic : FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            if (!face.TryGetGlyphTypeface(out GlyphTypeface glyphs) || glyphs.EmbeddingRights == FontEmbeddingRight.RestrictedLicense) return null;
            if ((text ?? "").EnumerateRunes().Any(r => !Rune.IsWhiteSpace(r) && !glyphs.CharacterToGlyphMap.ContainsKey(r.Value))) return null;
            string cacheKey = glyphs.FontUri.ToString();
            if (FontBytesCache.TryGetValue(cacheKey, out byte[]? known)) return known;
            _ = int.TryParse(glyphs.FontUri.Fragment.TrimStart('#'), out int index);
            byte[]? ttf = ExtractStandaloneTtfFromTtc(File.ReadAllBytes(glyphs.FontUri.LocalPath), index);
            if (ttf is { Length: > 4 } && ttf[0] == 'O') ttf = null; // letters drawn another way, which cannot be embedded as TrueType
            return FontBytesCache[cacheKey] = ttf;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            AppLogger.Warn("PdfOps", $"The font '{key}' of Windows could not be used", ex.Message);
            return null;
        }
    }

    /// <summary>Extracts a standalone single-face TTF from a TrueType Collection (.ttc, e.g. Windows 11 Nirmala.ttc) so PDFium FPDFText_LoadFont loads it cleanly.</summary>
    private static byte[]? ExtractStandaloneTtfFromTtc(byte[] raw, int preferredFaceIndex)
    {
        if (raw.Length < 16 || raw[0] != (byte)'t' || raw[1] != (byte)'t' || raw[2] != (byte)'c' || raw[3] != (byte)'f')
            return raw;

        static uint ReadU32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        static ushort ReadU16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
        static void WriteU32(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

        int numFonts = (int)ReadU32(raw, 8);
        if (numFonts <= 0 || 12 + numFonts * 4 > raw.Length) return null;
        int faceIdx = Math.Clamp(preferredFaceIndex, 0, numFonts - 1);
        int fontOff = (int)ReadU32(raw, 12 + faceIdx * 4);
        if (fontOff < 0 || fontOff + 12 > raw.Length) return null;

        int numTables = ReadU16(raw, fontOff + 4);
        if (numTables <= 0 || fontOff + 12 + numTables * 16 > raw.Length) return null;

        using var ms = new MemoryStream(raw.Length / Math.Max(1, numFonts) + 4096);
        ms.Write(raw, fontOff, 12);
        byte[] dirBuf = new byte[numTables * 16];
        long dirPos = ms.Position;
        ms.Write(dirBuf, 0, dirBuf.Length);

        for (int t = 0; t < numTables; t++)
        {
            int recOff = fontOff + 12 + t * 16;
            uint chk = ReadU32(raw, recOff + 4);
            int tblOff = (int)ReadU32(raw, recOff + 8);
            int tblLen = (int)ReadU32(raw, recOff + 12);
            if (tblOff < 0 || tblLen < 0 || tblOff + tblLen > raw.Length) return null;

            uint newOff = (uint)ms.Position;
            Buffer.BlockCopy(raw, recOff, dirBuf, t * 16, 4);
            WriteU32(dirBuf, t * 16 + 4, chk);
            WriteU32(dirBuf, t * 16 + 8, newOff);
            WriteU32(dirBuf, t * 16 + 12, (uint)tblLen);

            ms.Write(raw, tblOff, tblLen);
            int pad = (4 - (tblLen % 4)) % 4;
            for (int p = 0; p < pad; p++) ms.WriteByte(0);
        }

        byte[] result = ms.ToArray();
        Buffer.BlockCopy(dirBuf, 0, result, (int)dirPos, dirBuf.Length);
        return result;
    }

    /// <summary>Loads a CID TrueType Windows font (Nirmala UI for Hindi/Indic, Arial/Times/Segoe UI for general Unicode) when needed, or standard Type1 PDF font for pure ASCII.</summary>
    internal static IntPtr LoadBestFontLocked(IntPtr doc, string? sampleText, string fallbackStandard = "Helvetica", bool bold = false, bool preferUnicode = false)
    {
        if (preferUnicode || ContainsNonAscii(sampleText))
        {
            string[] candidates = ContainsIndic(sampleText)
                ? (bold ? ["NirmalaB.ttf", "Nirmala.ttc", "Nirmala.ttf", "mangalb.ttf", "mangal.ttf", "arialuni.ttf"]
                        : ["Nirmala.ttf", "Nirmala.ttc", "NirmalaS.ttf", "mangal.ttf", "arialuni.ttf"])
                : fallbackStandard.StartsWith("Times", StringComparison.OrdinalIgnoreCase)
                    ? (bold ? ["timesbd.ttf", "times.ttf", "segoeui.ttf"] : ["times.ttf", "segoeui.ttf"])
                    : fallbackStandard.StartsWith("Courier", StringComparison.OrdinalIgnoreCase)
                        ? (bold ? ["courbd.ttf", "cour.ttf", "consola.ttf"] : ["cour.ttf", "consola.ttf"])
                        : (bold ? ["arialbd.ttf", "segoeuib.ttf", "NirmalaB.ttf", "arial.ttf"]
                                : ["arial.ttf", "segoeui.ttf", "Nirmala.ttf"]);

            byte[]? ttf = TryReadWindowsFontBytes(bold, candidates);
            if (ttf is { Length: > 1024 })
            {
                ttf = PdfFontReducer.ForText(ttf, sampleText);
                IntPtr cidFont = PdfiumNative.FPDFText_LoadFont(doc, ttf, (uint)ttf.Length, PdfiumNative.FPDF_FONT_TRUETYPE, cid: true);
                if (cidFont != IntPtr.Zero) return cidFont;
            }
        }
        return PdfiumNative.FPDFText_LoadStandardFont(doc, fallbackStandard);
    }

    /// <summary>Builds a clean, consistent dropdown label (e.g. "Times New Roman Bold", "Calibri Italic") from detected PDF font metadata.</summary>
    public static string BuildEditFontChoice(string? family, bool bold, bool italic, string? text = null)
    {
        if (ContainsIndic(text))
            return bold ? "Hindi / Unicode (Nirmala UI) Bold" : "Hindi / Unicode (Nirmala UI)";

        string baseFam = string.IsNullOrWhiteSpace(family) ? "Helvetica" : family.Trim();
        if (baseFam.Equals("Nirmala UI", StringComparison.OrdinalIgnoreCase) || baseFam.Equals("Mangal", StringComparison.OrdinalIgnoreCase))
            return bold ? "Hindi / Unicode (Nirmala UI) Bold" : "Hindi / Unicode (Nirmala UI)";

        if (bold && italic) return $"{baseFam} Bold Italic";
        if (bold) return $"{baseFam} Bold";
        if (italic) return $"{baseFam} Italic";
        return baseFam;
    }

    /// <summary>Loads the closest matching Windows TrueType font (for Calibri, Arial, Georgia, Segoe UI, etc. or Unicode) or standard PDF base-14 variant (Helvetica/Times/Courier + Bold/Italic).</summary>
    internal static IntPtr LoadFontForEditLocked(IntPtr doc, string? sampleText, string fontFamilyChoice)
    {
        string raw = (fontFamilyChoice ?? "Helvetica").Trim();
        bool isBold = raw.Contains("Bold", StringComparison.OrdinalIgnoreCase);
        bool isItalic = raw.Contains("Italic", StringComparison.OrdinalIgnoreCase) || raw.Contains("Oblique", StringComparison.OrdinalIgnoreCase);
        bool isUnicodeExplicit = raw.Contains("Hindi", StringComparison.OrdinalIgnoreCase) || raw.Contains("Nirmala", StringComparison.OrdinalIgnoreCase);

        if (isUnicodeExplicit || ContainsIndic(sampleText))
            return LoadBestFontLocked(doc, sampleText, "Helvetica", bold: isBold, preferUnicode: true);

        // Whole words only: "Segoe UI Semibold" is a family of its own
        string baseFam = Regex.Replace(raw, @"\s*\b(Bold|Italic|Oblique)\b", "", RegexOptions.IgnoreCase).Trim();

        bool nonAscii = ContainsNonAscii(sampleText);

        // Standard PDF base-14 fast path for pure ASCII Helvetica / Times / Courier (all 4 Bold/Italic styles, 0 KB font overhead)
        if (!nonAscii)
        {
            if (baseFam.Equals("Helvetica", StringComparison.OrdinalIgnoreCase))
            {
                string std = (isBold, isItalic) switch
                {
                    (true, true) => "Helvetica-BoldOblique",
                    (true, false) => "Helvetica-Bold",
                    (false, true) => "Helvetica-Oblique",
                    _ => "Helvetica"
                };
                return PdfiumNative.FPDFText_LoadStandardFont(doc, std);
            }
            if (baseFam.Equals("Times New Roman", StringComparison.OrdinalIgnoreCase) || baseFam.Equals("Times", StringComparison.OrdinalIgnoreCase))
            {
                string std = (isBold, isItalic) switch
                {
                    (true, true) => "Times-BoldItalic",
                    (true, false) => "Times-Bold",
                    (false, true) => "Times-Italic",
                    _ => "Times-Roman"
                };
                return PdfiumNative.FPDFText_LoadStandardFont(doc, std);
            }
            if (baseFam.Equals("Courier", StringComparison.OrdinalIgnoreCase) || baseFam.Equals("Courier New", StringComparison.OrdinalIgnoreCase))
            {
                string std = (isBold, isItalic) switch
                {
                    (true, true) => "Courier-BoldOblique",
                    (true, false) => "Courier-Bold",
                    (false, true) => "Courier-Oblique",
                    _ => "Courier"
                };
                return PdfiumNative.FPDFText_LoadStandardFont(doc, std);
            }
        }

        string key = PlainFontKey(baseFam);
        if (InstalledFontBytes(key, isBold, isItalic, sampleText) is { } ttf)
        {
            ttf = PdfFontReducer.ForText(ttf, sampleText);
            IntPtr cidFont = PdfiumNative.FPDFText_LoadFont(doc, ttf, (uint)ttf.Length, PdfiumNative.FPDF_FONT_TRUETYPE, cid: true);
            if (cidFont != IntPtr.Zero) return cidFont;
        }

        // Graceful fallback to closest standard family (preserving Bold & Italic)
        bool isSerif = key.Contains("times") || key.Contains("cambria") || key.Contains("georgia") || key.Contains("garamond") || key.Contains("serif") || key.Contains("palatino");
        bool isMono = key.Contains("courier") || key.Contains("consola") || key.Contains("mono");
        string fallbackStd = isMono
            ? (isBold, isItalic) switch { (true, true) => "Courier-BoldOblique", (true, false) => "Courier-Bold", (false, true) => "Courier-Oblique", _ => "Courier" }
            : isSerif
                ? (isBold, isItalic) switch { (true, true) => "Times-BoldItalic", (true, false) => "Times-Bold", (false, true) => "Times-Italic", _ => "Times-Roman" }
                : (isBold, isItalic) switch { (true, true) => "Helvetica-BoldOblique", (true, false) => "Helvetica-Bold", (false, true) => "Helvetica-Oblique", _ => "Helvetica" };

        return LoadBestFontLocked(doc, sampleText, fallbackStd, bold: isBold, preferUnicode: nonAscii);
    }

    // -----------------------------------------------------------------------
    // In-Place PDF Text Block Hit-Test & Replacement Editor
    // -----------------------------------------------------------------------
    /// <summary>
    /// Samples the document's actual background color (cream paper, shaded table header, gray scan, etc.)
    /// from a 3-pixel perimeter ring around the target PdfRect so patched edits camouflage invisibly.
    /// </summary>
    public static Color SampleBackgroundColorAtRect(byte[] pdfBytes, string? password, int pageIndex, PdfRect rect)
    {
        try
        {
            using var eng = PdfEngine.OpenBytes(pdfBytes, "bg_sample.pdf", "bg_sample.pdf", password);
            return SampleBackgroundColorAtRect(eng, pageIndex, rect);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("EditText", "Background color sample fallback (bytes)", ex.Message);
            return Colors.White;
        }
    }

    public static Color SampleBackgroundColorAtRect(PdfEngine engine, int pageIndex, PdfRect rect)
    {
        try
        {
            if (pageIndex < 0 || pageIndex >= engine.PageCount) return Colors.White;
            PdfPageSize sz = engine.PageSizes[pageIndex];
            const double sampleDpi = 120.0;
            int w = Math.Clamp((int)Math.Round(sz.WidthPt / 72.0 * sampleDpi), 200, 1400);
            int h = Math.Clamp((int)Math.Round(sz.HeightPt / 72.0 * sampleDpi), 200, 1800);
            BitmapSource bmp = engine.RenderPage(pageIndex, w, h, rotationSteps: 0, dpi: sampleDpi, forPrint: false, lcdText: false);
            PageCoordMap map = engine.GetPageCoordMap(pageIndex, w, h, 0);
            if (!map.IsValid) return Colors.White;

            Rect dip = map.PdfRectToDip(rect);
            if (dip.IsEmpty) return Colors.White;

            int stride = w * 4;
            byte[] px = new byte[stride * h];
            bmp.CopyPixels(px, stride, 0);

            int x1 = Math.Clamp((int)Math.Floor(dip.Left) - 3, 1, w - 2);
            int x2 = Math.Clamp((int)Math.Ceiling(dip.Right) + 3, 1, w - 2);
            int y1 = Math.Clamp((int)Math.Floor(dip.Top) - 3, 1, h - 2);
            int y2 = Math.Clamp((int)Math.Ceiling(dip.Bottom) + 3, 1, h - 2);

            var allSamples = new List<(byte R, byte G, byte B, int Lum)>(256);
            void SamplePx(int pxX, int pxY)
            {
                if ((uint)pxX >= (uint)w || (uint)pxY >= (uint)h) return;
                int o = pxY * stride + pxX * 4;
                byte b = px[o], g = px[o + 1], r = px[o + 2];
                int lum = (r * 30 + g * 59 + b * 11) / 100;
                allSamples.Add((r, g, b, lum));
            }

            int stepX = Math.Max(1, (x2 - x1) / 48);
            for (int x = x1; x <= x2; x += stepX)
            {
                SamplePx(x, y1);
                SamplePx(x, Math.Max(0, y1 - 2));
                SamplePx(x, y2);
                SamplePx(x, Math.Min(h - 1, y2 + 2));
            }
            int stepY = Math.Max(1, (y2 - y1) / 24);
            for (int y = y1; y <= y2; y += stepY)
            {
                SamplePx(x1, y);
                SamplePx(Math.Max(0, x1 - 2), y);
                SamplePx(x2, y);
                SamplePx(Math.Min(w - 1, x2 + 2), y);
            }

            if (allSamples.Count == 0) return Colors.White;

            // Exclude dark ink pixels (text/borders crossing the ring) by taking the upper 60% brightest background samples
            allSamples.Sort((a, b) => a.Lum.CompareTo(b.Lum));
            int start = allSamples.Count >= 10 ? (int)(allSamples.Count * 0.40) : 0;
            var bgOnly = allSamples.Skip(start).ToList();
            if (bgOnly.Count == 0) bgOnly = allSamples;

            static byte Med(IEnumerable<byte> vals)
            {
                var sorted = vals.OrderBy(v => v).ToList();
                return sorted[sorted.Count / 2];
            }

            return Color.FromRgb(
                Med(bgOnly.Select(s => s.R)),
                Med(bgOnly.Select(s => s.G)),
                Med(bgOnly.Select(s => s.B)));
        }
        catch (Exception ex)
        {
            AppLogger.Warn("EditText", "Background color sample fallback (engine)", ex.Message);
            return Colors.White;
        }
    }

    public static EditableTextBlock? HitTestTextBlock(byte[] pdfBytes, string? password, int pageIndex, Point pdfPoint)
    {
        EditableTextBlock? found = HitTestTextBlockCore(pdfBytes, password, pageIndex, pdfPoint, selectionBox: null, selectionLineRects: null, selectedText: null);
        if (found is null) return null;
        Color sampledBg = SampleBackgroundColorAtRect(pdfBytes, password, pageIndex, found.Bounds);
        return found with { SampledBackgroundColor = found.SampledBackgroundColor ?? sampledBg };
    }

    /// <summary>
    /// Locates ALL underlying PDF vector text objects overlapping ANY line of a user's single- or multi-line selection
    /// so the Selection Action Bar can edit or delete the entire selected passage accurately.
    /// </summary>
    public static EditableTextBlock? FindTextBlockForSelection(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        IReadOnlyList<PdfRect> selectionRects,
        string selectedText)
    {
        if (selectionRects.Count == 0) return null;
        PdfRect union = new(
            selectionRects.Min(r => Math.Min(r.Left, r.Right)),
            selectionRects.Max(r => Math.Max(r.Bottom, r.Top)),
            selectionRects.Max(r => Math.Max(r.Left, r.Right)),
            selectionRects.Min(r => Math.Min(r.Bottom, r.Top)));
        Point center = new((union.Left + union.Right) * 0.5, (union.Bottom + union.Top) * 0.5);

        EditableTextBlock? found = HitTestTextBlockCore(pdfBytes, password, pageIndex, center, union, selectionRects, selectedText);
        if (found is null) return null;
        Color sampledBg = SampleBackgroundColorAtRect(pdfBytes, password, pageIndex, found.Bounds);
        return found with { SampledBackgroundColor = found.SampledBackgroundColor ?? sampledBg };
    }

    // Between the ink of two letters of one word lie up to 0.2 of the size, with a space between them 0.35 and more
    private const double GapOfASpace = 0.27;
    private const float MaxTextSize = 288f; // letters of a watermark are often larger than an inch

    private sealed record CollectedTextRun(
        int Idx,
        IntPtr ObjHandle,
        IntPtr ParentFormHandle,
        PdfRect Box,
        string Text,
        float VisualSizePt,
        Color Color,
        double AngleDeg,
        bool InForm,
        double MatX,
        double MatY,
        string FontFamily,
        bool IsBold,
        bool IsItalic,
        bool IsInvisible = false,
        PdfRect? Window = null);

    private static string ReadFontNameSafe(Func<byte[]?, UIntPtr, UIntPtr> getter)
    {
        try
        {
            UIntPtr need = getter(null, UIntPtr.Zero);
            if (need == UIntPtr.Zero || (ulong)need > 512) return string.Empty;
            var buf = new byte[(int)need];
            UIntPtr got = getter(buf, need);
            int len = (int)Math.Min((ulong)got, (ulong)buf.Length);
            while (len > 0 && buf[len - 1] == 0) len--;
            return len > 0 ? Encoding.UTF8.GetString(buf, 0, len).Trim() : string.Empty;
        }
        catch { /* Font name is cosmetic: callers fall back to a default family. */ return string.Empty; }
    }

    private static (string Family, bool Bold, bool Italic) DetectFontFromTextObjectLocked(
        IntPtr textObj,
        PdfiumNative.FS_MATRIX effMat,
        string sampleText,
        Dictionary<IntPtr, PdfEngine.FontInside> fontsInside)
    {
        string rawBase = string.Empty;
        string rawFam = string.Empty;
        int weight = -1;
        int flags = 0;
        int italicAngle = 0;
        bool hasItalicAngle = false;

        try
        {
            IntPtr fnt = PdfiumNative.FPDFTextObj_GetFont(textObj);
            if (fnt != IntPtr.Zero)
            {
                rawBase = ReadFontNameSafe((buf, len) => PdfiumNative.FPDFFont_GetBaseFontName(fnt, buf, len));
                rawFam = ReadFontNameSafe((buf, len) => PdfiumNative.FPDFFont_GetFamilyName(fnt, buf, len));
                weight = PdfiumNative.FPDFFont_GetWeight(fnt);
                flags = PdfiumNative.FPDFFont_GetFlags(fnt);
                hasItalicAngle = PdfiumNative.FPDFFont_GetItalicAngle(fnt, out italicAngle);
            }
        }
        catch (EntryPointNotFoundException) { /* Optional PDFium export: keep the default */ }
        catch (Exception ex) { AppLogger.Warn("EditText", "Font descriptor probe fallback", ex.Message); }

        try { (rawBase, weight) = PdfEngine.NameAndWeight(PdfiumNative.FPDFTextObj_GetFont(textObj), rawBase, weight, fontsInside); }
        catch (EntryPointNotFoundException) { /* Optional PDFium export: keep the default */ }
        string probeName = !string.IsNullOrWhiteSpace(rawBase) ? rawBase : rawFam;
        bool nameBold = IsBoldFontName(probeName) || IsBoldFontName(rawFam);
        bool nameItalic = IsItalicFontName(probeName) || IsItalicFontName(rawFam);

        bool fauxBold = false;
        try { fauxBold = PdfiumNative.FPDFTextObj_GetTextRenderMode(textObj) == PdfiumNative.FPDF_TEXTRENDERMODE_FILL_STROKE; }
        catch (EntryPointNotFoundException) { /* Optional PDFium export: keep the default */ }

        double angleDeg = Math.Atan2(effMat.B, effMat.A) * (180.0 / Math.PI);
        bool matrixSlantItalic = Math.Abs(angleDeg) < 1.5
            && Math.Abs(effMat.D) > 0.01
            && Math.Abs(effMat.C) > Math.Abs(effMat.D) * 0.09;

        bool isBold = weight >= 600 || nameBold || fauxBold || (flags & 0x00040000) != 0;
        bool isItalic = (hasItalicAngle && Math.Abs(italicAngle) >= 3) || nameItalic || matrixSlantItalic || (flags & 0x00000040) != 0;

        string chosenName = !string.IsNullOrWhiteSpace(rawFam) ? rawFam : rawBase;
        string family = ResolveIntelligentFamily(chosenName, rawBase, flags, sampleText);
        return (family, isBold, isItalic);
    }

    private static bool IsBoldFontName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("Bold", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Black", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Heavy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Demi", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Semibold", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Semi-Bold", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ExtraBold", StringComparison.OrdinalIgnoreCase)
            || name.Contains("UltraBold", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("-Bd", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Bd", StringComparison.OrdinalIgnoreCase)
            || name.Contains("BdIt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsItalicFontName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("Italic", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Oblique", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Slant", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("-It", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("It", StringComparison.Ordinal)
            || name.Contains("BdIt", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveIntelligentFamily(string primaryName, string baseName, int pdfFlags, string sampleText)
    {
        if (ContainsIndic(sampleText)) return "Nirmala UI";
        string probe = !string.IsNullOrWhiteSpace(baseName) ? baseName : primaryName;
        if (!string.IsNullOrWhiteSpace(probe))
        {
            if (probe.Contains("Helvetica", StringComparison.OrdinalIgnoreCase) && !probe.Contains("Arial", StringComparison.OrdinalIgnoreCase))
                return "Helvetica";
            string norm = PdfEngine.NormalizeFontFamily(probe);
            if (!string.IsNullOrWhiteSpace(norm) && !norm.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                return norm;
        }
        if (!string.IsNullOrWhiteSpace(primaryName))
        {
            string norm2 = PdfEngine.NormalizeFontFamily(primaryName);
            if (!string.IsNullOrWhiteSpace(norm2)) return norm2;
        }
        if ((pdfFlags & 0x01) != 0) return "Courier New";
        if ((pdfFlags & 0x02) != 0) return "Times New Roman";
        return "Helvetica";
    }

    private static EditableTextBlock? HitTestTextBlockCore(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        Point pdfPoint,
        PdfRect? selectionBox,
        IReadOnlyList<PdfRect>? selectionLineRects,
        string? selectedText)
    {
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount) return null;

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero) return null;
            IntPtr textPage = PdfiumNative.FPDFText_LoadPage(page);
            try
            {
                var textObjs = CollectAllPageTextRunsLocked(page, textPage);

                static bool ColorsClose(Color a, Color b)
                    => Math.Abs(a.R - b.R) <= 24 && Math.Abs(a.G - b.G) <= 24 && Math.Abs(a.B - b.B) <= 24;

                static bool SameStyleRun(CollectedTextRun a, CollectedTextRun b)
                    => ColorsClose(a.Color, b.Color)
                    && Math.Abs(a.VisualSizePt - b.VisualSizePt) <= Math.Max(1.5, a.VisualSizePt * 0.15)
                    && a.IsBold == b.IsBold
                    && a.IsItalic == b.IsItalic
                    && string.Equals(a.FontFamily, b.FontFamily, StringComparison.OrdinalIgnoreCase);

                if (selectionBox is PdfRect sel)
                {
                    IReadOnlyList<PdfRect> bands = (selectionLineRects is { Count: > 0 })
                        ? selectionLineRects
                        : [sel];

                    var matched = new List<CollectedTextRun>();
                    var seenObjs = new HashSet<int>();
                    for (int ti = 0; ti < textObjs.Count; ti++)
                    {
                        CollectedTextRun t = textObjs[ti];
                        double tW = Math.Max(0.5, t.Box.Right - t.Box.Left);
                        double tH = Math.Max(0.5, t.Box.Top - t.Box.Bottom);
                        foreach (PdfRect band in bands)
                        {
                            double bL = Math.Min(band.Left, band.Right), bR = Math.Max(band.Left, band.Right);
                            double bB = Math.Min(band.Bottom, band.Top), bT = Math.Max(band.Bottom, band.Top);
                            double bW = Math.Max(0.5, bR - bL), bH = Math.Max(0.5, bT - bB);
                            double ox = Math.Min(t.Box.Right, bR) - Math.Max(t.Box.Left, bL);
                            double oy = Math.Min(t.Box.Top, bT) - Math.Max(t.Box.Bottom, bB);
                            if (oy < Math.Min(tH, bH) * 0.40) continue;
                            double minReqX = Math.Min(Math.Min(tW, bW) * 0.30, 1.5);
                            if (ox < Math.Max(0.6, minReqX)) continue;
                            if (seenObjs.Add(ti))
                                matched.Add(t);
                            break;
                        }
                    }

                    // The end of a word that its cell cuts off lies under the next cell, so a chosen word easily touches two cells.
                    // One text written over both would run over the rest of the row: the cell with the larger part is meant.
                    if (bands.Count == 1 && matched.Exists(m => m.Window != matched[0].Window))
                    {
                        PdfRect band = bands[0];
                        double Part(CollectedTextRun m) => Math.Min(m.Box.Right, Math.Max(band.Left, band.Right)) - Math.Max(m.Box.Left, Math.Min(band.Left, band.Right));
                        PdfRect? meant = matched.GroupBy(m => m.Window).MaxBy(g => g.Sum(Part))!.Key;
                        matched.RemoveAll(m => m.Window != meant);
                    }
                    matched = OneDirection(matched, bands);
                    if (matched.Count > 0)
                    {
                        // Lines are looked for in the direction of the text; "page" gives the same piece as it stands on the page
                        var page0 = new Dictionary<CollectedTextRun, CollectedTextRun>(ReferenceEqualityComparer.Instance);
                        foreach (CollectedTextRun m in matched) page0[Along(m)] = m;
                        var visualLines = GroupRunsIntoVisualLines([.. page0.Keys]);
                        var sbAll = new StringBuilder();
                        var lineBaselines = new List<double>(visualLines.Count);
                        double firstLineOriginX = double.NaN;
                        double firstLineBaseY = double.NaN;

                        for (int li = 0; li < visualLines.Count; li++)
                        {
                            if (li > 0) sbAll.Append('\n');
                            List<CollectedTextRun> row = visualLines[li];
                            double rowBase = row.Select(r => r.MatY).OrderBy(v => v).ElementAt(row.Count / 2);
                            lineBaselines.Add(rowBase);
                            if (li == 0)
                            {
                                firstLineOriginX = page0[row[0]].MatX;
                                firstLineBaseY = Math.Abs(row[0].AngleDeg) >= 0.75 ? page0[row[0]].MatY : rowBase;
                            }

                            var sbLine = new StringBuilder();
                            for (int c = 0; c < row.Count; c++)
                            {
                                if (c > 0)
                                {
                                    double gap = row[c].Box.Left - row[c - 1].Box.Right;
                                    if (gap > row[c].VisualSizePt * GapOfASpace && !sbLine.ToString().EndsWith(' ') && !row[c].Text.StartsWith(' '))
                                        sbLine.Append(' ');
                                }
                                sbLine.Append(row[c].Text);
                            }
                            sbAll.Append(sbLine.ToString().Trim());
                        }

                        double lineStepPt = double.NaN;
                        if (lineBaselines.Count >= 2)
                        {
                            var diffs = new List<double>(lineBaselines.Count - 1);
                            for (int li = 1; li < lineBaselines.Count; li++)
                            {
                                double d = lineBaselines[li - 1] - lineBaselines[li];
                                if (d > 4.0 && d < 120.0) diffs.Add(d);
                            }
                            if (diffs.Count > 0)
                            {
                                diffs.Sort();
                                lineStepPt = diffs[diffs.Count / 2];
                            }
                        }

                        PdfRect mergedBox = new(
                            matched.Min(c => c.Box.Left),
                            matched.Max(c => c.Box.Top),
                            matched.Max(c => c.Box.Right),
                            matched.Min(c => c.Box.Bottom));

                        CollectedTextRun primary = PickDominantStyleRun(matched);
                        PdfRect Around(List<CollectedTextRun> row) => new(row.Min(c => page0[c].Box.Left), row.Max(c => page0[c].Box.Top), row.Max(c => page0[c].Box.Right), row.Min(c => page0[c].Box.Bottom));
                        var det = SampleFontStyleAtBoundsLocked(textPage, visualLines[0].Count > 0 ? Around(visualLines[0]) : mergedBox, primary, own: visualLines[0]);

                        bool anyInForm = matched.Any(c => c.InForm);
                        double topOriginX = Math.Abs(primary.AngleDeg) >= 0.75
                            ? firstLineOriginX
                            : (!double.IsNaN(det.OriginX) ? det.OriginX : firstLineOriginX);
                        double topBaseY = Math.Abs(primary.AngleDeg) >= 0.75
                            ? firstLineBaseY
                            : (!double.IsNaN(det.BaselineY) ? det.BaselineY : firstLineBaseY);

                        List<PdfRect> linePatches = [.. visualLines.Select(Around)];

                        return new EditableTextBlock(
                            PageIndex: pageIndex,
                            ObjectIndices: anyInForm ? [] : matched.Where(c => c.Idx >= 0).Select(c => c.Idx).Distinct().ToArray(),
                            Bounds: mergedBox,
                            Text: sbAll.ToString().Trim(),
                            FontSizePt: det.FontSizePt,
                            FillColor: det.FillColor,
                            IsScannedFallback: anyInForm,
                            SelectedSubtext: string.IsNullOrWhiteSpace(selectedText) ? null : selectedText.Trim(),
                            DetectedFontFamily: det.FontFamily,
                            DetectedBold: det.IsBold,
                            DetectedItalic: det.IsItalic,
                            BaselineY: topBaseY,
                            OriginX: topOriginX,
                            TextAngleDeg: primary.AngleDeg,
                            IsInFormXObject: anyInForm,
                            SelectionLineRects: linePatches,
                            LineStepPt: lineStepPt,
                            Window: matched.TrueForAll(m => m.Window == matched[0].Window) ? matched[0].Window : null);
                    }

                    float estFs = bands.Count > 0
                        ? Math.Clamp((float)(bands.Select(b => Math.Abs(b.Top - b.Bottom)).OrderBy(v => v).ElementAt(bands.Count / 2) * 0.86), 7f, 48f)
                        : Math.Clamp((float)((sel.Top - sel.Bottom) * 0.86), 7f, 48f);
                    var detScan = SampleFontStyleAtBoundsLocked(textPage, bands[0], fallbackRun: null, fallbackSizePt: estFs, fallbackColor: Colors.Black);
                    // The recognised text of a scan knows in which direction it runs
                    var hidden = OneDirection(RecognisedIn(CollectAllPageTextRunsLocked(page, textPage, includeInvisible: true), bands), bands);
                    return AsPrintedLocked(src.Doc, new EditableTextBlock(
                        PageIndex: pageIndex,
                        ObjectIndices: [],
                        Bounds: sel,
                        Text: (selectedText ?? string.Empty).Trim(),
                        FontSizePt: detScan.FontSizePt,
                        FillColor: detScan.FillColor,
                        IsScannedFallback: true,
                        SelectedSubtext: string.IsNullOrWhiteSpace(selectedText) ? null : selectedText.Trim(),
                        DetectedFontFamily: detScan.FontFamily,
                        DetectedBold: detScan.IsBold,
                        DetectedItalic: detScan.IsItalic,
                        BaselineY: detScan.BaselineY,
                        OriginX: detScan.OriginX,
                        TextAngleDeg: hidden.Count > 0 ? hidden[0].AngleDeg : 0,
                        SelectionLineRects: bands.ToList()), hidden);
                }

                int Nearest()
                {
                    int at = -1;
                    double bestDist = double.MaxValue;
                    for (int k = 0; k < textObjs.Count; k++)
                    {
                        double d = Strips(textObjs[k]).Min(b =>
                        {
                            double dx = pdfPoint.X < b.Left ? b.Left - pdfPoint.X : pdfPoint.X > b.Right ? pdfPoint.X - b.Right : 0.0;
                            double dy = pdfPoint.Y < b.Bottom ? b.Bottom - pdfPoint.Y : pdfPoint.Y > b.Top ? pdfPoint.Y - b.Top : 0.0;
                            return Math.Sqrt(dx * dx + dy * dy);
                        });
                        // A small text on top of a large watermark is meant, not the watermark
                        if (at >= 0 && d <= bestDist && IsSlanted(textObjs[at].AngleDeg) && !IsSlanted(textObjs[k].AngleDeg)) bestDist = double.MaxValue;
                        else if (at >= 0 && d >= bestDist - 0.01 && IsSlanted(textObjs[k].AngleDeg)) continue;
                        if (d <= 3.5 && d < bestDist) { bestDist = d; at = k; }
                    }
                    return at;
                }

                int hitIdx = Nearest();
                if (hitIdx < 0)
                {
                    // On a scan the words are part of the picture; the recognised text under it says what they are
                    textObjs = [.. CollectAllPageTextRunsLocked(page, textPage, includeInvisible: true).Where(r => r.IsInvisible && r.Text.Trim().Length > 0)];
                    hitIdx = Nearest();
                }

                if (hitIdx < 0)
                {
                    double w = 140.0, h = 14.0;
                    return new EditableTextBlock(
                        PageIndex: pageIndex,
                        ObjectIndices: [],
                        Bounds: new PdfRect(Math.Max(8.0, pdfPoint.X), pdfPoint.Y + h * 0.65, Math.Max(8.0, pdfPoint.X) + w, Math.Max(8.0, pdfPoint.Y - h * 0.35)),
                        Text: string.Empty,
                        FontSizePt: 11f,
                        FillColor: Colors.Black,
                        IsScannedFallback: true);
                }

                // From here on in the direction of the text, so that a line running up the page is found as one line
                var asOnPage = new Dictionary<CollectedTextRun, CollectedTextRun>(ReferenceEqualityComparer.Instance);
                textObjs = [.. textObjs.Select(t => { CollectedTextRun a = Along(t); asOnPage[a] = t; return a; })];
                CollectedTextRun hitSeed = textObjs[hitIdx];
                double lineYTol = Math.Max(2.5, hitSeed.VisualSizePt * 0.30);
                double xGapMax = Math.Max(5.5, hitSeed.VisualSizePt * 0.55);

                var sameLine = textObjs
                    .Where(t => t.InForm == hitSeed.InForm && t.Window == hitSeed.Window
                             && Math.Abs(t.AngleDeg - hitSeed.AngleDeg) <= 2.0
                             && Math.Abs(t.Box.Bottom - hitSeed.Box.Bottom) <= lineYTol
                             && (ReferenceEquals(t, hitSeed) || SameStyleRun(hitSeed, t)))
                    .OrderBy(t => t.Box.Left)
                    .ToList();

                int seedPos = sameLine.IndexOf(hitSeed);
                if (seedPos < 0) { sameLine.Insert(0, hitSeed); seedPos = 0; }
                int startPos = seedPos, endPos = seedPos;
                while (startPos > 0 && sameLine[startPos].Box.Left - sameLine[startPos - 1].Box.Right <= xGapMax) startPos--;
                while (endPos + 1 < sameLine.Count && sameLine[endPos + 1].Box.Left - sameLine[endPos].Box.Right <= xGapMax) endPos++;

                var cluster = sameLine.Skip(startPos).Take(endPos - startPos + 1).ToList();
                var sbCluster = new StringBuilder();
                for (int c = 0; c < cluster.Count; c++)
                {
                    if (c > 0)
                    {
                        double gap = cluster[c].Box.Left - cluster[c - 1].Box.Right;
                        if (gap > hitSeed.VisualSizePt * GapOfASpace && !sbCluster.ToString().EndsWith(' ') && !cluster[c].Text.StartsWith(' '))
                            sbCluster.Append(' ');
                    }
                    sbCluster.Append(cluster[c].Text);
                }

                cluster = [.. cluster.Select(c => asOnPage[c])];
                hitSeed = asOnPage[hitSeed];
                PdfRect lineBox = new(
                    cluster.Min(c => c.Box.Left),
                    cluster.Max(c => c.Box.Top),
                    cluster.Max(c => c.Box.Right),
                    cluster.Min(c => c.Box.Bottom));

                var detHit = SampleFontStyleAtBoundsLocked(textPage, lineBox, hitSeed, own: cluster);
                bool hitInForm = cluster.Any(c => c.InForm), overPicture = hitSeed.IsInvisible;
                var hit = new EditableTextBlock(
                    PageIndex: pageIndex,
                    ObjectIndices: hitInForm || overPicture ? [] : cluster.Where(c => c.Idx >= 0).Select(c => c.Idx).Distinct().ToArray(),
                    Bounds: lineBox,
                    Text: sbCluster.ToString().Trim(),
                    FontSizePt: detHit.FontSizePt,
                    FillColor: detHit.FillColor,
                    IsScannedFallback: hitInForm || overPicture,
                    DetectedFontFamily: detHit.FontFamily,
                    DetectedBold: detHit.IsBold,
                    DetectedItalic: detHit.IsItalic,
                    BaselineY: Math.Abs(hitSeed.AngleDeg) >= 0.75 ? hitSeed.MatY : (!double.IsNaN(detHit.BaselineY) ? detHit.BaselineY : hitSeed.MatY),
                    OriginX: Math.Abs(hitSeed.AngleDeg) >= 0.75 ? hitSeed.MatX : (!double.IsNaN(detHit.OriginX) ? detHit.OriginX : hitSeed.MatX),
                    TextAngleDeg: hitSeed.AngleDeg,
                    IsInFormXObject: hitInForm,
                    SelectionLineRects: [lineBox],
                    Window: hitSeed.Window);
                return overPicture ? AsPrintedLocked(src.Doc, hit, cluster) : hit;
            }
            finally
            {
                if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                PdfiumNative.FPDF_ClosePage(page);
            }
        }
    }

    /// <summary>
    /// The place of the drawn letters that belong to an unseen text, or -1. <see cref="ShapedText.Placed"/> puts them right before their text.
    /// Without them, deleting or changing Hindi text would leave the old letters on the page.
    /// </summary>
    private static int DrawnLettersLocked(IntPtr page, int textIndex)
    {
        if (textIndex < 1) return -1;
        IntPtr text = PdfiumNative.FPDFPage_GetObject(page, textIndex), shapes = PdfiumNative.FPDFPage_GetObject(page, textIndex - 1);
        if (text == IntPtr.Zero || shapes == IntPtr.Zero || PdfiumNative.FPDFPageObj_GetType(text) != PdfiumNative.FPDF_PAGEOBJ_TEXT
            || PdfiumNative.FPDFPageObj_GetType(shapes) != PdfiumNative.FPDF_PAGEOBJ_PATH
            || !PdfiumNative.FPDFPageObj_GetFillColor(text, out _, out _, out _, out uint alpha) || alpha > 10
            || !PdfiumNative.FPDFPageObj_GetBounds(text, out float tl, out float tb, out float tr, out float tt)
            || !PdfiumNative.FPDFPageObj_GetBounds(shapes, out float sl, out float sb, out float sr, out float st)) return -1;
        bool together = Math.Min(tr, sr) - Math.Max(tl, sl) >= Math.Max(tr - tl, sr - sl) * 0.6 && Math.Min(tt, st) - Math.Max(tb, sb) >= Math.Min(tt - tb, st - sb) * 0.3;
        return together ? textIndex - 1 : -1;
    }

    /// <summary>Takes texts off the page, each with the letters drawn for it.</summary>
    private static void RemoveTextsLocked(IntPtr page, IEnumerable<int> textIndices)
    {
        var gone = new SortedSet<int>();
        foreach (int i in textIndices)
        {
            IntPtr text = PdfiumNative.FPDFPage_GetObject(page, i);
            if (text == IntPtr.Zero || PdfiumNative.FPDFPageObj_GetType(text) != PdfiumNative.FPDF_PAGEOBJ_TEXT) continue;
            gone.Add(i);
            if (DrawnLettersLocked(page, i) is >= 0 and int drawn) gone.Add(drawn);
        }
        foreach (int i in gone.Reverse())
        {
            IntPtr old = PdfiumNative.FPDFPage_GetObject(page, i);
            if (old != IntPtr.Zero && PdfiumNative.FPDFPage_RemoveObject(page, old)) PdfiumNative.FPDFPageObj_Destroy(old);
        }
    }

    private static List<CollectedTextRun> CollectAllPageTextRunsLocked(IntPtr page, IntPtr textPage, bool includeInvisible = false)
    {
        int objCount = PdfiumNative.FPDFPage_CountObjects(page);
        var textObjs = new List<CollectedTextRun>(Math.Min(objCount, 256));
        var fontsInside = new Dictionary<IntPtr, PdfEngine.FontInside>();

        void Collect(IntPtr obj, IntPtr parentForm, int topLevelIdx, PdfiumNative.FS_MATRIX parentMat, bool insideForm, int depth)
        {
            if (depth > 4 || obj == IntPtr.Zero) return;
            int objType = PdfiumNative.FPDFPageObj_GetType(obj);

            if (objType == PdfiumNative.FPDF_PAGEOBJ_FORM)
            {
                PdfiumNative.FS_MATRIX fm = PdfiumNative.FPDFPageObj_GetMatrix(obj, out var m)
                    ? PdfiumNative.FS_MATRIX.Multiply(m, parentMat)
                    : parentMat;
                int subCount = PdfiumNative.FPDFFormObj_CountObjects(obj);
                for (int s = 0; s < subCount; s++)
                    Collect(PdfiumNative.FPDFFormObj_GetObject(obj, s), obj, -1, fm, insideForm: true, depth + 1);
                return;
            }

            if (objType != PdfiumNative.FPDF_PAGEOBJ_TEXT) return;
            if (!PdfiumNative.FPDFPageObj_GetBounds(obj, out float rbl, out float rbb, out float rbr, out float rbt)) return;

            double bl, bb, br, bt;
            if (insideForm)
            {
                (double x1, double y1) = parentMat.Transform(rbl, rbb);
                (double x2, double y2) = parentMat.Transform(rbr, rbt);
                (double x3, double y3) = parentMat.Transform(rbl, rbt);
                (double x4, double y4) = parentMat.Transform(rbr, rbb);
                bl = Math.Min(Math.Min(x1, x2), Math.Min(x3, x4));
                br = Math.Max(Math.Max(x1, x2), Math.Max(x3, x4));
                bb = Math.Min(Math.Min(y1, y2), Math.Min(y3, y4));
                bt = Math.Max(Math.Max(y1, y2), Math.Max(y3, y4));
            }
            else
            {
                bl = rbl; bb = rbb; br = rbr; bt = rbt;
            }

            if (br - bl < 0.5 || bt - bb < 0.5) return;
            bool isInvisible = false;
            try { isInvisible = PdfiumNative.FPDFTextObj_GetTextRenderMode(obj) == PdfiumNative.FPDF_TEXTRENDERMODE_INVISIBLE; }
            catch (EntryPointNotFoundException) { /* Optional PDFium export: keep the default */ }
            if (isInvisible && !includeInvisible) return;
            string txt = ReadTextObjStringLocked(obj, textPage);
            if (string.IsNullOrWhiteSpace(txt) && !includeInvisible) return;

            // A cell of a spreadsheet cuts off what is too long for it. The rest is still in the file, under the cells beside it.
            PdfRect? window = null;
            PdfRect seen = PdfEngine.VisibleAreaLocked(obj, parentMat, new PdfRect(-1e6, 1e6, 1e6, -1e6));
            if (!isInvisible && br - bl > bt - bb && (seen.Left > bl + 1 || seen.Right < br - 1))
            {
                (bl, br, window) = (Math.Max(bl, seen.Left), Math.Min(br, seen.Right), seen);
                if (br - bl < 0.5) return;
            }

            PdfiumNative.FS_MATRIX effMat = PdfiumNative.FPDFPageObj_GetMatrix(obj, out var ownMat)
                ? (insideForm ? PdfiumNative.FS_MATRIX.Multiply(ownMat, parentMat) : ownMat)
                : parentMat;
            double angleDeg = Math.Atan2(effMat.B, effMat.A) * (180.0 / Math.PI);
            if (Math.Abs(angleDeg) < 0.75) angleDeg = 0.0;

            float fsz;
            if (PdfiumNative.FPDFTextObj_GetFontSize(obj, out float rawSz) && rawSz > 0.05f)
            {
                double sy = Math.Sqrt((double)effMat.C * effMat.C + (double)effMat.D * effMat.D);
                double matScaleY = (sy > 0.01 && sy < 400.0) ? sy : 1.0;
                double scaled = rawSz * matScaleY;
                PdfRect along = Along(new PdfRect(bl, bt, br, bb), angleDeg);
                double boxEst = (along.Top - along.Bottom) * 0.92; // the height of the line, also when it runs up or down the page
                // Some fonts claim letters many times as high as they are; the box of their text is then far too high as well
                if (scaled is >= 4.0 and <= MaxTextSize && scaled < boxEst * 0.45 && Math.Abs(effMat.B) < 0.01 * Math.Abs(effMat.A) && effMat.F > bb - 1 && effMat.F < bt + 1)
                {
                    fsz = (float)scaled;
                    (bb, bt) = (Math.Max(bb, effMat.F - scaled * 0.25), Math.Min(bt, effMat.F + scaled * 0.95));
                }
                else if (scaled is >= 4.0 and <= MaxTextSize && (IsSlanted(angleDeg) || boxEst < 3.0 || (scaled <= boxEst * 2.2 && scaled >= boxEst * 0.45)))
                    fsz = (float)scaled;
                else
                    fsz = Math.Clamp((float)boxEst, 5f, MaxTextSize);
            }
            else
            {
                fsz = Math.Clamp((float)((bt - bb) * 0.92), 5f, MaxTextSize);
            }

            Color col = PdfiumNative.FPDFPageObj_GetFillColor(obj, out uint r, out uint g, out uint b, out uint a) && a > 10
                ? Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b)
                : !insideForm && DrawnLettersLocked(page, topLevelIdx) is >= 0 and int drawn && PdfiumNative.FPDFPageObj_GetFillColor(PdfiumNative.FPDFPage_GetObject(page, drawn), out r, out g, out b, out _)
                    ? Color.FromRgb((byte)r, (byte)g, (byte)b)
                    : Colors.Black;

            var (fam, isBold, isItalic) = DetectFontFromTextObjectLocked(obj, effMat, txt, fontsInside);
            textObjs.Add(new CollectedTextRun(topLevelIdx, obj, parentForm, new PdfRect(bl, bt, br, bb), txt, fsz, col, angleDeg, insideForm, effMat.E, effMat.F, fam, isBold, isItalic, isInvisible, window));
        }

        for (int i = 0; i < objCount; i++)
            Collect(PdfiumNative.FPDFPage_GetObject(page, i), IntPtr.Zero, i, PdfiumNative.FS_MATRIX.Identity, insideForm: false, depth: 0);

        return textObjs;
    }

    private static List<List<CollectedTextRun>> GroupRunsIntoVisualLines(List<CollectedTextRun> runs)
    {
        var sorted = runs.OrderByDescending(r => (r.Box.Bottom + r.Box.Top) * 0.5).ThenBy(r => r.Box.Left).ToList();
        var lines = new List<List<CollectedTextRun>>();
        foreach (CollectedTextRun run in sorted)
        {
            double midY = (run.Box.Bottom + run.Box.Top) * 0.5;
            double tol = Math.Max(2.8, run.VisualSizePt * 0.36);
            List<CollectedTextRun>? targetLine = null;
            foreach (var line in lines)
            {
                double lineMidY = (line[0].Box.Bottom + line[0].Box.Top) * 0.5;
                if (Math.Abs(midY - lineMidY) <= tol)
                {
                    targetLine = line;
                    break;
                }
            }
            if (targetLine is null)
            {
                targetLine = [run];
                lines.Add(targetLine);
            }
            else
            {
                targetLine.Add(run);
            }
        }
        foreach (var line in lines)
            line.Sort((a, b) => a.Box.Left.CompareTo(b.Box.Left));
        return lines;
    }

    /// <summary>The box as seen when the text runs from left to right. Text that runs up or down the page has its line height in the width of its box.</summary>
    private static PdfRect Along(PdfRect b, double angleDeg) => Math.Abs(angleDeg - Math.Round(angleDeg / 90) * 90) > 2 ? b : ((((int)Math.Round(angleDeg / 90) % 4) + 4) % 4) switch
    {
        1 => new(b.Bottom, -b.Left, b.Top, -b.Right),
        2 => new(-b.Right, -b.Bottom, -b.Left, -b.Top),
        3 => new(-b.Top, b.Right, -b.Bottom, b.Left),
        _ => b
    };

    /// <summary>Neither along nor across the page, such as a watermark. The box around such a text also holds much that does not belong to it.</summary>
    private static bool IsSlanted(double angleDeg) => Math.Abs(angleDeg - Math.Round(angleDeg / 90) * 90) > 2;

    /// <summary>The place of a text: its box, or for a slanted one a row of small boxes along its line.</summary>
    private static List<PdfRect> Strips(CollectedTextRun r)
    {
        if (!IsSlanted(r.AngleDeg)) return [r.Box];
        double a = r.AngleDeg * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a), size = Math.Max(2, r.VisualSizePt);
        double w = r.Box.Right - r.Box.Left, h = r.Box.Top - r.Box.Bottom;
        double length = Math.Max(size * 0.3, Math.Abs(cos) > Math.Abs(sin) ? (w - size * 0.7 * Math.Abs(sin)) / Math.Abs(cos) : (h - size * 0.7 * Math.Abs(cos)) / Math.Abs(sin));
        var row = new List<PdfRect>();
        double half = size * 0.3;
        for (double along = 0; ; along += half)
        {
            along = Math.Min(along, length);
            foreach (double up in new[] { -0.1, 0.2, 0.5, 0.8 })
            {
                double x = r.MatX + cos * along - sin * up * size, y = r.MatY + sin * along + cos * up * size;
                row.Add(new PdfRect(x - half, y + half, x + half, y - half));
            }
            if (along >= length || row.Count > 4000) return row;
        }
    }

    /// <summary>
    /// A marked place can hold texts of several directions: words, and a watermark across them. What was marked is the direction
    /// whose texts together have the same outline as the marked place.
    /// </summary>
    private static List<CollectedTextRun> OneDirection(List<CollectedTextRun> runs, IReadOnlyList<PdfRect> bands)
    {
        if (runs.Count < 2) return runs;
        var ways = runs.GroupBy(r => Math.Round(r.AngleDeg / 3)).ToList();
        if (ways.Count < 2) return runs;
        double Fits(IEnumerable<CollectedTextRun> way)
        {
            double l = way.Min(r => r.Box.Left), t = way.Max(r => r.Box.Top), rr = way.Max(r => r.Box.Right), b = way.Min(r => r.Box.Bottom);
            double bl = bands.Min(x => Math.Min(x.Left, x.Right)), br = bands.Max(x => Math.Max(x.Left, x.Right)), bb = bands.Min(x => Math.Min(x.Bottom, x.Top)), bt = bands.Max(x => Math.Max(x.Bottom, x.Top));
            double both = Math.Max(0, Math.Min(rr, br) - Math.Max(l, bl)) * Math.Max(0, Math.Min(t, bt) - Math.Max(b, bb));
            double alike = both / Math.Max(1, (rr - l) * (t - b) + (br - bl) * (bt - bb) - both);
            // Words under a watermark can have its outline too, but they fill only a part of it
            double filled = way.Any(r => IsSlanted(r.AngleDeg)) ? 1 : way.Sum(r => bands.Max(x => Math.Max(0, Math.Min(r.Box.Right, x.Right) - Math.Max(r.Box.Left, x.Left)) * Math.Max(0, Math.Min(r.Box.Top, x.Top) - Math.Max(r.Box.Bottom, x.Bottom)))) / Math.Max(1, bands.Sum(x => (x.Right - x.Left) * (x.Top - x.Bottom)));
            return alike * Math.Min(1, filled * 1.4);
        }
        return [.. ways.OrderByDescending(Fits).First()];
    }

    private static CollectedTextRun Along(CollectedTextRun r)
    {
        PdfRect at = Along(new PdfRect(r.MatX, r.MatY, r.MatX, r.MatY), r.AngleDeg);
        return r with { Box = Along(r.Box, r.AngleDeg), MatX = at.Left, MatY = at.Bottom };
    }

    private static CollectedTextRun PickDominantStyleRun(List<CollectedTextRun> runs)
    {
        return runs
            .GroupBy(r => (r.FontFamily, r.IsBold, r.IsItalic, SizeKey: (int)Math.Round(r.VisualSizePt * 2.0)))
            .OrderByDescending(g => g.Sum(x => Math.Max(1, x.Text.Length)))
            .First()
            .First();
    }

    private readonly record struct DetectedTextStyle(
        string FontFamily,
        bool IsBold,
        bool IsItalic,
        float FontSizePt,
        Color FillColor,
        double BaselineY,
        double OriginX);

    /// <param name="own">Only letters of these pieces: in the same place can also stand what the cell beside it cuts off.</param>
    private static DetectedTextStyle SampleFontStyleAtBoundsLocked(
        IntPtr textPage,
        PdfRect box,
        CollectedTextRun? fallbackRun,
        float fallbackSizePt = 11f,
        Color? fallbackColor = null,
        IReadOnlyList<CollectedTextRun>? own = null)
    {
        string defFam = fallbackRun?.FontFamily ?? "Helvetica";
        bool defBold = fallbackRun?.IsBold ?? false;
        bool defItalic = fallbackRun?.IsItalic ?? false;
        float defSize = fallbackRun?.VisualSizePt ?? fallbackSizePt;
        Color defCol = fallbackRun?.Color ?? fallbackColor ?? Colors.Black;

        // In the box around a slanted text stand many letters that are not its own
        if (textPage == IntPtr.Zero || (fallbackRun is not null && IsSlanted(fallbackRun.AngleDeg)))
            return new DetectedTextStyle(defFam, defBold, defItalic, defSize, defCol, double.NaN, double.NaN);

        int count = PdfiumNative.FPDFText_CountChars(textPage);
        if (count <= 0)
            return new DetectedTextStyle(defFam, defBold, defItalic, defSize, defCol, double.NaN, double.NaN);

        var styleCounts = new Dictionary<(string Fam, bool Bold, bool Italic), int>();
        var fontsInside = new Dictionary<IntPtr, PdfEngine.FontInside>();
        var sizes = new List<double>(32);
        var baselines = new List<double>(32);
        double minOriginX = double.PositiveInfinity;
        Color? sampledColor = null;
        byte[] fontBuf = new byte[128];

        for (int i = 0; i < count; i++)
        {
            uint cp = PdfiumNative.FPDFText_GetUnicode(textPage, i);
            if (cp <= 32 || cp == 0xFEFF) continue;

            if (!PdfiumNative.FPDFText_GetCharBox(textPage, i, out double cl, out double cr, out double cb, out double ct)) continue;
            double cx = (cl + cr) * 0.5, cy = (cb + ct) * 0.5;
            if (cx < box.Left - 0.5 || cx > box.Right + 0.5 || cy < box.Bottom - 0.5 || cy > box.Top + 0.5) continue;
            if (own is not null && PdfiumNative.FPDFText_GetTextObject(textPage, i) is var of && of != IntPtr.Zero && !own.Any(r => r.ObjHandle == of)) continue;

            double rawSz = PdfiumNative.FPDFText_GetFontSize(textPage, i);
            double visSz = rawSz;
            try
            {
                if (PdfiumNative.FPDFText_GetMatrix(textPage, i, out var cm))
                {
                    double sy = Math.Sqrt((double)cm.C * cm.C + (double)cm.D * cm.D);
                    if (sy > 0.05 && sy < 200.0 && Math.Abs(sy - 1.0) > 0.03)
                    {
                        double cand = rawSz * sy;
                        double glyphH = Math.Max(1.0, ct - cb);
                        if (Math.Abs(cand - glyphH * 1.15) < Math.Abs(rawSz - glyphH * 1.15))
                            visSz = cand;
                    }
                }
            }
            catch (EntryPointNotFoundException) { /* Optional PDFium export: keep the default */ }
            if (visSz is >= 4.0 and <= MaxTextSize) sizes.Add(visSz);

            if (PdfiumNative.FPDFText_GetCharOrigin(textPage, i, out double ox, out double oy))
            {
                if (!double.IsNaN(oy) && !double.IsInfinity(oy)) baselines.Add(oy);
                if (!double.IsNaN(ox) && !double.IsInfinity(ox) && ox < minOriginX) minOriginX = ox;
            }

            if (sampledColor is null && PdfiumNative.FPDFText_GetFillColor(textPage, i, out uint r, out uint g, out uint b, out uint a) && a > 10)
                sampledColor = Color.FromArgb((byte)a, (byte)r, (byte)g, (byte)b);

            int charWeight = -1;
            try { charWeight = PdfiumNative.FPDFText_GetFontWeight(textPage, i); }
            catch (EntryPointNotFoundException) { /* Optional PDFium export: keep the default */ }

            uint fLen = PdfiumNative.FPDFText_GetFontInfo(textPage, i, fontBuf, (uint)fontBuf.Length, out int fFlags);
            if (fLen > 1)
            {
                string rawName = Encoding.UTF8.GetString(fontBuf, 0, (int)Math.Min(fLen, (uint)fontBuf.Length)).TrimEnd('\0');
                (rawName, charWeight) = PdfEngine.NameAndWeight(PdfEngine.FontOf(textPage, i), rawName, charWeight, fontsInside);
                bool isBold = charWeight >= 600 || IsBoldFontName(rawName) || (fFlags & 0x00040000) != 0 || defBold;
                bool isItalic = IsItalicFontName(rawName) || (fFlags & 0x00000040) != 0 || defItalic;
                string fam = ResolveIntelligentFamily(rawName, rawName, fFlags, string.Empty);
                var key = (fam, isBold, isItalic);
                styleCounts[key] = styleCounts.TryGetValue(key, out int prev) ? prev + 1 : 1;
            }
        }

        string bestFam = defFam;
        bool bestBold = defBold;
        bool bestItalic = defItalic;
        if (styleCounts.Count > 0)
        {
            var top = styleCounts.OrderByDescending(kv => kv.Value).First().Key;
            bestFam = top.Fam;
            bestBold = top.Bold || defBold;
            bestItalic = top.Italic || defItalic;
        }

        float bestSize = defSize;
        if (sizes.Count > 0)
        {
            sizes.Sort();
            double medChar = sizes[sizes.Count / 2];
            if (fallbackRun is null || Math.Abs(medChar - defSize) <= Math.Max(1.8, defSize * 0.25))
                bestSize = (float)Math.Clamp(medChar, 4.0, 144.0);
            else if (medChar > defSize * 1.1 && medChar <= (box.Top - box.Bottom) * 1.45)
                bestSize = (float)Math.Clamp(medChar, 4.0, 144.0);
        }

        double bestBaseY = double.NaN;
        if (baselines.Count > 0)
        {
            baselines.Sort();
            bestBaseY = baselines[baselines.Count / 2];
        }

        return new DetectedTextStyle(
            bestFam, bestBold, bestItalic,
            (float)Math.Round(bestSize * 2.0) / 2.0f,
            sampledColor ?? defCol,
            bestBaseY,
            double.IsInfinity(minOriginX) ? double.NaN : minOriginX);
    }

    private static string ReadTextObjStringLocked(IntPtr textObj, IntPtr textPage)
    {
        if (textPage == IntPtr.Zero) return string.Empty;
        uint byteLen = PdfiumNative.FPDFTextObj_GetText(textObj, textPage, null, 0);
        if (byteLen <= 2) return string.Empty;
        var buf = new ushort[byteLen / 2];
        uint got = PdfiumNative.FPDFTextObj_GetText(textObj, textPage, buf, byteLen);
        int chars = (int)(got / 2);
        while (chars > 0 && buf[chars - 1] == 0) chars--;
        if (chars <= 0) return string.Empty;
        var ca = new char[chars];
        for (int i = 0; i < chars; i++) ca[i] = (char)buf[i];
        return new string(ca);
    }

    private static readonly string[] FormResourceCategories =
        ["/Font", "/XObject", "/ExtGState", "/ColorSpace", "/Pattern", "/Shading", "/Properties"];

    /// <summary>
    /// Inlines /Subtype /Form XObjects on <paramref name="pageIndex"/> into the top-level page content stream
    /// (preserving /Matrix transforms, /BBox clips, and collision-free merged /Resources) so PDFium's top-level
    /// FPDFPage_RemoveObject + FPDFPage_GenerateContent can cleanly delete/edit text inside Form XObjects with
    /// zero ghost selectable text remaining.
    /// </summary>
    internal static bool TryUnwrapFormXObjectsOnPage(byte[] pdfBytes, string? password, int pageIndex, out byte[] unwrappedBytes)
    {
        unwrappedBytes = pdfBytes;
        try
        {
            using PdfDocument doc = OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);
            if (pageIndex < 0 || pageIndex >= doc.PageCount) return false;

            PdfPage page = doc.Pages[pageIndex];
            // The result replaces the page's /Contents, so one undecodable part must abort the rewrite instead of vanishing.
            byte[]? rawPageStream = ReadCombinedPageContentBytes(page);
            if (rawPageStream is null)
            {
                AppLogger.Warn("EditText", $"Form XObject unwrap skipped on page {pageIndex + 1}: a content stream could not be decoded");
                return false;
            }
            if (rawPageStream.Length == 0) return false;

            // Ensure page has its own /Resources (copying any inherited /Parent /Resources without overwriting existing indirect refs)
            PdfDictionary? pageRes = page.Elements.GetDictionary("/Resources");
            if (pageRes is null)
            {
                pageRes = new PdfDictionary(doc);
                PdfDictionary? parent = page.Elements.GetDictionary("/Parent");
                int guard = 0;
                while (parent is not null && guard++ < 16)
                {
                    PdfDictionary? inh = parent.Elements.GetDictionary("/Resources");
                    if (inh is not null)
                    {
                        foreach (string key in inh.Elements.Keys)
                        {
                            if (!pageRes.Elements.ContainsKey(key) && inh.Elements[key] is { } val)
                                pageRes.Elements[key] = val is PdfReference ? val : val.Clone();
                        }
                        break;
                    }
                    parent = parent.Elements.GetDictionary("/Parent");
                }
                page.Elements["/Resources"] = pageRes;
            }

            int renameCounter = 0;
            int expandedCount = 0;

            static bool IsPdfWhitespace(char ch) => ch is ' ' or '\t' or '\r' or '\n' or '\f' or '\0';
            static bool IsPdfDelimiter(char ch) => ch is '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%';

            static string MergeResourceSubDict(
                PdfDocument d,
                PdfDictionary targetRes,
                string catKey,
                string origKey,
                PdfItem item,
                ref int counter)
            {
                PdfDictionary? catDict = targetRes.Elements.GetDictionary(catKey);
                if (catDict is null)
                {
                    catDict = new PdfDictionary(d);
                    targetRes.Elements[catKey] = catDict;
                }
                string cleanOrig = origKey.StartsWith('/') ? origKey[1..] : origKey;
                var sbSafe = new StringBuilder(cleanOrig.Length);
                foreach (char ch in cleanOrig)
                    sbSafe.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
                string suffix = sbSafe.Length > 0 ? sbSafe.ToString() : "R";
                string newKey;
                do
                {
                    counter++;
                    newKey = $"/KKF{counter}_{suffix}";
                } while (catDict.Elements.ContainsKey(newKey));

                catDict.Elements[newKey] = item is PdfReference ? item : item.Clone();
                return newKey;
            }

            string RewriteAndExpandStream(string content, PdfDictionary scopeRes, Dictionary<string, string>? renameMap, int depth)
            {
                var sb = new StringBuilder(content.Length + 256);
                int n = content.Length;
                int i = 0;
                int dictDepth = 0;

                while (i < n)
                {
                    char c = content[i];

                    // 1. Comment
                    if (c == '%')
                    {
                        int start = i;
                        while (i < n && content[i] != '\n' && content[i] != '\r') i++;
                        sb.Append(content, start, i - start);
                        continue;
                    }

                    // 2. Literal string (...) with balanced nested parens and backslash escapes
                    if (c == '(')
                    {
                        int start = i++;
                        int parenDepth = 1;
                        while (i < n && parenDepth > 0)
                        {
                            if (content[i] == '\\' && i + 1 < n) { i += 2; continue; }
                            if (content[i] == '(') parenDepth++;
                            else if (content[i] == ')') parenDepth--;
                            i++;
                        }
                        sb.Append(content, start, i - start);
                        continue;
                    }

                    // 3. Dictionary delimiters << >> or hex string <...>
                    if (c == '<')
                    {
                        if (i + 1 < n && content[i + 1] == '<')
                        {
                            dictDepth++;
                            sb.Append("<<");
                            i += 2;
                            continue;
                        }
                        int start = i++;
                        while (i < n && content[i] != '>') i++;
                        if (i < n) i++;
                        sb.Append(content, start, i - start);
                        continue;
                    }
                    if (c == '>' && i + 1 < n && content[i + 1] == '>')
                    {
                        if (dictDepth > 0) dictDepth--;
                        sb.Append(">>");
                        i += 2;
                        continue;
                    }

                    // 4. Inline image BI ... ID <binary> EI (preserve verbatim)
                    if (c == 'B' && i + 1 < n && content[i + 1] == 'I' &&
                        (i == 0 || IsPdfWhitespace(content[i - 1]) || IsPdfDelimiter(content[i - 1])) &&
                        (i + 2 >= n || IsPdfWhitespace(content[i + 2]) || IsPdfDelimiter(content[i + 2])))
                    {
                        int start = i;
                        int idPos = content.IndexOf("ID", i + 2, StringComparison.Ordinal);
                        if (idPos > i)
                        {
                            int scan = idPos + 3;
                            int eiPos = -1;
                            while (scan + 2 <= n)
                            {
                                int cand = content.IndexOf("EI", scan, StringComparison.Ordinal);
                                if (cand < 0) break;
                                bool beforeOk = cand > 0 && IsPdfWhitespace(content[cand - 1]);
                                bool afterOk = cand + 2 >= n || IsPdfWhitespace(content[cand + 2]) || IsPdfDelimiter(content[cand + 2]);
                                if (beforeOk && afterOk) { eiPos = cand + 2; break; }
                                scan = cand + 2;
                            }
                            if (eiPos > start)
                            {
                                sb.Append(content, start, eiPos - start);
                                i = eiPos;
                                continue;
                            }
                        }
                    }

                    // 5. Name token /Name — check for "/Name Do" Form XObject invocation or resource rename
                    if (c == '/')
                    {
                        int nameStart = i++;
                        while (i < n && !IsPdfWhitespace(content[i]) && !IsPdfDelimiter(content[i])) i++;
                        string origName = content[nameStart..i];

                        // Look ahead across whitespace to see if this is an immediate "/Name Do" operator (outside inline dicts)
                        if (dictDepth == 0 && depth < 4)
                        {
                            int j = i;
                            while (j < n && IsPdfWhitespace(content[j])) j++;
                            if (j + 2 <= n && content[j] == 'D' && content[j + 1] == 'o' &&
                                (j + 2 >= n || IsPdfWhitespace(content[j + 2]) || IsPdfDelimiter(content[j + 2])))
                            {
                                PdfDictionary? xobjs = scopeRes.Elements.GetDictionary("/XObject");
                                PdfDictionary? formDict = xobjs?.Elements.GetDictionary(origName);
                                if (formDict is not null &&
                                    string.Equals(formDict.Elements.GetName("/Subtype"), "/Form", StringComparison.Ordinal) &&
                                    formDict.Stream is not null)
                                {
                                    byte[]? formBytes = TryDecodeStream(formDict);

                                    if (formBytes is { Length: > 0 })
                                    {
                                        string formStreamStr = Encoding.Latin1.GetString(formBytes);
                                        PdfDictionary? formOwnRes = formDict.Elements.GetDictionary("/Resources");
                                        PdfDictionary childLookupRes = formOwnRes ?? scopeRes;
                                        Dictionary<string, string>? childRename = null;

                                        if (formOwnRes is not null && !ReferenceEquals(formOwnRes, pageRes))
                                        {
                                            childRename = new Dictionary<string, string>(StringComparer.Ordinal);
                                            foreach (string cat in FormResourceCategories)
                                            {
                                                PdfDictionary? sub = formOwnRes.Elements.GetDictionary(cat);
                                                if (sub is null) continue;
                                                foreach (string rKey in sub.Elements.Keys.ToList())
                                                {
                                                    if (sub.Elements[rKey] is not { } rItem) continue;
                                                    if (!childRename.ContainsKey(rKey))
                                                    {
                                                        string mappedKey = MergeResourceSubDict(doc, pageRes, cat, rKey, rItem, ref renameCounter);
                                                        childRename[rKey] = mappedKey;
                                                    }
                                                }
                                            }
                                        }
                                        else if (renameMap is not null)
                                        {
                                            childRename = renameMap;
                                        }

                                        string expandedForm = RewriteAndExpandStream(formStreamStr, childLookupRes, childRename, depth + 1);
                                        expandedCount++;

                                        sb.Append("\nq\n");
                                        if (formDict.Elements.GetArray("/Matrix") is PdfArray mArr && mArr.Elements.Count >= 6)
                                        {
                                            double ma = mArr.Elements.GetReal(0), mb = mArr.Elements.GetReal(1);
                                            double mc = mArr.Elements.GetReal(2), md = mArr.Elements.GetReal(3);
                                            double me = mArr.Elements.GetReal(4), mf = mArr.Elements.GetReal(5);
                                            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.######} {1:0.######} {2:0.######} {3:0.######} {4:0.######} {5:0.######} cm\n", ma, mb, mc, md, me, mf);
                                        }
                                        if (formDict.Elements.GetArray("/BBox") is PdfArray bArr && bArr.Elements.Count >= 4)
                                        {
                                            double bx1 = bArr.Elements.GetReal(0), by1 = bArr.Elements.GetReal(1);
                                            double bx2 = bArr.Elements.GetReal(2), by2 = bArr.Elements.GetReal(3);
                                            double bw = Math.Abs(bx2 - bx1), bh = Math.Abs(by2 - by1);
                                            if (bw > 0.5 && bh > 0.5)
                                            {
                                                sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.####} {1:0.####} {2:0.####} {3:0.####} re W n\n",
                                                    Math.Min(bx1, bx2), Math.Min(by1, by2), bw, bh);
                                            }
                                        }
                                        sb.Append(expandedForm);
                                        sb.Append("\nQ\n");
                                        i = j + 2;
                                        continue;
                                    }
                                }
                            }
                        }

                        if (dictDepth == 0 && renameMap is not null && renameMap.TryGetValue(origName, out string? mapped))
                            sb.Append(mapped);
                        else
                            sb.Append(origName);
                        continue;
                    }

                    sb.Append(c);
                    i++;
                }

                return sb.ToString();
            }

            string origText = Encoding.Latin1.GetString(rawPageStream);
            string rewritten = RewriteAndExpandStream(origText, pageRes, renameMap: null, depth: 0);
            if (expandedCount == 0) return false;

            var newContent = new PdfDictionary(doc);
            newContent.CreateStream(Encoding.Latin1.GetBytes(rewritten));
            doc.Internals.AddObject(newContent);
            page.Elements["/Contents"] = newContent.Reference!;

            using var msOut = new MemoryStream(pdfBytes.Length + 32768);
            doc.Save(msOut, closeStream: false);
            unwrappedBytes = msOut.ToArray();
            AppLogger.Action("EditText", $"Unwrapped {expandedCount} Form XObject(s) on page {pageIndex + 1} for clean vector text edit/delete");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("EditText", $"Form XObject unwrap fallback on page {pageIndex + 1}", ex.Message);
            return false;
        }
    }

    /// <summary>Decoded stream bytes, or null when any filter is unsupported or the data is corrupt.</summary>
    internal static byte[]? TryDecodeStream(PdfDictionary dict)
    {
        try
        {
            byte[]? decoded = dict.Stream?.UnfilteredValue;
            // PDFsharp does not throw for an unsupported filter: it returns this placeholder text as if it were the content.
            return decoded is null || Encoding.Latin1.GetString(decoded, 0, Math.Min(decoded.Length, 40)).Contains("Cannot decode filter", StringComparison.Ordinal)
                ? null
                : decoded;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("TextEditor", "Content stream could not be decoded", ex.Message);
            return null;
        }
    }

    /// <summary>All content stream parts joined, or null when any part cannot be decoded.</summary>
    private static byte[]? ReadCombinedPageContentBytes(PdfPage page)
    {
        PdfItem? raw = page.Elements["/Contents"];
        if (raw is PdfReference rawRef) raw = rawRef.Value;
        if (raw is PdfDictionary single && single.Stream is not null)
        {
            return TryDecodeStream(single);
        }
        if (raw is PdfArray arr)
        {
            using var ms = new MemoryStream();
            for (int i = 0; i < arr.Elements.Count; i++)
            {
                if (arr.Elements.GetObject(i) is PdfDictionary part && part.Stream is not null)
                {
                    byte[]? b = TryDecodeStream(part);
                    if (b is null) return null;
                    ms.Write(b, 0, b.Length);
                    ms.WriteByte((byte)'\n');
                }
            }
            return ms.ToArray();
        }
        return [];
    }

    /// <summary>
    /// Surgically deletes EVERY selected line and word on a page — removes fully-covered vector text objects cleanly,
    /// splits partially-selected first/last runs at exact character boundaries (preserving unselected prefix/suffix text
    /// at their original position &amp; font), and camouflage-patches Form XObject / scanned OCR lines per line band.
    /// </summary>
    public static byte[] DeleteTextSelectionOnPage(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        IReadOnlyList<PdfRect> selectionRects)
    {
        byte[] cut = DeleteTextSelectionOnPageCore(pdfBytes, password, pageIndex, selectionRects, allowFormUnwrap: true, exact: true, out IReadOnlyList<PdfRect>? narrow);
        if (PageCheck.Same(pdfBytes, cut, password, pageIndex, narrow ?? selectionRects, 8, out string found)) return cut;
        cut = DeleteTextSelectionOnPageCore(pdfBytes, password, pageIndex, selectionRects, allowFormUnwrap: true, exact: false, out narrow);
        return PageCheck.Same(pdfBytes, cut, password, pageIndex, narrow ?? selectionRects, 8, out found) ? cut : throw PageCheck.Refused("EditText", pageIndex, found);
    }

    private static byte[] DeleteTextSelectionOnPageCore(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        IReadOnlyList<PdfRect> selectionRects,
        bool allowFormUnwrap,
        bool exact,
        out IReadOnlyList<PdfRect>? slantedPlaces)
    {
        slantedPlaces = null;
        if (selectionRects.Count == 0) return pdfBytes;
        var sw = Stopwatch.StartNew();

        var covered = new List<PdfRect>();
        var camouflageIndices = new List<int>();

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdfBytes, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount) return pdfBytes;

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero) return pdfBytes;
            IntPtr textPage = PdfiumNative.FPDFText_LoadPage(page);

            var loadedFonts = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var runs = CollectAllPageTextRunsLocked(page, textPage, includeInvisible: true);
                List<CollectedTextRun> under = [.. runs.Where(r => selectionRects.Any(b => Math.Min(r.Box.Right, b.Right) - Math.Max(r.Box.Left, b.Left) > 0.5
                    && Math.Min(r.Box.Top, b.Top) - Math.Max(r.Box.Bottom, b.Bottom) >= Math.Min(r.Box.Top - r.Box.Bottom, b.Top - b.Bottom) * 0.4))];
                double? way = null;
                List<Point>? recognised = null;
                if (under.Count > 0)
                {
                    List<CollectedTextRun> meant = OneDirection(under, selectionRects);
                    way = meant[0].AngleDeg;
                    runs.RemoveAll(r => Math.Abs(r.AngleDeg - way.Value) > 4);
                    if (meant.TrueForAll(r => r.IsInvisible))
                    {
                        meant = RecognisedIn(meant, selectionRects);
                        runs.RemoveAll(r => r.IsInvisible && !meant.Contains(r));
                        recognised = [.. meant.Select(r => new Point(r.MatX, r.MatY))];
                    }
                    // Along the line of a slanted text, and only where it was marked
                    if (IsSlanted(way.Value)) slantedPlaces = [.. meant.SelectMany(Strips).Where(s => selectionRects.Any(b => (s.Left + s.Right) / 2 >= b.Left - 1 && (s.Left + s.Right) / 2 <= b.Right + 1 && (s.Top + s.Bottom) / 2 >= b.Bottom - 1 && (s.Top + s.Bottom) / 2 <= b.Top + 1))];
                }
                var toRemoveTopIds = new HashSet<int>();
                var toRemoveFormObjs = new List<(IntPtr ParentForm, IntPtr ObjHandle)>();
                var seenFormObjs = new HashSet<nint>();
                var preservedFragments = new List<(string Text, double OriginX, double BaselineY, double AngleDeg, float SizePt, Color Color, string FontChoice)>();
                var camouflageBands = new List<(PdfRect Rect, Color Bg)>();

                int charCount = textPage != IntPtr.Zero ? PdfiumNative.FPDFText_CountChars(textPage) : 0;
                var charEntries = new List<(char Ch, double L, double R, double B, double T, double Ox, double Oy)>(Math.Min(charCount, 4096));
                for (int ci = 0; ci < charCount; ci++)
                {
                    uint cp = PdfiumNative.FPDFText_GetUnicode(textPage, ci);
                    if (cp == 0 || cp == 0xFEFF) continue;
                    if (!PdfiumNative.FPDFText_GetCharBox(textPage, ci, out double cl, out double cr, out double cb, out double ct)) continue;
                    double ox = cl, oy = cb;
                    if (PdfiumNative.FPDFText_GetCharOrigin(textPage, ci, out double gx, out double gy) && !double.IsNaN(gx) && !double.IsNaN(gy))
                    {
                        ox = gx; oy = gy;
                    }
                    if (cp <= char.MaxValue)
                        charEntries.Add(((char)cp, cl, cr, cb, ct, ox, oy));
                }

                static bool IsPointInAnyBand(double cx, double cy, IReadOnlyList<PdfRect> bands)
                {
                    foreach (PdfRect b in bands)
                    {
                        double bL = Math.Min(b.Left, b.Right) - 0.6;
                        double bR = Math.Max(b.Left, b.Right) + 0.6;
                        double bB = Math.Min(b.Bottom, b.Top) - 0.6;
                        double bT = Math.Max(b.Bottom, b.Top) + 0.6;
                        if (cx >= bL && cx <= bR && cy >= bB && cy <= bT) return true;
                    }
                    return false;
                }

                var bandHitVector = new bool[selectionRects.Count];
                for (int ri = 0; ri < runs.Count; ri++)
                {
                    CollectedTextRun run = runs[ri];
                    double tW = Math.Max(0.5, run.Box.Right - run.Box.Left);
                    double tH = Math.Max(0.5, run.Box.Top - run.Box.Bottom);
                    double bestCovX = 0.0;
                    bool overlapsAny = false;

                    for (int bi = 0; bi < selectionRects.Count; bi++)
                    {
                        PdfRect b = selectionRects[bi];
                        double bL = Math.Min(b.Left, b.Right), bR = Math.Max(b.Left, b.Right);
                        double bB = Math.Min(b.Bottom, b.Top), bT = Math.Max(b.Bottom, b.Top);
                        double bW = Math.Max(0.5, bR - bL), bH = Math.Max(0.5, bT - bB);
                        double ox = Math.Min(run.Box.Right, bR) - Math.Max(run.Box.Left, bL);
                        double oy = Math.Min(run.Box.Top, bT) - Math.Max(run.Box.Bottom, bB);
                        if (oy < Math.Min(tH, bH) * 0.40) continue;
                        double minReqX = Math.Min(Math.Min(tW, bW) * 0.25, 1.2);
                        if (ox < Math.Max(0.5, minReqX)) continue;

                        overlapsAny = true;
                        bestCovX = Math.Max(bestCovX, ox / tW);
                        if (!run.IsInvisible) bandHitVector[bi] = true;
                    }

                    if (!overlapsAny) continue;

                    if (run.InForm)
                    {
                        if (run.ParentFormHandle != IntPtr.Zero && run.ObjHandle != IntPtr.Zero && seenFormObjs.Add((nint)run.ObjHandle))
                            toRemoveFormObjs.Add((run.ParentFormHandle, run.ObjHandle));
                    }
                    else if (run.Idx >= 0)
                    {
                        toRemoveTopIds.Add(run.Idx);
                    }
                    else
                    {
                        continue;
                    }

                    // Invisible (3 Tr OCR) text is removed outright; visible vector runs (top-level or Form XObject) preserve unselected prefix/suffix text
                    if (!run.IsInvisible && bestCovX < 0.88 && charEntries.Count > 0)
                    {
                        var runChars = charEntries
                            .Where(c =>
                            {
                                double cx = (c.L + c.R) * 0.5, cy = (c.B + c.T) * 0.5;
                                return cx >= run.Box.Left - 0.8 && cx <= run.Box.Right + 0.8
                                    && cy >= run.Box.Bottom - 0.8 && cy <= run.Box.Top + 0.8;
                            })
                            .OrderBy(c => c.L)
                            .ToList();

                        if (runChars.Count > 0)
                        {
                            var keptSegments = new List<List<(char Ch, double L, double R, double B, double T, double Ox, double Oy)>>();
                            List<(char Ch, double L, double R, double B, double T, double Ox, double Oy)>? curSeg = null;
                            foreach (var ch in runChars)
                            {
                                bool selChar = IsPointInAnyBand((ch.L + ch.R) * 0.5, (ch.B + ch.T) * 0.5, selectionRects);
                                if (!selChar)
                                {
                                    if (curSeg is null) { curSeg = []; keptSegments.Add(curSeg); }
                                    curSeg.Add(ch);
                                }
                                else
                                {
                                    curSeg = null;
                                }
                            }

                            foreach (var seg in keptSegments)
                            {
                                var sbSeg = new StringBuilder(seg.Count);
                                for (int k = 0; k < seg.Count; k++)
                                {
                                    if (k > 0 && seg[k].L - seg[k - 1].R > run.VisualSizePt * 0.22 && !sbSeg.ToString().EndsWith(' ') && seg[k].Ch != ' ')
                                        sbSeg.Append(' ');
                                    sbSeg.Append(seg[k].Ch);
                                }
                                string segText = sbSeg.ToString().Trim();
                                if (string.IsNullOrEmpty(segText)) continue;

                                var detSeg = SampleFontStyleAtBoundsLocked(textPage, run.Box, run, own: [run]);
                                string fontChoice = BuildEditFontChoice(detSeg.FontFamily, detSeg.IsBold, detSeg.IsItalic, segText);
                                double segBaseY = !double.IsNaN(detSeg.BaselineY) ? detSeg.BaselineY : seg[0].Oy;
                                preservedFragments.Add((segText, seg[0].Ox, segBaseY, run.AngleDeg, detSeg.FontSizePt, detSeg.FillColor, fontChoice));
                            }
                        }
                    }
                }

                for (int bi = 0; bi < selectionRects.Count; bi++)
                {
                    if (!bandHitVector[bi])
                        camouflageIndices.Add(bi);
                }

                // What is painted over are the printed letters, not the box of the recognised text, which can reach into the next line
                List<(PdfRect Box, Color Paper)> Cover(List<int> which)
                {
                    Color[] around = SampleBackgroundColorsBatchLocked(src.Doc, pageIndex, selectionRects, which);
                    return [.. which.SelectMany((i, k) => recognised is { Count: > 0 } && PrintedLineLocked(src.Doc, pageIndex, selectionRects[i], way ?? 0, "Ag") is { } line ? line.Boxes.Select(b => (b, line.Paper)) : [(selectionRects[i], around[k])])];
                }
                if (toRemoveTopIds.Count == 0 && toRemoveFormObjs.Count == 0 && camouflageIndices.Count == 0)
                    return pdfBytes;

                // The letters go out of the page text itself, and nothing else on the page is written anew
                if (exact && toRemoveTopIds.Count + toRemoveFormObjs.Count > 0 && !toRemoveTopIds.Any(i => DrawnLettersLocked(page, i) >= 0)
                    && PdfComposer.CutLetters(pdfBytes, password, pageIndex, slantedPlaces ?? selectionRects, drawings: false, out _, way, recognised) is { } cut)
                {
                    AppLogger.Action("EditText", $"Deleted selected passage on page {pageIndex + 1} ({selectionRects.Count} band(s), exact) in {sw.ElapsedMilliseconds}ms");
                    if (camouflageIndices.Count == 0) return cut;
                    var cover = Cover(camouflageIndices);
                    return OutOfPictures(Covered(cut, password, pageIndex, [.. cover.Select(k => k.Box)], [.. cover.Select(k => k.Paper)]), password, pageIndex, [.. cover.Select(k => k.Box)]);
                }

                // PDFium's FPDFFormObj_RemoveObject does not rewrite nested Form XObject streams on FPDFPage_GenerateContent.
                // Unwrap Form XObjects into top-level page content first so matching vector text objects are truly deleted (0 ghost selection).
                if (allowFormUnwrap && toRemoveFormObjs.Count > 0)
                {
                    if (TryUnwrapFormXObjectsOnPage(pdfBytes, password, pageIndex, out byte[] unwrappedPdf))
                    {
                        foreach (IntPtr f in loadedFonts.Values)
                            if (f != IntPtr.Zero) PdfiumNative.FPDFFont_Close(f);
                        loadedFonts.Clear();
                        if (textPage != IntPtr.Zero) { PdfiumNative.FPDFText_ClosePage(textPage); textPage = IntPtr.Zero; }
                        if (page != IntPtr.Zero) { PdfiumNative.FPDF_ClosePage(page); page = IntPtr.Zero; }
                        return DeleteTextSelectionOnPageCore(unwrappedPdf, password, pageIndex, selectionRects, allowFormUnwrap: false, exact: false, out _);
                    }
                }

                RemoveTextsLocked(page, toRemoveTopIds);

                // Surgically remove matching text objects inside Form XObjects so deleted words cannot be ghost-selected
                foreach (var (parentForm, formTextObj) in toRemoveFormObjs)
                {
                    try
                    {
                        if (PdfiumNative.FPDFFormObj_RemoveObject(parentForm, formTextObj))
                            PdfiumNative.FPDFPageObj_Destroy(formTextObj);
                    }
                    catch (EntryPointNotFoundException)
                    {
                        for (int bi = 0; bi < selectionRects.Count; bi++)
                            if (!camouflageIndices.Contains(bi)) camouflageIndices.Add(bi);
                        break;
                    }
                }

                if (camouflageIndices.Count > 0)
                {
                    foreach (var (box, paper) in Cover(camouflageIndices)) { InsertCamouflagePatchLocked(page, box, paper); covered.Add(box); }
                }

                foreach (var frag in preservedFragments)
                {
                    string fKey = $"{frag.FontChoice}|{(ContainsNonAscii(frag.Text) ? "U" : "A")}|{(ContainsIndic(frag.Text) ? "I" : "L")}";
                    if (!loadedFonts.TryGetValue(fKey, out IntPtr fnt))
                    {
                        // One font serves all parts of this kind, so it needs the letters of all of them
                        string shared = string.Concat(preservedFragments.Where(f => f.FontChoice == frag.FontChoice && ContainsNonAscii(f.Text) == ContainsNonAscii(frag.Text) && ContainsIndic(f.Text) == ContainsIndic(frag.Text)).Select(f => f.Text));
                        fnt = LoadFontForEditLocked(src.Doc, shared, frag.FontChoice);
                        if (fnt != IntPtr.Zero) loadedFonts[fKey] = fnt;
                    }
                    if (fnt == IntPtr.Zero) continue;

                    var txtObj = new ShapedText.Placed(src.Doc, fnt, frag.SizePt, frag.Text, frag.FontChoice.Contains("Bold", StringComparison.Ordinal), frag.Color, 255);
                    if (Math.Abs(frag.AngleDeg) >= 0.75)
                    {
                        double rad = frag.AngleDeg * (Math.PI / 180.0);
                        double cos = Math.Cos(rad), sin = Math.Sin(rad);
                        txtObj.Transform(cos, sin, -sin, cos, frag.OriginX, frag.BaselineY);
                    }
                    else
                    {
                        txtObj.Transform(1, 0, 0, 1, frag.OriginX, frag.BaselineY);
                    }
                    txtObj.InsertInto(page);
                }

                PdfiumNative.FPDFPage_GenerateContent(page);
            }
            finally
            {
                foreach (IntPtr f in loadedFonts.Values)
                    if (f != IntPtr.Zero) PdfiumNative.FPDFFont_Close(f);
                if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage);
                if (page != IntPtr.Zero) PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = QpdfGraphicsStates.Keep(pdfBytes, SavePdfiumDocLocked(src.Doc), password);
            AppLogger.Action("EditText", $"Deleted selected passage on page {pageIndex + 1} ({selectionRects.Count} band(s)) in {sw.ElapsedMilliseconds}ms");
            return OutOfPictures(result, password, pageIndex, covered);
        }
    }

    private static Color[] SampleBackgroundColorsBatchLocked(IntPtr doc, int pageIndex, IReadOnlyList<PdfRect> allRects, List<int> indices)
    {
        var results = new Color[indices.Count];
        Array.Fill(results, Colors.White);
        IntPtr page = PdfiumNative.FPDF_LoadPage(doc, pageIndex);
        if (page == IntPtr.Zero) return results;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            double pw = Math.Max(1.0, PdfiumNative.FPDF_GetPageWidth(page));
            double ph = Math.Max(1.0, PdfiumNative.FPDF_GetPageHeight(page));
            (int w, int h) = ComputeUniformPixelSize(pw, ph, 120.0, minPx: 200, maxPx: 1600);
            bitmap = PdfiumNative.FPDFBitmap_Create(w, h, 0);
            if (bitmap == IntPtr.Zero) return results;
            PdfiumNative.FPDFBitmap_FillRect(bitmap, 0, 0, w, h, 0xFFFFFFFF);
            PdfiumNative.FPDF_RenderPageBitmap(bitmap, page, 0, 0, w, h, 0, 0x01);

            IntPtr buf = PdfiumNative.FPDFBitmap_GetBuffer(bitmap);
            int stride = PdfiumNative.FPDFBitmap_GetStride(bitmap);
            if (buf == IntPtr.Zero || stride <= 0) return results;
            byte[] px = new byte[stride * h];
            Marshal.Copy(buf, px, 0, px.Length);

            PdfiumNative.FPDF_DeviceToPage(page, 0, 0, w, h, 0, 0, 0, out double ox, out double oy);
            PdfiumNative.FPDF_DeviceToPage(page, 0, 0, w, h, 0, w, 0, out double xx, out double xy);
            PdfiumNative.FPDF_DeviceToPage(page, 0, 0, w, h, 0, 0, h, out double yx, out double yy);
            var map = new PageCoordMap(w, h, new Point(ox, oy), new Point(xx, xy), new Point(yx, yy));
            if (!map.IsValid) return results;

            for (int k = 0; k < indices.Count; k++)
            {
                Rect dip = map.PdfRectToDip(allRects[indices[k]]);
                if (dip.IsEmpty) continue;
                int x1 = Math.Clamp((int)Math.Floor(dip.Left) - 3, 1, w - 2);
                int x2 = Math.Clamp((int)Math.Ceiling(dip.Right) + 3, 1, w - 2);
                int y1 = Math.Clamp((int)Math.Floor(dip.Top) - 3, 1, h - 2);
                int y2 = Math.Clamp((int)Math.Ceiling(dip.Bottom) + 3, 1, h - 2);

                var samples = new List<(byte R, byte G, byte B, int Lum)>(128);
                void AddPx(int pxX, int pxY)
                {
                    if ((uint)pxX >= (uint)w || (uint)pxY >= (uint)h) return;
                    int o = pxY * stride + pxX * 4;
                    byte b = px[o], g = px[o + 1], r = px[o + 2];
                    samples.Add((r, g, b, (r * 30 + g * 59 + b * 11) / 100));
                }
                int sx = Math.Max(1, (x2 - x1) / 36);
                for (int x = x1; x <= x2; x += sx) { AddPx(x, y1); AddPx(x, y2); }
                int sy = Math.Max(1, (y2 - y1) / 18);
                for (int y = y1; y <= y2; y += sy) { AddPx(x1, y); AddPx(x2, y); }
                if (samples.Count == 0) continue;

                samples.Sort((a, b) => a.Lum.CompareTo(b.Lum));
                int start = samples.Count >= 10 ? (int)(samples.Count * 0.40) : 0;
                var bgOnly = samples.Skip(start).ToList();
                if (bgOnly.Count == 0) bgOnly = samples;
                static byte Med(IEnumerable<byte> vals) { var s = vals.OrderBy(v => v).ToList(); return s[s.Count / 2]; }
                results[k] = Color.FromRgb(Med(bgOnly.Select(s => s.R)), Med(bgOnly.Select(s => s.G)), Med(bgOnly.Select(s => s.B)));
            }
            return results;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("EditText", "Batch background color sample fallback", ex.Message);
            return results;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) PdfiumNative.FPDFBitmap_Destroy(bitmap);
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    private static string StillUnderTheCover(int page) => $"The old words on page {page + 1} are covered, but they stand in a picture of an unusual kind and are still in it. Whoever takes the cover off can read them. Redact takes them out for good.";

    /// <summary>What was painted over goes out of the pictures below as well, or it could be uncovered again.</summary>
    private static byte[] OutOfPictures(byte[] pdf, string? password, int page, IReadOnlyList<PdfRect> covered)
    {
        if (covered.Count == 0) return pdf;
        byte[]? cut = PdfComposer.CutLetters(pdf, password, page, covered, drawings: false, out string? why, points: true, onlyPictures: true);
        if (cut is null && why == PdfComposer.NothingThere) return pdf;
        if (cut is not null && !PageCheck.Same(pdf, cut, password, page, covered, 8, out string seen))
        {
            AppLogger.Warn("EditText", $"The picture on page {page + 1} would change elsewhere", seen);
            (cut, why) = (null, PdfComposer.PictureKept);
        }
        if (cut is null || why == PdfComposer.PictureKept) LeftOut.Say(StillUnderTheCover(page));
        return cut ?? pdf;
    }

    /// <summary>Paints over places of a page, for text that is part of a picture.</summary>
    private static byte[] Covered(byte[] pdf, string? password, int pageIndex, IReadOnlyList<PdfRect> rects, Color[] colours)
    {
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdf, password);
            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero) throw new InvalidOperationException($"Failed to load page {pageIndex + 1}.");
            try
            {
                for (int i = 0; i < rects.Count; i++) InsertCamouflagePatchLocked(page, rects[i], i < colours.Length ? colours[i] : Colors.White);
                PdfiumNative.FPDFPage_GenerateContent(page);
            }
            finally { PdfiumNative.FPDF_ClosePage(page); }
            return QpdfGraphicsStates.Keep(pdf, SavePdfiumDocLocked(src.Doc), password);
        }
    }

    private static void InsertCamouflagePatchLocked(IntPtr page, PdfRect rect, Color bgCol)
    {
        const float padX = 0.45f;
        const float padY = 0.35f;
        double l = Math.Min(rect.Left, rect.Right);
        double r = Math.Max(rect.Left, rect.Right);
        double b = Math.Min(rect.Bottom, rect.Top);
        double t = Math.Max(rect.Bottom, rect.Top);
        IntPtr patch = PdfiumNative.FPDFPageObj_CreateNewRect(
            (float)(l - padX),
            (float)(b - padY),
            (float)Math.Max(2.0, (r - l) + padX * 2.0f),
            (float)Math.Max(2.0, (t - b) + padY * 2.0f));
        if (patch != IntPtr.Zero)
        {
            PdfiumNative.FPDFPageObj_SetFillColor(patch, bgCol.R, bgCol.G, bgCol.B, 255);
            PdfiumNative.FPDFPath_SetDrawMode(patch, PdfiumNative.FPDF_FILLMODE_ALTERNATE, false);
            PdfiumNative.FPDFPage_InsertObject(page, patch);
        }
    }

    public sealed record SmartErasePlan(
        PdfRect RawBox,
        PdfRect AdjustedBox,
        List<PdfRect> SafeEraseSubRects,
        List<PdfRect> AutoProtectedLines,
        List<PdfRect> ManualProtectZones);

    private static PdfRect NormalizePdfRect(PdfRect r)
        => new(Math.Min(r.Left, r.Right), Math.Max(r.Bottom, r.Top), Math.Max(r.Left, r.Right), Math.Min(r.Bottom, r.Top));

    /// <summary>
    /// Exact 2D axis-aligned rectangle subtraction: computes <paramref name="source"/> \ union(<paramref name="cutouts"/>)
    /// as a clean list of non-overlapping PDF rectangles (discarding sub-1.5pt slivers).
    /// </summary>
    public static List<PdfRect> SubtractProtectZones(PdfRect source, IReadOnlyList<PdfRect>? cutouts)
    {
        PdfRect normSrc = NormalizePdfRect(source);
        if (normSrc.Right - normSrc.Left < 1.5 || normSrc.Top - normSrc.Bottom < 1.5)
            return [];

        var pieces = new List<PdfRect> { normSrc };
        if (cutouts is null || cutouts.Count == 0)
            return pieces;

        foreach (PdfRect rawCut in cutouts)
        {
            PdfRect cut = NormalizePdfRect(rawCut);
            if (cut.Right - cut.Left < 0.2 || cut.Top - cut.Bottom < 0.2)
                continue;

            var next = new List<PdfRect>(pieces.Count + 4);
            foreach (PdfRect p in pieces)
            {
                if (cut.Right <= p.Left + 0.05 || cut.Left >= p.Right - 0.05 ||
                    cut.Top <= p.Bottom + 0.05 || cut.Bottom >= p.Top - 0.05)
                {
                    next.Add(p);
                    continue;
                }

                // Intersecting cut region clamped inside p
                double ixL = Math.Max(p.Left, cut.Left);
                double ixR = Math.Min(p.Right, cut.Right);
                double ixB = Math.Max(p.Bottom, cut.Bottom);
                double ixT = Math.Min(p.Top, cut.Top);

                // Top strip (above cut)
                if (p.Top - ixT >= 1.5)
                    next.Add(new PdfRect(p.Left, p.Top, p.Right, ixT));
                // Bottom strip (below cut)
                if (ixB - p.Bottom >= 1.5)
                    next.Add(new PdfRect(p.Left, ixB, p.Right, p.Bottom));
                // Left strip (between ixB and ixT)
                if (ixL - p.Left >= 1.5 && ixT - ixB >= 1.5)
                    next.Add(new PdfRect(p.Left, ixT, ixL, ixB));
                // Right strip (between ixB and ixT)
                if (p.Right - ixR >= 1.5 && ixT - ixB >= 1.5)
                    next.Add(new PdfRect(ixR, ixT, p.Right, ixB));
            }
            pieces = next;
            if (pieces.Count == 0) break;
        }
        return pieces;
    }

    /// <summary>
    /// Intelligent border-aware erase planner: inspects page vector lines around/inside the dragged erase box,
    /// automatically insets slight border overshoots and shields continuing table grid rules so adjacent borders stay intact.
    /// </summary>
    public static SmartErasePlan ComputeSmartErasePlan(
        PageVectorGraphics? vectors,
        PdfRect rawBox,
        IReadOnlyList<PdfRect>? manualProtectZones,
        bool autoProtectBorders = true)
    {
        PdfRect norm = NormalizePdfRect(rawBox);
        var manuals = new List<PdfRect>();
        if (manualProtectZones is not null)
        {
            foreach (PdfRect mz in manualProtectZones)
            {
                PdfRect nm = NormalizePdfRect(mz);
                if (nm.Right - nm.Left >= 1.0 && nm.Top - nm.Bottom >= 1.0)
                    manuals.Add(nm);
            }
        }

        double adjL = norm.Left, adjR = norm.Right, adjB = norm.Bottom, adjT = norm.Top;
        var autoLines = new List<PdfRect>();

        if (autoProtectBorders && vectors is not null && (norm.Right - norm.Left >= 4.0) && (norm.Top - norm.Bottom >= 4.0))
        {
            const double edgeSnapTol = 5.0; // Inset when user's drag barely overshoots a table border
            const double borderPad = 1.25;  // Keep vector stroke anti-aliasing halo untouched
            const double continueMargin = 7.0;

            foreach (VectorHLine hl in vectors.HLines)
            {
                double x1 = Math.Min(hl.X1, hl.X2);
                double x2 = Math.Max(hl.X1, hl.X2);
                double len = x2 - x1;
                if (len < 12.0) continue;
                if (x2 < norm.Left - 2.0 || x1 > norm.Right + 2.0) continue;

                double halfT = Math.Clamp(hl.Thickness * 0.5, 0.35, 3.0) + borderPad;
                bool extendsOutside = (x1 < norm.Left - continueMargin) || (x2 > norm.Right + continueMargin);
                bool spansWidth = (Math.Min(x2, norm.Right) - Math.Max(x1, norm.Left)) >= Math.Min(24.0, (norm.Right - norm.Left) * 0.55);

                // Near top edge of erase box -> snap top edge safely inside border
                if (hl.Y >= norm.Top - edgeSnapTol && hl.Y <= norm.Top + 2.0 && (extendsOutside || spansWidth))
                {
                    double safeTop = hl.Y - halfT;
                    if (safeTop > adjB + 3.0 && safeTop < adjT)
                        adjT = safeTop;
                    autoLines.Add(new PdfRect(Math.Max(x1, norm.Left - 2), hl.Y + halfT, Math.Min(x2, norm.Right + 2), hl.Y - halfT));
                    continue;
                }

                // Near bottom edge of erase box -> snap bottom edge safely inside border
                if (hl.Y >= norm.Bottom - 2.0 && hl.Y <= norm.Bottom + edgeSnapTol && (extendsOutside || spansWidth))
                {
                    double safeBot = hl.Y + halfT;
                    if (safeBot < adjT - 3.0 && safeBot > adjB)
                        adjB = safeBot;
                    autoLines.Add(new PdfRect(Math.Max(x1, norm.Left - 2), hl.Y + halfT, Math.Min(x2, norm.Right + 2), hl.Y - halfT));
                    continue;
                }

                // Continuing interior horizontal table divider (extends past box on left or right) -> protect line strip!
                if (extendsOutside && hl.Y > norm.Bottom + edgeSnapTol && hl.Y < norm.Top - edgeSnapTol)
                {
                    autoLines.Add(new PdfRect(Math.Max(x1, norm.Left - 1), hl.Y + halfT, Math.Min(x2, norm.Right + 1), hl.Y - halfT));
                }
            }

            foreach (VectorVLine vl in vectors.VLines)
            {
                double y1 = Math.Min(vl.Y1, vl.Y2);
                double y2 = Math.Max(vl.Y1, vl.Y2);
                double len = y2 - y1;
                if (len < 10.0) continue;
                if (y2 < norm.Bottom - 2.0 || y1 > norm.Top + 2.0) continue;

                double halfT = Math.Clamp(vl.Thickness * 0.5, 0.35, 3.0) + borderPad;
                bool extendsOutside = (y1 < norm.Bottom - continueMargin) || (y2 > norm.Top + continueMargin);
                bool spansHeight = (Math.Min(y2, norm.Top) - Math.Max(y1, norm.Bottom)) >= Math.Min(18.0, (norm.Top - norm.Bottom) * 0.55);

                // Near left edge of erase box -> snap left edge safely inside vertical border
                if (vl.X >= norm.Left - 2.0 && vl.X <= norm.Left + edgeSnapTol && (extendsOutside || spansHeight))
                {
                    double safeLeft = vl.X + halfT;
                    if (safeLeft < adjR - 3.0 && safeLeft > adjL)
                        adjL = safeLeft;
                    autoLines.Add(new PdfRect(vl.X - halfT, Math.Min(y2, norm.Top + 2), vl.X + halfT, Math.Max(y1, norm.Bottom - 2)));
                    continue;
                }

                // Near right edge of erase box -> snap right edge safely inside vertical border
                if (vl.X >= norm.Right - edgeSnapTol && vl.X <= norm.Right + 2.0 && (extendsOutside || spansHeight))
                {
                    double safeRight = vl.X - halfT;
                    if (safeRight > adjL + 3.0 && safeRight < adjR)
                        adjR = safeRight;
                    autoLines.Add(new PdfRect(vl.X - halfT, Math.Min(y2, norm.Top + 2), vl.X + halfT, Math.Max(y1, norm.Bottom - 2)));
                    continue;
                }

                // Continuing interior vertical column border -> protect vertical rule strip!
                if (extendsOutside && vl.X > norm.Left + edgeSnapTol && vl.X < norm.Right - edgeSnapTol)
                {
                    autoLines.Add(new PdfRect(vl.X - halfT, Math.Min(y2, norm.Top + 1), vl.X + halfT, Math.Max(y1, norm.Bottom - 1)));
                }
            }
        }

        var adjustedBox = new PdfRect(adjL, adjT, adjR, adjB);
        var allCutouts = new List<PdfRect>(manuals.Count + autoLines.Count);
        allCutouts.AddRange(manuals);
        allCutouts.AddRange(autoLines);

        List<PdfRect> safeRects = SubtractProtectZones(adjustedBox, allCutouts);
        return new SmartErasePlan(norm, adjustedBox, safeRects, autoLines, manuals);
    }

    public static SmartErasePlan ComputeSmartErasePlan(
        PdfEngine engine,
        int pageIndex,
        PdfRect rawBox,
        IReadOnlyList<PdfRect>? manualProtectZones,
        bool autoProtectBorders = true)
    {
        PageVectorGraphics? vec = autoProtectBorders && pageIndex >= 0 && pageIndex < engine.PageCount
            ? engine.GetPageVectorGraphics(pageIndex)
            : null;
        return ComputeSmartErasePlan(vec, rawBox, manualProtectZones, autoProtectBorders);
    }

    /// <summary>
    /// Precision smart area eraser with optional protect-masks and intelligent table-border preservation.
    /// Removes text & interior vectors ONLY inside safe non-protected sub-rectangles while keeping
    /// protected table borders and user-marked keep zones 100% vector-intact.
    /// </summary>
    public static byte[] EraseRegionSmartOnPage(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        PdfRect regionRect,
        IReadOnlyList<PdfRect>? protectZones = null,
        bool autoProtectBorders = false)
    {
        PdfRect normRect = NormalizePdfRect(regionRect);
        if (normRect.Right - normRect.Left < 2.0 || normRect.Top - normRect.Bottom < 2.0)
            return pdfBytes;

        var sw = Stopwatch.StartNew();

        PageVectorGraphics? vectors = null;
        if (autoProtectBorders)
        {
            using var inspectEng = PdfEngine.OpenBytes(pdfBytes, "erase_inspect.pdf", "erase_inspect.pdf", password);
            if (pageIndex >= 0 && pageIndex < inspectEng.PageCount)
                vectors = inspectEng.GetPageVectorGraphics(pageIndex);
        }

        SmartErasePlan plan = ComputeSmartErasePlan(vectors, normRect, protectZones, autoProtectBorders);
        List<PdfRect> safeRects = plan.SafeEraseSubRects;
        if (safeRects.Count == 0)
            return pdfBytes;

        var allProtected = new List<PdfRect>(plan.ManualProtectZones.Count + plan.AutoProtectedLines.Count);
        allProtected.AddRange(plan.ManualProtectZones);
        allProtected.AddRange(plan.AutoProtectedLines);

        // The exact way: letters, lines and pictures under the box leave the page text, and the rest of the page is not touched
        if ((PdfComposer.CutLetters(pdfBytes, password, pageIndex, safeRects, drawings: true, out string? why, points: true) ?? (why == PdfComposer.NothingThere ? pdfBytes : null)) is { } exact)
        {
            Color[] paper;
            lock (PdfiumNative.SyncRoot)
            {
                using var src = new PdfiumDocHandle(exact, password);
                paper = SampleBackgroundColorsBatchLocked(src.Doc, pageIndex, safeRects, [.. Enumerable.Range(0, safeRects.Count)]);
            }
            exact = Covered(exact, password, pageIndex, safeRects, paper);
            if (PageCheck.Same(pdfBytes, exact, password, pageIndex, safeRects, 8, out _))
            {
                if (why == PdfComposer.PictureKept) LeftOut.Say(StillUnderTheCover(pageIndex));
                AppLogger.Action("EraseRegion", $"Erased {Words.N(safeRects.Count, "sub-rect")} on page {pageIndex + 1} (exact, [{Words.N(plan.AutoProtectedLines.Count, "border")}]) in {sw.ElapsedMilliseconds}ms");
                return exact;
            }
        }

        // Step 1: Surgically remove all text objects intersecting ONLY the safe non-protected sub-rectangles
        byte[] working = DeleteTextSelectionOnPage(pdfBytes, password, pageIndex, safeRects);

        // Step 2: Remove non-text vector/image objects strictly contained inside a safe sub-rect (never touching protected lines)
        // and apply sampled paper-background vector camouflage patches ONLY over each safe sub-rectangle.
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(working, password);
            if (pageIndex < 0 || pageIndex >= src.PageCount) return working;

            var rectIndices = Enumerable.Range(0, safeRects.Count).ToList();
            Color[] sampled = SampleBackgroundColorsBatchLocked(src.Doc, pageIndex, safeRects, rectIndices);

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, pageIndex);
            if (page == IntPtr.Zero) return working;
            int removedObjs = 0;
            try
            {
                bool hasProtections = allProtected.Count > 0;
                float tol = hasProtections ? 0.35f : 1.5f;
                int objCount = PdfiumNative.FPDFPage_CountObjects(page);
                for (int i = objCount - 1; i >= 0; i--)
                {
                    IntPtr obj = PdfiumNative.FPDFPage_GetObject(page, i);
                    if (obj == IntPtr.Zero) continue;
                    int type = PdfiumNative.FPDFPageObj_GetType(obj);
                    if (type is not (PdfiumNative.FPDF_PAGEOBJ_PATH or PdfiumNative.FPDF_PAGEOBJ_IMAGE or PdfiumNative.FPDF_PAGEOBJ_SHADING))
                        continue;

                    if (!PdfiumNative.FPDFPageObj_GetBounds(obj, out float ol, out float ob, out float orr, out float ot))
                        continue;

                    // Never delete any object that overlaps a manual or auto-detected protect zone
                    bool touchesProtected = false;
                    foreach (PdfRect pz in allProtected)
                    {
                        if (orr >= pz.Left - 0.5 && ol <= pz.Right + 0.5 && ot >= pz.Bottom - 0.5 && ob <= pz.Top + 0.5)
                        {
                            touchesProtected = true;
                            break;
                        }
                    }
                    if (touchesProtected) continue;

                    bool strictlyInsideSafe = false;
                    foreach (PdfRect sr in safeRects)
                    {
                        if (ol >= sr.Left - tol && orr <= sr.Right + tol && ob >= sr.Bottom - tol && ot <= sr.Top + tol)
                        {
                            strictlyInsideSafe = true;
                            break;
                        }
                    }
                    if (!strictlyInsideSafe) continue;

                    if (PdfiumNative.FPDFPage_RemoveObject(page, obj))
                    {
                        PdfiumNative.FPDFPageObj_Destroy(obj);
                        removedObjs++;
                    }
                }

                for (int si = 0; si < safeRects.Count; si++)
                {
                    Color bgColor = si < sampled.Length ? sampled[si] : Colors.White;
                    InsertCamouflagePatchLocked(page, safeRects[si], bgColor);
                }
                PdfiumNative.FPDFPage_GenerateContent(page);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }

            byte[] result = QpdfGraphicsStates.Keep(working, SavePdfiumDocLocked(src.Doc), password);
            AppLogger.Action("EraseRegion",
                $"Smart-erased {Words.N(safeRects.Count, "sub-rect")} ({normRect.Right - normRect.Left:0}x{normRect.Top - normRect.Bottom:0}pt, " +
                $"autoProtect={autoProtectBorders} [{Words.N(plan.AutoProtectedLines.Count, "border")}], manualProtect={plan.ManualProtectZones.Count}, " +
                $"stripped {Words.N(removedObjs, "obj")}) on page {pageIndex + 1} in {sw.ElapsedMilliseconds}ms");
            return PageCheck.Same(pdfBytes, result, password, pageIndex, safeRects, 8, out string seen) ? OutOfPictures(result, password, pageIndex, safeRects) : throw PageCheck.Refused("EraseRegion", pageIndex, seen);
        }
    }

    /// <summary>
    /// Cleanly erases any table, table slice, header, or graphic inside the dragged region on a PDF page.
    /// Backward-compatible wrapper calling EraseRegionSmartOnPage with no protect masks.
    /// </summary>
    public static byte[] EraseRegionOnPage(
        byte[] pdfBytes,
        string? password,
        int pageIndex,
        PdfRect regionRect)
        => EraseRegionSmartOnPage(pdfBytes, password, pageIndex, regionRect, protectZones: null, autoProtectBorders: false);

    public static byte[] ApplyInPlaceTextEdit(
        byte[] pdfBytes,
        string? password,
        EditableTextBlock target,
        string newText,
        string fontFamilyChoice,
        float fontSizePt,
        Color textColor,
        bool deleteOnly = false,
        Color? camouflageBgColor = null)
        => ApplyInPlaceTextEdit(pdfBytes, password, target, newText, fontFamilyChoice, fontSizePt, textColor, deleteOnly, camouflageBgColor, exact: true);

    private static byte[] ApplyInPlaceTextEdit(byte[] pdfBytes, string? password, EditableTextBlock target, string newText, string fontFamilyChoice, float fontSizePt, Color textColor, bool deleteOnly, Color? camouflageBgColor, bool exact)
    {
        var sw = Stopwatch.StartNew();
        byte[] result;
        fontSizePt = Math.Clamp(fontSizePt, 5f, MaxTextSize);

        bool effectiveDelete = deleteOnly || string.IsNullOrWhiteSpace(newText);
        // Clicked beside any text and typed nothing: nothing to remove, so nothing may be painted over
        if (effectiveDelete && string.IsNullOrWhiteSpace(target.Text) && target.ObjectIndices.Length == 0 && target.SelectionLineRects is null && camouflageBgColor is null) return pdfBytes;
        Color? patchFill = camouflageBgColor ?? (target.IsScannedFallback ? (target.SampledBackgroundColor ?? Colors.White) : null);

        bool unwrappedFormPage = false;
        byte[] workingBytes = pdfBytes;
        // The letters are taken out of the page text itself; PDFium then only adds the new text and leaves the page as it is
        IReadOnlyList<PdfRect> places = target.SelectionLineRects is { Count: > 0 } lines0 ? lines0 : [target.Bounds];
        bool taken = false, nothingThere = target.ObjectIndices.Length == 0 && string.IsNullOrWhiteSpace(target.Text);
        double? way = target.ObjectIndices.Length > 0 || target.IsInFormXObject ? target.TextAngleDeg : null;
        bool drawnLetters = LookAt(pdfBytes, password, target, ref places);
        if (exact && !nothingThere && !drawnLetters)
        {
            if (PdfComposer.CutLetters(pdfBytes, password, target.PageIndex, target.RecognisedRects ?? places, drawings: false, out string? why, way, target.RecognisedStarts, target.Window) is { } cut) (workingBytes, taken) = (cut, true);
            else AppLogger.Info("EditText", $"The older way of editing is used on page {target.PageIndex + 1}: {why}");
        }
        if (!taken && target.IsInFormXObject && TryUnwrapFormXObjectsOnPage(pdfBytes, password, target.PageIndex, out byte[] unwrappedPdf))
        {
            workingBytes = unwrappedPdf;
            unwrappedFormPage = true;
        }
        var written = new List<PdfRect>();

        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(workingBytes, password);
            if (target.PageIndex < 0 || target.PageIndex >= src.PageCount)
                throw new ArgumentOutOfRangeException(nameof(target));

            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, target.PageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"Failed to load page {target.PageIndex + 1}.");

            IntPtr font = IntPtr.Zero;
            try
            {
                bool removedVisibleFormVector = taken && target.IsInFormXObject;
                if (taken) { }
                else if (!target.IsScannedFallback && target.ObjectIndices.Length > 0)
                {
                    RemoveTextsLocked(page, target.ObjectIndices);
                }
                else
                {
                    // Remove matching text objects inside Form XObjects AND invisible 3 Tr OCR layers overlapping the edited/deleted block
                    IntPtr editTextPage = PdfiumNative.FPDFText_LoadPage(page);
                    try
                    {
                        IReadOnlyList<PdfRect> targetBands = target.RecognisedRects ?? (target.SelectionLineRects is { Count: > 0 } ? target.SelectionLineRects : [target.Bounds]);
                        var pageRuns = CollectAllPageTextRunsLocked(page, editTextPage, includeInvisible: true);
                        var rmTop = new HashSet<int>();
                        var rmForm = new List<(IntPtr Form, IntPtr Obj, bool IsVis)>();
                        var seenF = new HashSet<nint>();
                        foreach (CollectedTextRun r in pageRuns)
                        {
                            double tW = Math.Max(0.5, r.Box.Right - r.Box.Left);
                            double tH = Math.Max(0.5, r.Box.Top - r.Box.Bottom);
                            bool hit = false;
                            foreach (PdfRect b in targetBands)
                            {
                                double bL = Math.Min(b.Left, b.Right), bR = Math.Max(b.Left, b.Right);
                                double bB = Math.Min(b.Bottom, b.Top), bT = Math.Max(b.Bottom, b.Top);
                                double ox = Math.Min(r.Box.Right, bR) - Math.Max(r.Box.Left, bL);
                                double oy = Math.Min(r.Box.Top, bT) - Math.Max(r.Box.Bottom, bB);
                                if (oy >= Math.Min(tH, Math.Max(0.5, bT - bB)) * 0.40 &&
                                    ox >= Math.Max(0.5, Math.Min(Math.Min(tW, Math.Max(0.5, bR - bL)) * 0.30, 1.2)))
                                {
                                    hit = true;
                                    break;
                                }
                            }
                            if (!hit) continue;
                            if (r.InForm && r.ParentFormHandle != IntPtr.Zero && r.ObjHandle != IntPtr.Zero && seenF.Add((nint)r.ObjHandle))
                                rmForm.Add((r.ParentFormHandle, r.ObjHandle, !r.IsInvisible));
                            else if (!r.InForm && r.Idx >= 0 && (r.IsInvisible || unwrappedFormPage))
                            {
                                rmTop.Add(r.Idx);
                                if (!r.IsInvisible) removedVisibleFormVector = true;
                            }
                        }
                        RemoveTextsLocked(page, rmTop);
                        foreach (var (fm, obj, isVis) in rmForm)
                        {
                            try
                            {
                                if (PdfiumNative.FPDFFormObj_RemoveObject(fm, obj))
                                {
                                    PdfiumNative.FPDFPageObj_Destroy(obj);
                                    if (isVis) removedVisibleFormVector = true;
                                }
                            }
                            catch (EntryPointNotFoundException) { break; }
                        }
                    }
                    finally
                    {
                        if (editTextPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(editTextPage);
                    }
                }

                // If Form XObject vector text was cleanly removed and user didn't pick an explicit patch color, skip unnecessary camouflage box
                if (removedVisibleFormVector && target.IsInFormXObject && camouflageBgColor is null)
                    patchFill = null;

                if (patchFill is Color bgCol)
                {
                    if (target.SelectionLineRects is { Count: > 1 } lineRects)
                    {
                        foreach (PdfRect lr in lineRects)
                            InsertCamouflagePatchLocked(page, lr, bgCol);
                    }
                    else
                    {
                        InsertCamouflagePatchLocked(page, target.Bounds, bgCol);
                    }
                }

                if (!effectiveDelete && !string.IsNullOrEmpty(newText))
                {
                    font = LoadFontForEditLocked(src.Doc, newText, fontFamilyChoice);
                    if (font == IntPtr.Zero)
                        throw new InvalidOperationException("Failed to load PDF font for text editing.");

                    double startXAll = !double.IsNaN(target.OriginX) ? target.OriginX : target.Bounds.Left;
                    double baseY = !double.IsNaN(target.BaselineY)
                        ? target.BaselineY
                        : (target.Bounds.Top - fontSizePt * 0.86);
                    GetVisiblePageBoxLocked(page, out double visLeft, out double visBottom, out double visRight, out double visTop);
                    double rad = Math.Abs(target.TextAngleDeg) >= 0.75 ? target.TextAngleDeg * (Math.PI / 180.0) : 0, cos = Math.Cos(rad), sin = Math.Sin(rad);
                    // How far the text can run before it leaves the page, and how far it could start earlier
                    double Room(double x, double y, double dx, double dy) => Math.Max(0, Math.Min(
                        Math.Abs(dx) < 1e-6 ? double.MaxValue : ((dx > 0 ? visRight : visLeft) - x) / dx,
                        Math.Abs(dy) < 1e-6 ? double.MaxValue : ((dy > 0 ? visTop : visBottom) - y) / dy) - 6);
                    double ahead = Room(startXAll, baseY, cos, sin), behind = Room(startXAll, baseY, -cos, -sin);
                    double maxWrapW = Math.Max(ahead, Math.Min(ahead + behind, Math.Max(144.0, target.Bounds.Right - target.Bounds.Left)));
                    var rawLines = newText.Replace("\r\n", "\n").Split('\n');
                    var lines = new List<string>(rawLines.Length);
                    bool bold = fontFamilyChoice.Contains("Bold", StringComparison.OrdinalIgnoreCase);
                    double MeasurePdfTextWidth(string sample)
                    {
                        if (ContainsIndic(sample)) return ShapedText.Width(sample, fontSizePt, bold);
                        IntPtr tmp = PdfiumNative.FPDFPageObj_CreateTextObj(src.Doc, font, fontSizePt);
                        if (tmp == IntPtr.Zero) return sample.Length * fontSizePt * 0.52;
                        try
                        {
                            PdfiumNative.FPDFText_SetText(tmp, sample);
                            return PdfiumNative.FPDFPageObj_GetBounds(tmp, out float l, out _, out float r, out _) ? (r - l) : sample.Length * fontSizePt * 0.52;
                        }
                        finally { PdfiumNative.FPDFPageObj_Destroy(tmp); }
                    }

                    foreach (string rl in rawLines)
                    {
                        if (string.IsNullOrEmpty(rl) || !rl.Contains(' ') || MeasurePdfTextWidth(rl) <= maxWrapW)
                        {
                            lines.Add(rl);
                            continue;
                        }
                        var cur = new StringBuilder();
                        foreach (string word in rl.Split(' '))
                        {
                            string cand = cur.Length == 0 ? word : $"{cur} {word}";
                            if (cur.Length > 0 && MeasurePdfTextWidth(cand) > maxWrapW)
                            {
                                lines.Add(cur.ToString());
                                cur.Clear();
                                cur.Append(word);
                            }
                            else
                            {
                                cur.Clear();
                                cur.Append(cand);
                            }
                        }
                        if (cur.Length > 0) lines.Add(cur.ToString());
                    }

                    double lineStep = !double.IsNaN(target.LineStepPt) && target.LineStepPt >= fontSizePt * 0.95 && target.LineStepPt <= fontSizePt * 2.4
                        ? target.LineStepPt
                        : fontSizePt * 1.24;
                    // Near the right edge the text starts earlier, at the bottom of the page it starts higher
                    double back = Math.Clamp(lines.Where(l => l.Length > 0).Select(MeasurePdfTextWidth).DefaultIfEmpty(0).Max() - ahead, 0, behind);
                    double up = Math.Max(0, (lines.Count - 1) * lineStep - Room(startXAll, baseY, sin, -cos));
                    for (int li = 0; li < lines.Count; li++)
                    {
                        if (string.IsNullOrEmpty(lines[li])) continue;
                        var txtObj = new ShapedText.Placed(src.Doc, font, fontSizePt, lines[li], bold, textColor, textColor.A);
                        double down = li * lineStep - up;
                        txtObj.Transform(cos, sin, -sin, cos, startXAll - back * cos + down * sin, baseY - back * sin - down * cos);
                        txtObj.Bounds(out float wl, out float wb, out float wr, out float wt);
                        written.AddRange(Strips(new CollectedTextRun(-1, IntPtr.Zero, IntPtr.Zero, new PdfRect(wl, wt, wr, wb), lines[li], fontSizePt, textColor, rad == 0 ? 0 : target.TextAngleDeg, false,
                            startXAll - back * cos + down * sin, baseY - back * sin - down * cos, "", false, false)));
                        txtObj.InsertInto(page);
                    }
                }

                PdfiumNative.FPDFPage_GenerateContent(page);
            }
            finally
            {
                if (font != IntPtr.Zero) PdfiumNative.FPDFFont_Close(font);
                PdfiumNative.FPDF_ClosePage(page);
            }

            result = QpdfGraphicsStates.Keep(workingBytes, SavePdfiumDocLocked(src.Doc), password);
            // The cell still cuts its text off, or it would run over the cells beside it. Text that was made longer is shown whole.
            if (taken && !effectiveDelete && target.Window is PdfRect cell && newText.Trim().Length <= target.Text.Length)
                result = PdfComposer.ClipLastContent(result, password, target.PageIndex, cell) ?? result;
            AppLogger.Action("EditText", $"{(effectiveDelete ? "Deleted" : "Edited")} text block on page {target.PageIndex + 1} (vector={!target.IsScannedFallback}, exact={taken}, camBg={patchFill?.ToString() ?? "none"}) in {sw.ElapsedMilliseconds}ms");
        }
        return PageCheck.Same(pdfBytes, result, password, target.PageIndex, [.. places, .. written], fontSizePt, out string seen)
            ? target.IsScannedFallback && patchFill is not null ? OutOfPictures(result, password, target.PageIndex, target.SelectionLineRects is { Count: > 1 } covers ? covers : [target.Bounds]) : result
            : taken ? ApplyInPlaceTextEdit(pdfBytes, password, target, newText, fontFamilyChoice, fontSizePt, textColor, deleteOnly, camouflageBgColor, exact: false)
            : throw PageCheck.Refused("EditText", target.PageIndex, seen);
    }

    /// <summary>
    /// True for Hindi written by this app: drawn letters with unseen text behind them, and both must go together.
    /// For a slanted text the places become narrow ones along its line.
    /// </summary>
    private static bool LookAt(byte[] pdf, string? password, EditableTextBlock target, ref IReadOnlyList<PdfRect> places)
    {
        bool slanted = IsSlanted(target.TextAngleDeg);
        if (target.ObjectIndices.Length == 0 && !slanted) return false;
        lock (PdfiumNative.SyncRoot)
        {
            using var src = new PdfiumDocHandle(pdf, password);
            IntPtr page = PdfiumNative.FPDF_LoadPage(src.Doc, target.PageIndex);
            if (page == IntPtr.Zero) return false;
            try
            {
                if (slanted)
                {
                    IntPtr textPage = PdfiumNative.FPDFText_LoadPage(page);
                    try
                    {
                        PdfRect box = target.Bounds;
                        List<PdfRect> along = [.. CollectAllPageTextRunsLocked(page, textPage)
                            .Where(r => target.ObjectIndices.Length > 0 ? r.Idx >= 0 && target.ObjectIndices.Contains(r.Idx)
                                : r.InForm && Math.Abs(r.AngleDeg - target.TextAngleDeg) < 2 && r.Box.Left >= box.Left - 1 && r.Box.Right <= box.Right + 1 && r.Box.Bottom >= box.Bottom - 1 && r.Box.Top <= box.Top + 1)
                            .SelectMany(Strips)];
                        if (along.Count > 0) places = along;
                    }
                    finally { if (textPage != IntPtr.Zero) PdfiumNative.FPDFText_ClosePage(textPage); }
                }
                return target.ObjectIndices.Any(i => DrawnLettersLocked(page, i) >= 0);
            }
            finally { PdfiumNative.FPDF_ClosePage(page); }
        }
    }
}
