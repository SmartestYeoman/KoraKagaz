using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Globalization;
using System.Windows.Media.Imaging;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace KoraKagaz;

/// <param name="Turn">How far the page picture must be turned clockwise (0, 90, 180, 270) for this word to be upright.</param>
/// <param name="Confidence">How sure the engine was of the least certain character, from 0 to 1. Always 1 from the older engines.</param>
public sealed record OcrWordBox(string Text, double X, double Y, double Width, double Height, int Turn = 0, float Confidence = 1)
{
    /// <summary>Where the word starts and ends on its baseline, and the corner above the start, seen in reading direction.</summary>
    public (Point Start, Point End, Point Top) Baseline()
    {
        Point tl = new(X, Y), tr = new(X + Width, Y), bl = new(X, Y + Height), br = new(X + Width, Y + Height);
        return Turn switch { 90 => (br, tr, bl), 180 => (tr, tl, br), 270 => (tl, bl, tr), _ => (bl, br, tl) };
    }
}

public sealed record OcrPageResult(int PageIndex, string FullText, List<OcrWordBox> Words, int ImageWidth, int ImageHeight);

public sealed record HindiOcrDependencyStatus(
    bool RequiresHindi,
    bool HasHindiModel,
    bool HasVcRuntime,
    bool VcRuntimeNeedsUpdate = false,
    string? InstalledVcVersion = null)
{
    public bool IsReady => !RequiresHindi || (HasHindiModel && HasVcRuntime && !VcRuntimeNeedsUpdate);
}

public static partial class PdfOcrService
{
    public const string BilingualTag = "auto-bilingual";

    /// <summary>Shared default OCR language tag used across OCR, Auto-Redact, ZIP Redactor, Word/Excel Export & Copy Table Snip.</summary>
    public static string DefaultLanguageTag { get; set; } = BilingualTag;

    public static List<(string Tag, string DisplayName)> GetInstalledLanguages()
    {
        var list = new List<(string, string)>();
        try
        {
            foreach (Language lang in OcrEngine.AvailableRecognizerLanguages)
                list.Add((lang.LanguageTag, lang.DisplayName));
        }
        catch (Exception ex)
        {
            AppLogger.Error("OCR", "Failed to query Windows OCR languages", ex);
        }
        return list;
    }

    private static readonly object TesseractSync = new();

    public static string GetTessdataDirectory()
    {
        string p1 = Path.Combine(AppContext.BaseDirectory, "tessdata");
        if (Directory.Exists(p1)) return p1;
        string p2 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tessdata");
        return Directory.Exists(p2) ? p2 : p1;
    }

    public static bool HasTesseractModel(string langCode)
        => File.Exists(Path.Combine(GetTessdataDirectory(), $"{langCode}.traineddata"));

    internal static readonly Version MinVcRedistVersion = new(14, 40, 0, 0);
    public const string VcRedistDownloadUrl = "https://aka.ms/vc14/vc_redist.x64.exe";

    public static (bool Loaded, bool NeedsUpdate, string? VersionText) CheckVcRedistX64Live()
    {
        static bool CanLoad(string dllName)
        {
            if (!NativeLibrary.TryLoad(dllName, out IntPtr handle)) return false;
            NativeLibrary.Free(handle);
            return true;
        }
        if (!CanLoad("vcruntime140_1.dll") || !CanLoad("msvcp140.dll"))
            return (false, false, null);

        try
        {
            string dllPath = Path.Combine(Environment.SystemDirectory, "vcruntime140_1.dll");
            if (File.Exists(dllPath))
            {
                var fvi = FileVersionInfo.GetVersionInfo(dllPath);
                var ver = new Version(Math.Max(0, fvi.FileMajorPart), Math.Max(0, fvi.FileMinorPart), Math.Max(0, fvi.FileBuildPart), Math.Max(0, fvi.FilePrivatePart));
                string verText = $"{ver.Major}.{ver.Minor}.{ver.Build}";
                return (true, ver < MinVcRedistVersion, verText);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OCR", "VC++ runtime version check fallback", ex.Message);
        }
        return (true, false, null);
    }

    public static bool IsVcRedistX64Installed()
    {
        var (loaded, needsUpdate, _) = CheckVcRedistX64Live();
        return loaded && !needsUpdate;
    }

    public static bool RequiresHindiOcr(string? languageTag)
    {
        string tag = string.IsNullOrWhiteSpace(languageTag) ? DefaultLanguageTag : languageTag;
        return tag.Equals(BilingualTag, StringComparison.OrdinalIgnoreCase)
            || tag.StartsWith("hi", StringComparison.OrdinalIgnoreCase);
    }

    internal static HindiOcrDependencyStatus EvaluateHindiDependencyStatus(
        string? languageTag,
        bool hasHindiModel,
        bool hasVcRuntime,
        string? installedVcVersion = null)
    {
        bool needsUpdate = false;
        if (hasVcRuntime && !string.IsNullOrWhiteSpace(installedVcVersion) && Version.TryParse(installedVcVersion, out Version? parsed))
            needsUpdate = parsed < MinVcRedistVersion;
        return new(RequiresHindiOcr(languageTag), hasHindiModel, hasVcRuntime, needsUpdate, installedVcVersion);
    }

    /// <summary>Performs a live uncached check every time Hindi/Bilingual OCR is invoked.</summary>
    public static HindiOcrDependencyStatus GetHindiDependencyStatus(string? languageTag = null)
    {
        if (UsePpOcr && PpOcrEngine.CanReadHindi) return new(RequiresHindiOcr(languageTag), HasHindiModel: true, HasVcRuntime: true);
        var (loaded, needsUpdate, verText) = CheckVcRedistX64Live();
        return new(RequiresHindiOcr(languageTag), HasTesseractModel("hin"), loaded, needsUpdate, verText);
    }

    public static bool IsHindiInstalled()
        => (UsePpOcr && PpOcrEngine.CanReadHindi)
        || (HasTesseractModel("hin") && IsVcRedistX64Installed())
        || GetInstalledLanguages().Any(l => l.Tag.StartsWith("hi", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Installs or updates Microsoft Visual C++ 2015-2022+ x64 Runtime via Windows winget (interactive terminal) or opens
    /// Microsoft's official download link if winget is unavailable. Never uses silent background HTTP downloads.
    /// </summary>
    public static async Task<(bool LaunchedWinget, bool NowReady, string Message)> InstallHindiOcrDependenciesAsync()
    {
        var (loaded, needsUpdate, _) = CheckVcRedistX64Live();
        if (loaded && !needsUpdate)
            return (false, HasTesseractModel("hin"), HasTesseractModel("hin") ? "Hindi OCR dependencies are already up to date." : "VC++ runtime is up to date, but tessdata\\hin.traineddata is missing (reinstall KoraKagaz).");

        string wingetVerb = (loaded && needsUpdate) ? "upgrade" : "install";
        try
        {
            using var proc = Outside.Start(new ProcessStartInfo
            {
                FileName = "winget",
                Arguments = $"{wingetVerb} --id Microsoft.VCRedist.2015+.x64 --exact --accept-package-agreements --accept-source-agreements",
                UseShellExecute = true
            });
            if (proc is not null)
            {
                await proc.WaitForExitAsync().ConfigureAwait(false);
                bool ready = IsVcRedistX64Installed() && HasTesseractModel("hin");
                return (true, ready, ready
                    ? "Microsoft Visual C++ x64 Runtime installed — Hindi OCR is ready!"
                    : "Installer finished. If Hindi OCR is still not detected, restart KoraKagaz once or click Skip to use English.");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OCR", "winget unavailable for VC++ Redistributable; opening official Microsoft download", ex.Message);
        }

        try
        {
            Outside.Start(new ProcessStartInfo(VcRedistDownloadUrl) { UseShellExecute = true });
            return (false, false, "Opened official Microsoft VC++ x64 Runtime download in your browser. Run vc_redist.x64.exe, then click Re-check or Skip.");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OCR", "Failed to open VC++ Redistributable download link", ex.Message);
            return (false, false, "Could not launch installer automatically. Please install Microsoft Visual C++ 2015-2022 Redistributable (x64), or click Skip.");
        }
    }

    /// <summary>
    /// Ensures Hindi OCR dependencies are ready before running Hindi/Bilingual OCR.
    /// If missing, prompts the user with two choices: Install Dependencies or Skip (continue with English OCR).
    /// Returns false only if the user dismisses/cancels the dialog without choosing Install or Skip.
    /// </summary>
    public static bool EnsureHindiOcrReadyOrPrompt(Window? owner, string? languageTag, out string effectiveLanguageTag)
    {
        string requested = string.IsNullOrWhiteSpace(languageTag) ? DefaultLanguageTag : languageTag;
        HindiOcrDependencyStatus status = GetHindiDependencyStatus(requested);
        if (status.IsReady)
        {
            effectiveLanguageTag = requested;
            return true;
        }

        var dlg = new HindiOcrDependencyDialog(status, requested);
        if (owner is not null) dlg.Owner = owner;
        dlg.ShowDialog();

        if (dlg.UserChoice == HindiOcrPromptChoice.InstalledReady)
        {
            effectiveLanguageTag = requested;
            return true;
        }
        if (dlg.UserChoice == HindiOcrPromptChoice.SkipUseEnglish)
        {
            effectiveLanguageTag = FindInstalledTagByPrefix("en") ?? "en-US";
            return true;
        }

        effectiveLanguageTag = requested;
        return false;
    }

    public static string? FindInstalledTagByPrefix(string prefix)
        => GetInstalledLanguages().FirstOrDefault(l => l.Tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Tag;

    /// <summary>Returns dropdown choices starting with Built-In Bilingual Hindi+English followed by Hindi, English, and installed Windows OCR languages.</summary>
    public static List<(string Tag, string DisplayName)> GetLanguageChoices()
    {
        var installed = GetInstalledLanguages();
        var choices = new List<(string Tag, string DisplayName)>();
        bool hasHi = IsHindiInstalled();
        bool newEngine = UsePpOcr && PpOcrEngine.IsAvailable;
        bool hasEn = newEngine || HasTesseractModel("eng") || installed.Any(l => l.Tag.StartsWith("en", StringComparison.OrdinalIgnoreCase));

        if (hasHi && hasEn)
            choices.Add((BilingualTag, "English and Hindi (हिन्दी)"));
        else if (hasEn)
            choices.Add((BilingualTag, "English"));
        else if (hasHi)
            choices.Add((BilingualTag, "Hindi (हिन्दी)"));

        if (HasTesseractModel("hin") || (UsePpOcr && PpOcrEngine.CanReadHindi))
            choices.Add(("hi-IN", "Hindi — हिन्दी (built in)"));

        foreach (var l in installed)
        {
            if (choices.Any(c => c.Tag.Equals(l.Tag, StringComparison.OrdinalIgnoreCase))) continue;
            choices.Add((l.Tag, $"{l.DisplayName} ({l.Tag})"));
        }

        if ((newEngine || HasTesseractModel("eng")) && !choices.Any(c => c.Tag.StartsWith("en", StringComparison.OrdinalIgnoreCase)))
            choices.Add(("en-US", "English (built in)"));

        return choices;
    }

    private static byte[] EncodeBgraToPng(byte[] bgraPixels, int pxW, int pxH)
    {
        var bmpSrc = BitmapSource.Create(pxW, pxH, 300, 300, PixelFormats.Bgra32, null, bgraPixels, pxW * 4);
        bmpSrc.Freeze();
        using var ms = new MemoryStream();
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmpSrc));
        enc.Save(ms);
        return ms.ToArray();
    }

    private static double WordBoxOverlapFraction(OcrWordBox a, OcrWordBox b)
    {
        double x1 = Math.Max(a.X, b.X);
        double y1 = Math.Max(a.Y, b.Y);
        double x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        double y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        if (x2 <= x1 || y2 <= y1) return 0.0;
        double inter = (x2 - x1) * (y2 - y1);
        double minArea = Math.Max(1.0, Math.Min(a.Width * a.Height, b.Width * b.Height));
        return inter / minArea;
    }

    private static bool ContainsDevanagariLetter(string s)
    {
        foreach (char ch in s)
            if (ch is (>= '\u0900' and <= '\u0963') or (>= '\u0966' and <= '\u097F')) return true;
        return false;
    }

    internal readonly record struct RescueAtlasSlot(
        Int32Rect SourceRect,
        int AtlasX,
        int AtlasY,
        int ScaledW,
        int ScaledH,
        double Scale);

    internal sealed record RescueAtlasSheet(
        byte[] BgraPixels,
        int Width,
        int Height,
        List<RescueAtlasSlot> Slots);

    /// <summary>
    /// Detects English-OCR-over-Hindi garbled invisible layers (e.g., "Grafti-ftarg aRIt HGT TT:-997")
    /// while leaving clean digital/OCR English, CamelCase technical terms, and valid Hindi text untouched.
    /// </summary>
    internal static bool IsLikelyGarbledInvisibleOcr(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        int nonWs = 0, dev = 0;
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            nonWs++;
            if (ch is >= '\u0900' and <= '\u097F') dev++;
        }
        if (nonWs < 20 || dev >= 3) return false;

        int alphaTokens = 0, garbled = 0;
        foreach (string tok in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            int letterCount = 0, asciiLetters = 0, vowels = 0;
            bool allUpperAlpha = true, hasLower = false, hasDigit = false, hasWeirdChar = false, hasWeirdSym = false;
            for (int i = 0; i < tok.Length; i++)
            {
                char c = tok[i];
                if (c < 32 || (c >= '\u00C0' && c <= '\u00FF')) hasWeirdChar = true;
                if (c is '*' or '+' or '~' or '^' or '`' or '=') hasWeirdSym = true;
                if (char.IsDigit(c)) hasDigit = true;
                if (char.IsLetter(c))
                {
                    letterCount++;
                    if (!char.IsUpper(c)) allUpperAlpha = false;
                    if (char.IsLower(c)) hasLower = true;
                    char lc = char.ToLowerInvariant(c);
                    if (lc is >= 'a' and <= 'z')
                    {
                        asciiLetters++;
                        if (lc is 'a' or 'e' or 'i' or 'o' or 'u' or 'y') vowels++;
                    }
                }
            }
            if (letterCount == 0) continue;
            alphaTokens++;

            bool hasWeirdCase = false;
            for (int i = 1; i < tok.Length && !hasWeirdCase; i++)
            {
                if (char.IsUpper(tok[i]) && char.IsLower(tok[i - 1]))
                {
                    bool nextIsLower = i + 1 < tok.Length && char.IsLower(tok[i + 1]);
                    if (!nextIsLower)
                        hasWeirdCase = true;
                    else if (char.IsLower(tok[0]) && !(i == 1 && tok[0] == 'i' && tok.Length >= 4))
                        hasWeirdCase = true;
                }
                else if (i >= 2 && char.IsLower(tok[i]) && char.IsUpper(tok[i - 1]) && char.IsUpper(tok[i - 2]))
                {
                    if (!(i == tok.Length - 1 && tok[i] == 's'))
                        hasWeirdCase = true;
                }
            }

            bool noVowelGibberish = (asciiLetters >= 4 && vowels == 0)
                || (asciiLetters >= 3 && vowels == 0 && !allUpperAlpha);

            bool isOrdinal = tok.EndsWith("st", StringComparison.OrdinalIgnoreCase)
                || tok.EndsWith("nd", StringComparison.OrdinalIgnoreCase)
                || tok.EndsWith("rd", StringComparison.OrdinalIgnoreCase)
                || tok.EndsWith("th", StringComparison.OrdinalIgnoreCase);
            // Standard tax/statutory form box codes like Form 1042-S boxes "3a", "4b", "7c", "12m", "13a"
            bool isFormBoxCode = tok.Length is >= 2 and <= 4 && char.IsDigit(tok[0]) && letterCount is 1 or 2 &&
                tok.All(ch => char.IsDigit(ch) || char.IsLetter(ch));
            bool hasChaos = hasWeirdSym
                || (tok.Contains(":-", StringComparison.Ordinal) && letterCount <= 3)
                || (hasLower && hasDigit && tok.Length <= 5 && !isOrdinal && !isFormBoxCode)
                || (letterCount >= 2 && hasDigit && char.IsDigit(tok[0]) && char.IsDigit(tok[^1]));

            if (hasWeirdChar || hasWeirdCase || noVowelGibberish || hasChaos)
                garbled++;
        }

        return alphaTokens >= 4 && garbled >= 4 && garbled * 100 >= alphaTokens * 35;
    }

    /// <summary>
    /// Erases long thin horizontal/vertical table borders to white while protecting Devanagari shirorekha top bars
    /// and solid stamps/graphics. Returns null when no table rules are found (zero copy overhead on non-table pages).
    /// </summary>
    internal static byte[]? TryBuildGridCleanedBgra(byte[] bgraPixels, int pxW, int pxH)
    {
        if (pxW < 240 || pxH < 120) return null;
        int total = pxW * pxH;
        var ink = new byte[total];
        for (int y = 0; y < pxH; y++)
        {
            int rOff = y * pxW * 4;
            int iOff = y * pxW;
            for (int x = 0; x < pxW; x++)
            {
                int o = rOff + x * 4;
                int g = (bgraPixels[o + 2] * 77 + bgraPixels[o + 1] * 150 + bgraPixels[o] * 29) >> 8;
                if (g < 196) ink[iOff + x] = 1;
            }
        }

        var erase = new byte[total];
        int erasedAny = 0;
        int minVRun = Math.Max(80, pxH * 32 / 1000);
        int minHRun = Math.Max(220, pxW * 16 / 100);

        // Vertical thin table rules (bridges <=2px scan breaks; thinness guard protects filled graphics/stamps)
        for (int x = 0; x < pxW; x++)
        {
            int y = 0;
            while (y < pxH)
            {
                if (ink[y * pxW + x] == 0) { y++; continue; }
                int s = y, gap = 0;
                while (y < pxH)
                {
                    if (ink[y * pxW + x] != 0) gap = 0;
                    else if (++gap > 2) break;
                    y++;
                }
                int e = y - gap;
                int len = e - s;
                if (len < minVRun) continue;

                int x0 = Math.Max(0, x - 8), x1 = Math.Min(pxW - 1, x + 8);
                int thinRows = 0;
                for (int r = s; r < e; r++)
                {
                    int row = r * pxW, cnt = 0;
                    for (int cx = x0; cx <= x1; cx++) cnt += ink[row + cx];
                    if (cnt <= 7) thinRows++;
                }
                if (thinRows * 100 >= len * 55)
                {
                    int ex0 = Math.Max(0, x - 1), ex1 = Math.Min(pxW - 1, x + 1);
                    for (int r = s; r < e; r++)
                    {
                        int row = r * pxW;
                        for (int cx = ex0; cx <= ex1; cx++) erase[row + cx] = 1;
                    }
                    erasedAny++;
                }
            }
        }

        // Horizontal thin table rules (shirorekha guard checks 5..9px above & below so Devanagari lines stay intact)
        for (int y = 0; y < pxH; y++)
        {
            int row = y * pxW;
            int x = 0;
            while (x < pxW)
            {
                if (ink[row + x] == 0) { x++; continue; }
                int s = x, gap = 0;
                while (x < pxW)
                {
                    if (ink[row + x] != 0) gap = 0;
                    else if (++gap > 2) break;
                    x++;
                }
                int e = x - gap;
                int len = e - s;
                if (len < minHRun) continue;

                int ya0 = Math.Max(0, y - 9), ya1 = Math.Max(0, y - 4);
                int yb0 = Math.Min(pxH, y + 5), yb1 = Math.Min(pxH, y + 10);
                int aboveCols = 0, belowCols = 0;
                for (int cx = s; cx < e; cx++)
                {
                    for (int ry = ya0; ry < ya1; ry++)
                        if (ink[ry * pxW + cx] != 0) { aboveCols++; break; }
                    for (int ry = yb0; ry < yb1; ry++)
                        if (ink[ry * pxW + cx] != 0) { belowCols++; break; }
                }
                if (aboveCols * 100 < len * 30 && belowCols * 100 < len * 30)
                {
                    int ey0 = Math.Max(0, y - 1), ey1 = Math.Min(pxH - 1, y + 1);
                    for (int ry = ey0; ry <= ey1; ry++)
                        Array.Fill(erase, (byte)1, ry * pxW + s, len);
                    erasedAny++;
                }
            }
        }

        if (erasedAny == 0) return null;

        var cleaned = (byte[])bgraPixels.Clone();
        for (int i = 0; i < total; i++)
        {
            if (erase[i] == 0) continue;
            int o = i * 4;
            cleaned[o] = 255; cleaned[o + 1] = 255; cleaned[o + 2] = 255; cleaned[o + 3] = 255;
        }
        return cleaned;
    }

    /// <summary>
    /// Detects ALL text-like horizontal ink strips on a preprocessed page not covered by Pass 1,
    /// using Pass 1's median word height to filter dust/borders/graphics and split multi-line blocks into single lines.
    /// </summary>
    internal static List<Int32Rect> FindUncoveredInkRegions(
        byte[] bgraPixels,
        int pxW,
        int pxH,
        IReadOnlyList<OcrWordBox> coveredWords)
    {
        var regions = new List<Int32Rect>();
        if (pxW < 48 || pxH < 24) return regions;

        int ds = Math.Max(pxW, pxH) > 1200 ? 2 : 1;
        int gw = Math.Max(1, pxW / ds);
        int gh = Math.Max(1, pxH / ds);
        var ink = new byte[gw * gh];

        for (int y = 0; y < gh; y++)
        {
            int sy = Math.Min(pxH - 1, y * ds);
            int rowOff = sy * pxW * 4;
            int outRow = y * gw;
            for (int x = 0; x < gw; x++)
            {
                int sx = Math.Min(pxW - 1, x * ds);
                int o = rowOff + sx * 4;
                int g = (bgraPixels[o + 2] * 77 + bgraPixels[o + 1] * 150 + bgraPixels[o] * 29) >> 8;
                if (g < 196) ink[outRow + x] = 1;
            }
        }

        // Compute Pass 1 median word height to separate genuine text lines from scanner speckles and large stamps/graphics
        double medianWordH = 0;
        if (coveredWords.Count >= 3)
        {
            var hs = coveredWords.Select(w => w.Height).Where(h => h >= 8 && h <= 160).OrderBy(h => h).ToList();
            if (hs.Count >= 3) medianWordH = hs[hs.Count / 2];
        }
        int minBandH = medianWordH > 0
            ? Math.Clamp((int)Math.Round(medianWordH * 0.36 / ds), 4, 16)
            : Math.Max(4, 9 / ds);
        int maxLineH = medianWordH > 0
            ? Math.Clamp((int)Math.Round(medianWordH * 2.25 / ds), 18, Math.Max(24, gh * 22 / 100))
            : Math.Max(24, 72 / ds);

        // Mask out pixels already covered by Pass 1 recognized word boxes (with 4px safety padding)
        int pad = Math.Max(2, 4 / ds);
        foreach (OcrWordBox w in coveredWords)
        {
            if (w.Width <= 0 || w.Height <= 0) continue;
            int x0 = Math.Clamp((int)Math.Floor(w.X / ds) - pad, 0, gw - 1);
            int y0 = Math.Clamp((int)Math.Floor(w.Y / ds) - pad, 0, gh - 1);
            int x1 = Math.Clamp((int)Math.Ceiling((w.X + w.Width) / ds) + pad, 0, gw - 1);
            int y1 = Math.Clamp((int)Math.Ceiling((w.Y + w.Height) / ds) + pad, 0, gh - 1);
            if (x1 < x0 || y1 < y0) continue;
            int span = x1 - x0 + 1;
            for (int y = y0; y <= y1; y++)
                Array.Clear(ink, y * gw + x0, span);
        }

        // Suppress thin horizontal (>=16% width) and vertical (>=3.2% height) table borders with shirorekha/thinness guards
        int maxHRun = Math.Max(36, gw * 16 / 100);
        for (int y = 0; y < gh; y++)
        {
            int row = y * gw, run = 0;
            for (int x = 0; x <= gw; x++)
            {
                if (x < gw && ink[row + x] != 0) run++;
                else
                {
                    if (run >= maxHRun)
                    {
                        int s = x - run;
                        int ya0 = Math.Max(0, y - 4), ya1 = Math.Max(0, y - 1);
                        int yb0 = Math.Min(gh, y + 2), yb1 = Math.Min(gh, y + 5);
                        int aboveCols = 0, belowCols = 0;
                        for (int cx = s; cx < x; cx++)
                        {
                            for (int ry = ya0; ry < ya1; ry++) if (ink[ry * gw + cx] != 0) { aboveCols++; break; }
                            for (int ry = yb0; ry < yb1; ry++) if (ink[ry * gw + cx] != 0) { belowCols++; break; }
                        }
                        if (aboveCols * 100 < run * 35 && belowCols * 100 < run * 35)
                            Array.Clear(ink, row + s, run);
                    }
                    run = 0;
                }
            }
        }
        int maxVRun = Math.Max(28, gh * 32 / 1000);
        for (int x = 0; x < gw; x++)
        {
            int run = 0;
            for (int y = 0; y <= gh; y++)
            {
                if (y < gh && ink[y * gw + x] != 0) run++;
                else
                {
                    if (run >= maxVRun)
                    {
                        int s = y - run;
                        int x0 = Math.Max(0, x - 4), x1 = Math.Min(gw - 1, x + 4);
                        int thinRows = 0;
                        for (int r = s; r < y; r++)
                        {
                            int cnt = 0;
                            for (int cx = x0; cx <= x1; cx++) cnt += ink[r * gw + cx];
                            if (cnt <= 4) thinRows++;
                        }
                        if (thinRows * 100 >= run * 55)
                            for (int k = s; k < y; k++) ink[k * gw + x] = 0;
                    }
                    run = 0;
                }
            }
        }

        // Project rows to find horizontal text bands, splitting tall multi-line blocks at projection valleys
        var rowCounts = new int[gh];
        for (int y = 0; y < gh; y++)
        {
            int row = y * gw, cnt = 0;
            for (int x = 0; x < gw; x++) cnt += ink[row + x];
            rowCounts[y] = cnt;
        }

        var lineBands = new List<(int Top, int Bot)>();
        void CollectSplitBands(int bStart, int bEnd, int depth)
        {
            int bh = bEnd - bStart + 1;
            if (bh < minBandH) return;
            if (bh > maxLineH && depth < 4)
            {
                int peak = 0;
                for (int y = bStart; y <= bEnd; y++)
                    if (rowCounts[y] > peak) peak = rowCounts[y];
                int margin = Math.Max(minBandH, bh / 6);
                int bestY = -1, bestVal = int.MaxValue;
                for (int y = bStart + margin; y <= bEnd - margin; y++)
                {
                    if (rowCounts[y] < bestVal)
                    {
                        bestVal = rowCounts[y];
                        bestY = y;
                    }
                }
                if (bestY > bStart && bestY < bEnd && bestVal <= Math.Max(3, peak * 25 / 100))
                {
                    CollectSplitBands(bStart, bestY - 1, depth + 1);
                    CollectSplitBands(bestY + 1, bEnd, depth + 1);
                    return;
                }
            }
            if (bh <= gh * 30 / 100)
                lineBands.Add((bStart, bEnd));
        }

        int minRowInk = Math.Max(3, 4 / ds);
        int yGapMax = Math.Max(1, 3 / ds);
        int yCur = 0;
        while (yCur < gh)
        {
            if (rowCounts[yCur] < minRowInk) { yCur++; continue; }
            int bandStart = yCur, gap = 0;
            while (yCur < gh)
            {
                if (rowCounts[yCur] >= minRowInk) gap = 0;
                else if (++gap > yGapMax) break;
                yCur++;
            }
            int bandEnd = Math.Clamp(yCur - gap - (gap == 0 ? 1 : 0), bandStart, gh - 1);
            CollectSplitBands(bandStart, bandEnd, depth: 0);
        }

        foreach (var (bandStart, bandEnd) in lineBands)
        {
            int bh = bandEnd - bandStart + 1;
            int xGapMax = Math.Max(6, bh * 13 / 10);
            int xCur = 0;
            while (xCur < gw)
            {
                bool hasColInk = false;
                for (int y = bandStart; y <= bandEnd; y++)
                    if (ink[y * gw + xCur] != 0) { hasColInk = true; break; }
                if (!hasColInk) { xCur++; continue; }

                int sx = xCur, xGap = 0;
                while (xCur < gw)
                {
                    bool colInk = false;
                    for (int y = bandStart; y <= bandEnd; y++)
                        if (ink[y * gw + xCur] != 0) { colInk = true; break; }
                    if (colInk) xGap = 0;
                    else if (++xGap > xGapMax) break;
                    xCur++;
                }
                int ex = Math.Clamp(xCur - xGap - (xGap == 0 ? 1 : 0), sx, gw - 1);
                int bw = ex - sx + 1;
                if (bw < Math.Max(6, 12 / ds)) continue;

                int minY = bandEnd, maxY = bandStart, inkPx = 0;
                for (int y = bandStart; y <= bandEnd; y++)
                {
                    int row = y * gw;
                    for (int x = sx; x <= ex; x++)
                    {
                        if (ink[row + x] != 0)
                        {
                            inkPx++;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }
                int th = maxY - minY + 1;
                if (th < minBandH) continue;
                // Drop oversized boxy graphics/stamps while keeping genuine text strips
                if (th > maxLineH * 1.6 && bw < th * 1.2) continue;
                double density = inkPx / (double)Math.Max(1, bw * th);
                if (inkPx < Math.Max(12, 24 / (ds * ds)) || density < 0.035 || density > 0.72) continue;

                int rx = Math.Clamp(sx * ds - 6, 0, pxW - 1);
                int ry = Math.Clamp(minY * ds - 6, 0, pxH - 1);
                int rw = Math.Clamp((ex - sx + 1) * ds + 12, 1, pxW - rx);
                int rh = Math.Clamp(th * ds + 12, 1, pxH - ry);
                if (rw >= 14 && rh >= 10)
                    regions.Add(new Int32Rect(rx, ry, rw, rh));
            }
        }

        return regions;
    }

    /// <summary>
    /// Packs ALL uncovered text strips into one (or chunked if >9600px tall) locally contrast-enhanced,
    /// height-normalized (~48px) Rescue Sheet so Tesseract rescues 100+ missed words/cells in ONE call.
    /// </summary>
    internal static List<RescueAtlasSheet> BuildNormalizedRescueSheets(
        byte[] bgraPixels,
        int pxW,
        int pxH,
        IReadOnlyList<Int32Rect> regions)
    {
        var sheets = new List<RescueAtlasSheet>();
        if (regions.Count == 0) return sheets;

        const double TargetTextH = 48.0;
        const int PadX = 24;
        const int GapY = 28;
        const int MaxScaledW = 2200;
        const int MaxSheetH = 9600;

        // Measure scaled dimensions for every region and partition into sheet chunks if extremely tall
        var planned = new List<(Int32Rect Src, int Sw, int Sh, double Scale)>(regions.Count);
        foreach (Int32Rect r in regions)
        {
            double sc = Math.Clamp(TargetTextH / Math.Max(12.0, r.Height), 0.75, 2.4);
            if (r.Width * sc > MaxScaledW)
                sc = MaxScaledW / Math.Max(1.0, r.Width);
            int sw = Math.Max(8, (int)Math.Round(r.Width * sc));
            int sh = Math.Max(8, (int)Math.Round(r.Height * sc));
            planned.Add((r, sw, sh, sc));
        }

        int idx = 0;
        while (idx < planned.Count)
        {
            int batchStart = idx;
            int sheetW = PadX * 2 + 64;
            int curY = GapY;
            var slots = new List<RescueAtlasSlot>();

            while (idx < planned.Count)
            {
                var p = planned[idx];
                if (slots.Count > 0 && curY + p.Sh + GapY > MaxSheetH)
                    break;
                slots.Add(new RescueAtlasSlot(p.Src, PadX, curY, p.Sw, p.Sh, p.Scale));
                sheetW = Math.Max(sheetW, p.Sw + PadX * 2);
                curY += p.Sh + GapY;
                idx++;
            }

            int sheetH = curY;
            var atlasPx = new byte[sheetW * sheetH * 4];
            Array.Fill(atlasPx, (byte)255);

            foreach (RescueAtlasSlot slot in slots)
            {
                Int32Rect r = slot.SourceRect;
                int cw = r.Width, ch = r.Height;

                // Local min/max luminance stretch per strip so faded gray Hindi ink becomes crisp black-on-white
                int minL = 255, maxL = 0;
                var stripLum = new byte[cw * ch];
                for (int y = 0; y < ch; y++)
                {
                    int srcRow = (r.Y + y) * pxW * 4;
                    int dstRow = y * cw;
                    for (int x = 0; x < cw; x++)
                    {
                        int so = srcRow + (r.X + x) * 4;
                        byte g = (byte)((bgraPixels[so + 2] * 77 + bgraPixels[so + 1] * 150 + bgraPixels[so] * 29) >> 8);
                        stripLum[dstRow + x] = g;
                        if (g < minL) minL = g;
                        if (g > maxL) maxL = g;
                    }
                }
                int span = Math.Max(24, maxL - minL);
                for (int i = 0; i < stripLum.Length; i++)
                {
                    int stretched = Math.Clamp((stripLum[i] - minL) * 255 / span, 0, 255);
                    stripLum[i] = stretched >= 226 ? (byte)255 : (byte)Math.Clamp(stretched * 85 / 100, 0, 255);
                }

                // Pure bilinear resample directly into the Rescue Sheet buffer (zero WPF bitmap churn)
                double invX = cw / (double)slot.ScaledW;
                double invY = ch / (double)slot.ScaledH;
                for (int dy = 0; dy < slot.ScaledH; dy++)
                {
                    double sy = (dy + 0.5) * invY - 0.5;
                    int y0 = Math.Clamp((int)Math.Floor(sy), 0, ch - 1);
                    int y1 = Math.Min(ch - 1, y0 + 1);
                    double wy = Math.Clamp(sy - y0, 0.0, 1.0);
                    int r0 = y0 * cw, r1 = y1 * cw;
                    int atlasRow = (slot.AtlasY + dy) * sheetW * 4;

                    for (int dx = 0; dx < slot.ScaledW; dx++)
                    {
                        double sx = (dx + 0.5) * invX - 0.5;
                        int x0 = Math.Clamp((int)Math.Floor(sx), 0, cw - 1);
                        int x1 = Math.Min(cw - 1, x0 + 1);
                        double wx = Math.Clamp(sx - x0, 0.0, 1.0);

                        double top = stripLum[r0 + x0] * (1.0 - wx) + stripLum[r0 + x1] * wx;
                        double bot = stripLum[r1 + x0] * (1.0 - wx) + stripLum[r1 + x1] * wx;
                        byte v = (byte)Math.Clamp(Math.Round(top * (1.0 - wy) + bot * wy), 0, 255);

                        int ao = atlasRow + (slot.AtlasX + dx) * 4;
                        atlasPx[ao] = v; atlasPx[ao + 1] = v; atlasPx[ao + 2] = v; atlasPx[ao + 3] = 255;
                    }
                }
            }

            sheets.Add(new RescueAtlasSheet(atlasPx, sheetW, sheetH, slots));
        }

        return sheets;
    }

    internal static List<OcrWordBox> MapAtlasWordsToSource(
        IReadOnlyList<OcrWordBox> atlasWords,
        IReadOnlyList<RescueAtlasSlot> slots,
        int pxW,
        int pxH)
    {
        var mapped = new List<OcrWordBox>(atlasWords.Count);
        foreach (OcrWordBox aw in atlasWords)
        {
            double midY = aw.Y + aw.Height * 0.5;
            RescueAtlasSlot? hit = null;
            double bestDist = double.MaxValue;
            foreach (RescueAtlasSlot s in slots)
            {
                if (midY >= s.AtlasY - 12 && midY <= s.AtlasY + s.ScaledH + 12)
                {
                    double d = Math.Abs(midY - (s.AtlasY + s.ScaledH * 0.5));
                    if (d < bestDist) { bestDist = d; hit = s; }
                }
            }
            if (hit is not { } slot) continue;

            double origX = slot.SourceRect.X + (aw.X - slot.AtlasX) / slot.Scale;
            double origY = slot.SourceRect.Y + (aw.Y - slot.AtlasY) / slot.Scale;
            double origW = aw.Width / slot.Scale;
            double origH = aw.Height / slot.Scale;
            if (origW < 2 || origH < 2) continue;

            double cx = Math.Clamp(origX, 0, Math.Max(0, pxW - 2));
            double cy = Math.Clamp(origY, 0, Math.Max(0, pxH - 2));
            double cw = Math.Min(origW, pxW - cx);
            double ch = Math.Min(origH, pxH - cy);
            if (cw >= 2 && ch >= 2)
                mapped.Add(new OcrWordBox(aw.Text, cx, cy, cw, ch));
        }
        return mapped;
    }

    private static List<OcrWordBox>? TryRecognizeWithTesseract(
        byte[] bgraPixels,
        int pxW,
        int pxH,
        string tessLangSpec,
        bool preferPureHindiRescue = false)
    {
        if (!IsVcRedistX64Installed()) return null;
        string tessDir = GetTessdataDirectory();
        foreach (string code in tessLangSpec.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!File.Exists(Path.Combine(tessDir, $"{code}.traineddata")))
                return null;
        }

        try
        {
            // Strip boxed table grid lines before Pass 1 so Tesseract doesn't drop bordered Jamabandi rows as graphics
            byte[] workPx = TryBuildGridCleanedBgra(bgraPixels, pxW, pxH) ?? bgraPixels;
            byte[] pngBytes = EncodeBgraToPng(workPx, pxW, pxH);

            // Tesseract Engine is not thread-safe; serialize per-page LSTM recognition cleanly
            lock (TesseractSync)
            {
                using var engine = new TesseractOCR.Engine(tessDir, tessLangSpec, TesseractOCR.Enums.EngineMode.LstmOnly);
                using var img = TesseractOCR.Pix.Image.LoadFromMemory(pngBytes);
                static List<OcrWordBox> ReadWords(TesseractOCR.Page p)
                {
                    var list = new List<OcrWordBox>();
                    foreach (var block in p.Layout)
                        foreach (var para in block.Paragraphs)
                            foreach (var line in para.TextLines)
                                foreach (var word in line.Words)
                                {
                                    string txt = (word.Text ?? string.Empty).Trim();
                                    if (txt.Length == 0 || word.BoundingBox is not { } bb) continue;
                                    if (bb.Width <= 0 || bb.Height <= 0) continue;
                                    list.Add(new OcrWordBox(txt, bb.X1, bb.Y1, bb.Width, bb.Height));
                                }
                    return list;
                }

                // Pass 1: Standard layout analysis (clean pages finish right here in 1 call!)
                List<OcrWordBox> words;
                using (var page = engine.Process(img, TesseractOCR.Enums.PageSegMode.Auto))
                    words = ReadWords(page);

                if (words.Count == 0)
                {
                    using var blockPage = engine.Process(img, TesseractOCR.Enums.PageSegMode.SingleBlock);
                    words = ReadWords(blockPage);
                }

                // Pass 2: Single-Shot Normalized Rescue Sheet (Atlas) — packs ALL uncovered text strips onto one
                // locally enhanced 48px-normalized sheet and rescues every missed word/table cell cleanly.
                List<Int32Rect> missed = FindUncoveredInkRegions(workPx, pxW, pxH, words);
                if (missed.Count > 0)
                {
                    List<RescueAtlasSheet> sheets = BuildNormalizedRescueSheets(workPx, pxW, pxH, missed);
                    int devWords = words.Count(w => ContainsDevanagariLetter(w.Text));
                    bool usePureHindi = tessLangSpec.Contains("hin", StringComparison.OrdinalIgnoreCase)
                        && tessLangSpec != "hin"
                        && HasTesseractModel("hin")
                        && (preferPureHindiRescue || devWords >= 2);

                    TesseractOCR.Engine? pureHinEngine = null;
                    try
                    {
                        TesseractOCR.Engine rescueEng = engine;
                        if (usePureHindi)
                        {
                            pureHinEngine = new TesseractOCR.Engine(tessDir, "hin", TesseractOCR.Enums.EngineMode.LstmOnly);
                            rescueEng = pureHinEngine;
                        }

                        static bool SlotHasWord(RescueAtlasSlot s, IReadOnlyList<OcrWordBox> atlasWords)
                        {
                            foreach (OcrWordBox aw in atlasWords)
                            {
                                double my = aw.Y + aw.Height * 0.5;
                                if (my >= s.AtlasY - 10 && my <= s.AtlasY + s.ScaledH + 10) return true;
                            }
                            return false;
                        }

                        void MergeRescued(IEnumerable<OcrWordBox> candidates)
                        {
                            foreach (OcrWordBox rw in candidates)
                            {
                                if (!words.Any(existing => WordBoxOverlapFraction(rw, existing) >= 0.30))
                                    words.Add(rw);
                            }
                        }

                        int singleLineBudget = 16;
                        foreach (RescueAtlasSheet sheet in sheets)
                        {
                            byte[] sheetPng = EncodeBgraToPng(sheet.BgraPixels, sheet.Width, sheet.Height);
                            using var sheetImg = TesseractOCR.Pix.Image.LoadFromMemory(sheetPng);

                            List<OcrWordBox> atlasWords;
                            using (var rp = rescueEng.Process(sheetImg, TesseractOCR.Enums.PageSegMode.SingleBlock))
                                atlasWords = ReadWords(rp);
                            MergeRescued(MapAtlasWordsToSource(atlasWords, sheet.Slots, pxW, pxH));

                            // Narrow/staggered table cells dropped by SingleBlock -> single SparseText pass on the same sheet
                            var emptySlots = sheet.Slots.Where(s => !SlotHasWord(s, atlasWords)).ToList();
                            if (emptySlots.Count > 0)
                            {
                                List<OcrWordBox> sparseWords;
                                using (var sp = rescueEng.Process(sheetImg, TesseractOCR.Enums.PageSegMode.SparseText))
                                    sparseWords = ReadWords(sp);
                                MergeRescued(MapAtlasWordsToSource(sparseWords, emptySlots, pxW, pxH));
                                emptySlots = emptySlots.Where(s => !SlotHasWord(s, sparseWords)).ToList();
                            }

                            // Last-resort SingleLine pass for up to 16 stubborn single-line strips (e.g. boxed Jamabandi headers)
                            foreach (RescueAtlasSlot slot in emptySlots)
                            {
                                if (singleLineBudget <= 0) break;
                                singleLineBudget--;
                                const int pad = 16;
                                int cw = slot.ScaledW + pad * 2;
                                int ch = slot.ScaledH + pad * 2;
                                var cropPx = new byte[cw * ch * 4];
                                Array.Fill(cropPx, (byte)255);
                                for (int ry = 0; ry < slot.ScaledH; ry++)
                                {
                                    int srcOff = ((slot.AtlasY + ry) * sheet.Width + slot.AtlasX) * 4;
                                    int dstOff = ((ry + pad) * cw + pad) * 4;
                                    Buffer.BlockCopy(sheet.BgraPixels, srcOff, cropPx, dstOff, slot.ScaledW * 4);
                                }
                                byte[] cropPng = EncodeBgraToPng(cropPx, cw, ch);
                                using var cropImg = TesseractOCR.Pix.Image.LoadFromMemory(cropPng);
                                using var lp = rescueEng.Process(cropImg, TesseractOCR.Enums.PageSegMode.SingleLine);
                                var shifted = new RescueAtlasSlot(slot.SourceRect, pad, pad, slot.ScaledW, slot.ScaledH, slot.Scale);
                                MergeRescued(MapAtlasWordsToSource(ReadWords(lp), [shifted], pxW, pxH));
                            }
                        }
                    }
                    finally
                    {
                        pureHinEngine?.Dispose();
                    }
                }

                return words;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OCR", $"Tesseract ({tessLangSpec}) fallback to Windows OCR", ex.Message);
            return null;
        }
    }

    private static OcrEngine CreateEngine(string? languageTag)
    {
        OcrEngine? engine = null;
        if (!string.IsNullOrWhiteSpace(languageTag) && !languageTag.Equals(BilingualTag, StringComparison.OrdinalIgnoreCase))
            engine = OcrEngine.TryCreateFromLanguage(new Language(languageTag));
        engine ??= OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null)
        {
            var first = OcrEngine.AvailableRecognizerLanguages.FirstOrDefault();
            if (first is not null) engine = OcrEngine.TryCreateFromLanguage(first);
        }
        return engine ?? throw new InvalidOperationException(
            "No Windows OCR language pack is installed. Install English or Hindi under Windows Settings -> Time & Language -> Language.");
    }

    /// <summary>
    /// Detects significant embedded images on a hybrid page (e.g., an Assessment Order with digital text AND a pasted
    /// scanned notice/table/Hindi document) whose bounding boxes contain little or no selectable PDF text.
    /// </summary>
    public static List<PdfRect> FindUntextedImageRegions(PdfEngine engine, int pageIndex, PageTextLayout? existingLayout = null)
    {
        var regions = new List<PdfRect>();
        if (pageIndex < 0 || pageIndex >= engine.PageCount) return regions;

        PdfPageSize sz = engine.PageSizes[pageIndex];
        double pageArea = Math.Max(1.0, sz.WidthPt * sz.HeightPt);
        List<PageEmbeddedImage> imgs = engine.GetPageEmbeddedImages(pageIndex, skipFullPageBackdrop: false);
        if (imgs.Count == 0) return regions;

        PageTextLayout layout = existingLayout ?? engine.GetTextLayout(pageIndex);

        foreach (PageEmbeddedImage img in imgs)
        {
            double wPt = img.Right - img.Left;
            double hPt = img.Top - img.Bottom;
            // Skip tiny icons, bullet glyphs, or thin divider bars; keep genuine scanned blocks/tables/notices
            if (wPt < 64.0 || hPt < 24.0) continue;
            if ((wPt * hPt) / pageArea < 0.012 && wPt < 110.0) continue;

            // Count existing selectable non-whitespace characters whose center falls inside this image
            int charsInside = 0;
            for (int c = 0; c < layout.Chars.Length; c++)
            {
                ref readonly TextCharBox ch = ref layout.Chars[c];
                if (!ch.HasBox || ch.Unicode <= 32) continue;
                double cx = (ch.Left + ch.Right) * 0.5;
                double cy = (ch.Bottom + ch.Top) * 0.5;
                if (cx >= img.Left - 2.0 && cx <= img.Right + 2.0 && cy >= img.Bottom - 2.0 && cy <= img.Top + 2.0)
                {
                    charsInside++;
                    if (charsInside >= 10) break;
                }
            }

            if (charsInside < 10)
            {
                double cl = Math.Clamp(img.Left, 0.0, sz.WidthPt);
                double cr = Math.Clamp(img.Right, 0.0, sz.WidthPt);
                double cb = Math.Clamp(img.Bottom, 0.0, sz.HeightPt);
                double ct = Math.Clamp(img.Top, 0.0, sz.HeightPt);
                if (cr - cl >= 48.0 && ct - cb >= 20.0)
                    regions.Add(new PdfRect(cl, ct, cr, cb));
            }
        }

        MergeOverlappingRegions(regions);
        return regions;
    }

    private static void MergeOverlappingRegions(List<PdfRect> regions)
    {
        for (int i = regions.Count - 1; i >= 0; i--)
        {
            for (int j = 0; j < i; j++)
            {
                PdfRect a = regions[j], b = regions[i];
                double ox = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
                double oy = Math.Min(a.Top, b.Top) - Math.Max(a.Bottom, b.Bottom);
                if (ox > 0 && oy > 0)
                {
                    double inter = ox * oy;
                    double minA = Math.Max(1.0, Math.Min((a.Right - a.Left) * (a.Top - a.Bottom), (b.Right - b.Left) * (b.Top - b.Bottom)));
                    if (inter / minA >= 0.60)
                    {
                        regions[j] = new PdfRect(Math.Min(a.Left, b.Left), Math.Max(a.Top, b.Top), Math.Max(a.Right, b.Right), Math.Min(a.Bottom, b.Bottom));
                        regions.RemoveAt(i);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// OCRs only the untexted embedded image regions on a hybrid page, upscaling small crops for crisp Devanagari/English
    /// recognition and projecting recognized word boxes back into full-page pixel coordinates.
    /// </summary>
    public static Task<OcrPageResult> RecognizeImageRegionsAsync(
        PdfEngine pdfEngine,
        int pageIndex,
        IReadOnlyList<PdfRect> regions,
        string? languageTag = null,
        int dpi = 300,
        CancellationToken ct = default)
        => RecognizeImageRegionsCoreAsync(pdfEngine, pageIndex, regions, languageTag, dpi, preRenderedPage: null, ct);

    private static async Task<OcrPageResult> RecognizeImageRegionsCoreAsync(
        PdfEngine pdfEngine,
        int pageIndex,
        IReadOnlyList<PdfRect> regions,
        string? languageTag,
        int dpi,
        BitmapSource? preRenderedPage,
        CancellationToken ct)
    {
        PdfPageSize sz = pdfEngine.PageSizes[pageIndex];
        ComputeRenderSize(sz, dpi, maxSidePx: 3600, out int fullW, out int fullH);
        if (regions.Count == 0)
            return new OcrPageResult(pageIndex, string.Empty, [], fullW, fullH);

        BitmapSource fullBmp = preRenderedPage ?? pdfEngine.RenderPage(pageIndex, fullW, fullH, rotationSteps: 0, dpi: dpi, forPrint: true, lcdText: false);
        fullW = fullBmp.PixelWidth;
        fullH = fullBmp.PixelHeight;
        PageCoordMap coordMap = pdfEngine.GetPageCoordMap(pageIndex, fullW, fullH, 0);
        var allWords = new List<OcrWordBox>();

        foreach (PdfRect reg in regions)
        {
            ct.ThrowIfCancellationRequested();
            Rect dip = coordMap.IsValid
                ? coordMap.PdfRectToDip(reg)
                : new Rect(
                    reg.Left / Math.Max(1.0, sz.WidthPt) * fullW,
                    (sz.HeightPt - reg.Top) / Math.Max(1.0, sz.HeightPt) * fullH,
                    (reg.Right - reg.Left) / Math.Max(1.0, sz.WidthPt) * fullW,
                    (reg.Top - reg.Bottom) / Math.Max(1.0, sz.HeightPt) * fullH);

            // Inset >=48px embedded images by 2px so white page margins never bleed into shaded photo edges
            bool inset = dip.Width >= 48.0 && dip.Height >= 48.0;
            int cx = Math.Clamp((int)Math.Floor(dip.Left) + (inset ? 2 : -4), 0, fullW - 1);
            int cy = Math.Clamp((int)Math.Floor(dip.Top) + (inset ? 2 : -4), 0, fullH - 1);
            int cw = Math.Clamp((int)Math.Ceiling(dip.Width) + (inset ? -4 : 8), 1, fullW - cx);
            int ch = Math.Clamp((int)Math.Ceiling(dip.Height) + (inset ? -4 : 8), 1, fullH - cy);
            if (cw < 24 || ch < 16) continue;

            var cropped = new CroppedBitmap(fullBmp, new Int32Rect(cx, cy, cw, ch));
            cropped.Freeze();
            BitmapSource crop = cropped;
            double upScale = 1.0;
            // Upscale narrow screenshots/embedded scans so Devanagari matras and small tables exceed WinRT OCR's sweet spot
            if (cw < 1000 && ch < 1000)
            {
                upScale = Math.Min(2.2, 1100.0 / Math.Max(cw, ch));
                if (upScale > 1.15)
                {
                    var scaled = new TransformedBitmap(crop, new ScaleTransform(upScale, upScale));
                    scaled.Freeze();
                    crop = scaled;
                }
                else
                {
                    upScale = 1.0;
                }
            }

            OcrPageResult sub = await RecognizeBitmapAsync(crop, pageIndex, languageTag, ct).ConfigureAwait(false);
            foreach (OcrWordBox w in sub.Words)
            {
                allWords.Add(new OcrWordBox(
                    w.Text,
                    cx + w.X / upScale,
                    cy + w.Y / upScale,
                    w.Width / upScale,
                    w.Height / upScale));
            }
        }

        List<OcrWordBox> ordered = SortWordsIntoReadingOrder(allWords);
        return new OcrPageResult(pageIndex, BuildReadingOrderText(ordered), ordered, fullW, fullH);
    }

    public static async Task<OcrPageResult> RecognizePageAsync(
        PdfEngine pdfEngine,
        int pageIndex,
        string? languageTag = null,
        int dpi = 300,
        CancellationToken ct = default)
    {
        PdfPageSize sz = pdfEngine.PageSizes[pageIndex];
        bool newEngine = UsesPpOcr(string.IsNullOrWhiteSpace(languageTag) ? DefaultLanguageTag : languageTag, out _);
        ComputeRenderSize(sz, dpi, maxSidePx: newEngine ? PpOcrEngine.RenderSide : 3600, out int pxW, out int pxH);

        BitmapSource bmp = pdfEngine.RenderPage(pageIndex, pxW, pxH, rotationSteps: 0, dpi: dpi, forPrint: true, lcdText: false);
        OcrPageResult fullRes = await RecognizeBitmapAsync(bmp, pageIndex, languageTag, ct).ConfigureAwait(false);

        // Safety net for hybrid pages (e.g., shaded phone photos on white digital orders):
        // rescue any non-backdrop embedded image that got <6 recognized words during full-page OCR.
        // The new engine finds text wherever it is on the page, so there it would only read every logo twice.
        List<PageEmbeddedImage> imgs = newEngine && fullRes.Words.Count > 0 ? [] : pdfEngine.GetPageEmbeddedImages(pageIndex, skipFullPageBackdrop: true);
        if (imgs.Count > 0)
        {
            double pageArea = Math.Max(1.0, sz.WidthPt * sz.HeightPt);
            PageCoordMap cmap = pdfEngine.GetPageCoordMap(pageIndex, pxW, pxH, 0);
            var missedRegs = new List<PdfRect>();
            foreach (PageEmbeddedImage img in imgs)
            {
                double wPt = img.Right - img.Left;
                double hPt = img.Top - img.Bottom;
                if (wPt < 64.0 || hPt < 24.0) continue;
                if ((wPt * hPt) / pageArea < 0.012 && wPt < 110.0) continue;

                Rect dip = cmap.IsValid
                    ? cmap.PdfRectToDip(new PdfRect(img.Left, img.Top, img.Right, img.Bottom))
                    : new Rect(
                        img.Left / Math.Max(1.0, sz.WidthPt) * pxW,
                        (sz.HeightPt - img.Top) / Math.Max(1.0, sz.HeightPt) * pxH,
                        wPt / Math.Max(1.0, sz.WidthPt) * pxW,
                        hPt / Math.Max(1.0, sz.HeightPt) * pxH);

                int wordsInside = fullRes.Words.Count(w =>
                {
                    double wx = w.X + w.Width * 0.5;
                    double wy = w.Y + w.Height * 0.5;
                    return wx >= dip.Left - 2.0 && wx <= dip.Right + 2.0 && wy >= dip.Top - 2.0 && wy <= dip.Bottom + 2.0;
                });

                if (wordsInside < 6)
                {
                    double cl = Math.Clamp(img.Left, 0.0, sz.WidthPt);
                    double cr = Math.Clamp(img.Right, 0.0, sz.WidthPt);
                    double cb = Math.Clamp(img.Bottom, 0.0, sz.HeightPt);
                    double ctPt = Math.Clamp(img.Top, 0.0, sz.HeightPt);
                    if (cr - cl >= 48.0 && ctPt - cb >= 20.0)
                        missedRegs.Add(new PdfRect(cl, ctPt, cr, cb));
                }
            }

            if (missedRegs.Count > 0)
            {
                MergeOverlappingRegions(missedRegs);
                OcrPageResult rescue = await RecognizeImageRegionsCoreAsync(pdfEngine, pageIndex, missedRegs, languageTag, dpi, bmp, ct).ConfigureAwait(false);
                if (rescue.Words.Count > 0)
                {
                    var merged = new List<OcrWordBox>(fullRes.Words);
                    foreach (OcrWordBox rw in rescue.Words)
                    {
                        if (!merged.Any(existing => WordBoxOverlapFraction(rw, existing) >= 0.30))
                            merged.Add(rw);
                    }
                    List<OcrWordBox> ordered = SortWordsIntoReadingOrder(merged);
                    return new OcrPageResult(pageIndex, BuildReadingOrderText(ordered), ordered, pxW, pxH);
                }
            }
        }

        return fullRes;
    }

    private static void ComputeRenderSize(PdfPageSize sz, int dpi, double maxSidePx, out int pxW, out int pxH)
    {
        double rawW = sz.WidthPt / 72.0 * dpi;
        double rawH = sz.HeightPt / 72.0 * dpi;
        double maxSide = Math.Max(rawW, rawH);
        if (maxSide > maxSidePx)
        {
            double shrink = maxSidePx / maxSide;
            rawW *= shrink;
            rawH *= shrink;
        }
        pxW = Math.Max(64, (int)Math.Round(rawW));
        pxH = Math.Max(64, (int)Math.Round(rawH));
    }

    /// <summary>
    /// Adaptive local background normalization + gentle ink deepening for OCR accuracy on shaded, yellowed,
    /// low-contrast, or phone-camera scans without breaking thin Hindi matras or punctuation.
    /// </summary>
    internal static (byte[] BgraPixels, int Width, int Height, bool HasMeaningfulInk) PreprocessBitmapForOcr(BitmapSource bmp)
    {
        var bgra = bmp.Format == PixelFormats.Bgra32 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int stride = w * 4;
        byte[] px = new byte[stride * h];
        bgra.CopyPixels(px, stride, 0);
        if (w < 8 || h < 8) return (px, w, h, false);

        // Compute fast luminance + histogram to detect shaded/low-contrast scans vs already crisp digital white scans
        byte[] lum = new byte[w * h];
        int[] hist = new int[256];
        for (int y = 0; y < h; y++)
        {
            int rOff = y * stride;
            int lOff = y * w;
            for (int x = 0; x < w; x++)
            {
                int o = rOff + x * 4;
                lum[lOff + x] = (byte)((px[o + 2] * 77 + px[o + 1] * 150 + px[o] * 29) >> 8);
            }
        }
        bool dithered = MeasureDither(lum, w, h) > DitherThreshold;
        if (dithered) SmoothDither(lum, w, h);
        foreach (byte g in lum) hist[g]++;

        int total = w * h;
        int p05 = 0, p90 = 255, acc = 0;
        int t05 = Math.Max(1, (int)(total * 0.02));
        int t90 = Math.Max(1, (int)(total * 0.90));
        bool got05 = false;
        for (int v = 0; v < 256; v++)
        {
            acc += hist[v];
            if (!got05 && acc >= t05) { p05 = v; got05 = true; }
            if (acc >= t90) { p90 = v; break; }
        }

        int darkCount = 0;
        int darkLimit = Math.Min(190, Math.Max(110, p90 - 30));
        for (int v = 0; v < darkLimit; v++) darkCount += hist[v];
        bool hasInk = darkCount >= Math.Max(18, (int)(total * 0.0004));

        // Catch shaded phone photos pasted onto white digital pages (mid-gray 110..215 >= 3.5% of image)
        int midGrayCount = 0;
        for (int v = 110; v <= 215; v++) midGrayCount += hist[v];
        bool hasShadedRegion = midGrayCount >= (int)(total * 0.035);

        // If background is already bright white (>=248), contrast is strong (p05 <= 40), and no shaded region exists, leave untouched
        if (!dithered && p90 >= 248 && p05 <= 40 && !hasShadedRegion)
            return (px, w, h, hasInk);

        // Compute coarse local background grid using each cell's 75th percentile (immune to both dark text and thin white borders!)
        int cell = Math.Clamp(Math.Min(w, h) / 14, 24, 96);
        int gw = (w + cell - 1) / cell;
        int gh = (h + cell - 1) / cell;
        byte[] bgGrid = new byte[gw * gh];
        int[] cellHist = new int[256];

        for (int gy = 0; gy < gh; gy++)
        {
            int y0 = gy * cell, y1 = Math.Min(h, y0 + cell);
            for (int gx = 0; gx < gw; gx++)
            {
                int x0 = gx * cell, x1 = Math.Min(w, x0 + cell);
                Array.Clear(cellHist);
                int samples = 0;
                for (int y = y0; y < y1; y += 2)
                {
                    int lOff = y * w;
                    for (int x = x0; x < x1; x += 2)
                    {
                        cellHist[lum[lOff + x]]++;
                        samples++;
                    }
                }
                int target = (samples * 3 + 3) / 4;
                int cAcc = 0, p75 = Math.Max(180, p90);
                if (samples > 0)
                {
                    for (int v = 0; v < 256; v++)
                    {
                        cAcc += cellHist[v];
                        if (cAcc >= target) { p75 = v; break; }
                    }
                }
                bgGrid[gy * gw + gx] = (byte)Math.Clamp(p75, 110, 255);
            }
        }

        // Pass 1: Normalize against bilinearly interpolated local background and record post-norm histogram
        int[] normHist = new int[256];
        double invCell = 1.0 / cell;
        for (int y = 0; y < h; y++)
        {
            double fyCoord = (y + 0.5) * invCell - 0.5;
            int gy0 = Math.Clamp((int)Math.Floor(fyCoord), 0, gh - 1);
            int gy1 = Math.Min(gh - 1, gy0 + 1);
            double wy = Math.Clamp(fyCoord - gy0, 0.0, 1.0);
            int row0 = gy0 * gw, row1 = gy1 * gw;

            int lOff = y * w;
            for (int x = 0; x < w; x++)
            {
                double fxCoord = (x + 0.5) * invCell - 0.5;
                int gx0 = Math.Clamp((int)Math.Floor(fxCoord), 0, gw - 1);
                int gx1 = Math.Min(gw - 1, gx0 + 1);
                double wx = Math.Clamp(fxCoord - gx0, 0.0, 1.0);

                double bgTop = bgGrid[row0 + gx0] * (1.0 - wx) + bgGrid[row0 + gx1] * wx;
                double bgBot = bgGrid[row1 + gx0] * (1.0 - wx) + bgGrid[row1 + gx1] * wx;
                double localBg = Math.Max(110.0, bgTop * (1.0 - wy) + bgBot * wy);

                byte norm = (byte)Math.Clamp((int)Math.Round((lum[lOff + x] * 255.0) / localBg), 0, 255);
                lum[lOff + x] = norm;
                normHist[norm]++;
            }
        }

        // Pass 2: Compute darkFloor in normalized space (fixes faded gray photos whose raw p05 is elevated) and apply via 256-entry LUT
        int normP02 = 0, nAcc = 0;
        for (int v = 0; v < 256; v++)
        {
            nAcc += normHist[v];
            if (nAcc >= t05) { normP02 = v; break; }
        }
        int darkFloor = Math.Clamp(normP02 + 24, 52, 132);
        const int whiteCeil = 230;
        int normSpan = Math.Max(40, whiteCeil - darkFloor);
        byte[] lut = new byte[256];
        for (int v = 0; v < 256; v++)
        {
            if (v >= whiteCeil) lut[v] = 255;
            else if (v <= darkFloor) lut[v] = (byte)Math.Max(0, (v * 50) / 100);
            else
            {
                double t = (v - darkFloor) / (double)normSpan;
                lut[v] = (byte)Math.Clamp(Math.Round(Math.Pow(t, 1.22) * 255.0), 0, 255);
            }
        }

        for (int y = 0; y < h; y++)
        {
            int rOff = y * stride;
            int lOff = y * w;
            for (int x = 0; x < w; x++)
            {
                byte outVal = lut[lum[lOff + x]];
                int o = rOff + x * 4;
                px[o] = outVal;
                px[o + 1] = outVal;
                px[o + 2] = outVal;
                px[o + 3] = 255;
            }
        }

        return (px, w, h, hasInk);
    }

    /// <summary>No further orientation is tried once a page has used this much time. A pass that is already running cannot be interrupted.</summary>
    private static readonly TimeSpan RotationRetryBudget = TimeSpan.FromSeconds(30);

    /// <summary>Above this, a page is a black-and-white scan that imitates grey with specks. Corpus pages: dithered 0.22 to 0.26, all others 0.11 or less.</summary>
    internal const double DitherThreshold = 0.17;

    private static byte[] LuminanceOf(byte[] bgra)
    {
        byte[] lum = new byte[bgra.Length / 4];
        for (int i = 0, o = 0; i < lum.Length; i++, o += 4)
            lum[i] = (byte)((bgra[o + 2] * 77 + bgra[o + 1] * 150 + bgra[o] * 29) >> 8);
        return lum;
    }

    /// <summary>Share of neighbouring pixels that jump between dark and light, taking the lower of the two directions so ruled or barcode areas do not count.</summary>
    internal static double MeasureDither(byte[] lum, int w, int h)
    {
        if (w < 2 || h < 2) return 0;
        long across = 0, down = 0;
        for (int y = 0; y < h - 1; y++)
        {
            int o = y * w;
            for (int x = 0; x < w - 1; x++)
            {
                int v = lum[o + x];
                if (Math.Abs(v - lum[o + x + 1]) > 60) across++;
                if (Math.Abs(v - lum[o + x + w]) > 60) down++;
            }
        }
        return Math.Min(across, down) / ((w - 1.0) * (h - 1.0));
    }

    /// <summary>
    /// Turns dither specks back into grey with a small Gaussian blur. Left in, they reach Tesseract as hundreds of thousands
    /// of separate marks, and its layout step then ran for minutes on one page without any way to cancel it.
    /// </summary>
    private static void SmoothDither(byte[] lum, int w, int h)
    {
        double sigma = Math.Clamp(Math.Max(w, h) / 1100.0, 1.5, 3.3);
        int r = (int)Math.Ceiling(sigma * 2.5);
        var k = new float[r * 2 + 1];
        float sum = 0;
        for (int i = -r; i <= r; i++) sum += k[i + r] = (float)Math.Exp(-i * i / (2 * sigma * sigma));
        for (int i = 0; i < k.Length; i++) k[i] /= sum;

        var tmp = new float[lum.Length];
        Parallel.For(0, h, y =>
        {
            int o = y * w;
            for (int x = 0; x < w; x++)
            {
                float v = 0;
                for (int i = -r; i <= r; i++) v += k[i + r] * lum[o + Math.Clamp(x + i, 0, w - 1)];
                tmp[o + x] = v;
            }
        });
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                float v = 0;
                for (int i = -r; i <= r; i++) v += k[i + r] * tmp[Math.Clamp(y + i, 0, h - 1) * w + x];
                lum[y * w + x] = (byte)Math.Clamp(v + 0.5f, 0, 255);
            }
        });
    }

    private static byte[] RotateBgraPixels(byte[] src, int w, int h, int rotDeg, out int outW, out int outH)
    {
        if (rotDeg == 90)
        {
            outW = h; outH = w;
            byte[] dst = new byte[src.Length];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int so = (y * w + x) * 4;
                    int dx = h - 1 - y, dy = x;
                    int dO = (dy * outW + dx) * 4;
                    dst[dO] = src[so]; dst[dO + 1] = src[so + 1]; dst[dO + 2] = src[so + 2]; dst[dO + 3] = src[so + 3];
                }
            return dst;
        }
        if (rotDeg == 270)
        {
            outW = h; outH = w;
            byte[] dst = new byte[src.Length];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int so = (y * w + x) * 4;
                    int dx = y, dy = w - 1 - x;
                    int dO = (dy * outW + dx) * 4;
                    dst[dO] = src[so]; dst[dO + 1] = src[so + 1]; dst[dO + 2] = src[so + 2]; dst[dO + 3] = src[so + 3];
                }
            return dst;
        }
        // 180°
        outW = w; outH = h;
        byte[] dst180 = new byte[src.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int so = (y * w + x) * 4;
                int dO = ((h - 1 - y) * w + (w - 1 - x)) * 4;
                dst180[dO] = src[so]; dst180[dO + 1] = src[so + 1]; dst180[dO + 2] = src[so + 2]; dst180[dO + 3] = src[so + 3];
            }
        return dst180;
    }

    internal static List<OcrWordBox> MapRotatedWordsToUpright(IReadOnlyList<OcrWordBox> words, int origW, int origH, int rotDeg)
    {
        if (rotDeg == 0) return words.ToList();
        var mapped = new List<OcrWordBox>(words.Count);
        foreach (OcrWordBox w in words)
        {
            double x, y, ww, hh;
            if (rotDeg == 90)
            {
                // Forward: dx = origH - 1 - oy, dy = ox  =>  ox = dy, oy = origH - dx
                x = w.Y;
                y = Math.Max(0.0, origH - (w.X + w.Width));
                ww = w.Height;
                hh = w.Width;
            }
            else if (rotDeg == 270)
            {
                // Forward: dx = oy, dy = origW - 1 - ox  =>  ox = origW - dy, oy = dx
                x = Math.Max(0.0, origW - (w.Y + w.Height));
                y = w.X;
                ww = w.Height;
                hh = w.Width;
            }
            else
            {
                x = Math.Max(0.0, origW - (w.X + w.Width));
                y = Math.Max(0.0, origH - (w.Y + w.Height));
                ww = w.Width;
                hh = w.Height;
            }
            mapped.Add(new OcrWordBox(w.Text, x, y, Math.Max(2.0, ww), Math.Max(2.0, hh), rotDeg, w.Confidence));
        }
        return mapped;
    }

    private static int ScoreOcrQuality(IReadOnlyList<OcrWordBox> words)
    {
        int score = 0;
        foreach (OcrWordBox w in words)
        {
            int alnum = 0;
            foreach (char ch in w.Text)
                if (char.IsLetterOrDigit(ch) || (ch is >= '\u0900' and <= '\u097F')) alnum++;
            if (alnum >= 2) score += alnum * 2 + 2;
            else if (alnum == 1) score += 1;
        }
        return score;
    }

    private static async Task<List<OcrWordBox>> RecognizePixelsSingleOrientationAsync(
        byte[] pixels, int pxW, int pxH, string effectiveTag, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        bool isBilingual = effectiveTag.Equals(BilingualTag, StringComparison.OrdinalIgnoreCase);
        bool isHindi = effectiveTag.StartsWith("hi", StringComparison.OrdinalIgnoreCase);

        async Task<List<OcrWordBox>> RunWinRtAsync(string tag)
        {
            using SoftwareBitmap softBmp = SoftwareBitmap.CreateCopyFromBuffer(
                pixels.AsBuffer(), BitmapPixelFormat.Bgra8, pxW, pxH, BitmapAlphaMode.Premultiplied);
            ct.ThrowIfCancellationRequested();
            OcrEngine ocr = CreateEngine(tag);
            OcrResult result = await Task.Run(async () => await ocr.RecognizeAsync(softBmp)).ConfigureAwait(false);
            return ExtractWordBoxes(result);
        }

        // 1. Bilingual mode: run WinRT English (best accuracy on PAN/GSTIN/DIN/Latin IDs) + Tesseract "hin+eng"
        //    (Hindi primary for crisp Devanagari LSTM while still recognizing Latin context) in parallel, then merge.
        if (isBilingual)
        {
            string? tessSpec = HasTesseractModel("hin")
                ? (HasTesseractModel("eng") ? "hin+eng" : "hin")
                : null;
            string? winrtEnTag = FindInstalledTagByPrefix("en");

            if (tessSpec is not null && winrtEnTag is not null)
            {
                Task<List<OcrWordBox>?> enTask = Task.Run(async () =>
                {
                    try { return (List<OcrWordBox>?)await RunWinRtAsync(winrtEnTag).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { AppLogger.Warn("OCR", "Bilingual WinRT English pass failed; using Tesseract result", ex.Message); return null; }
                }, ct);
                Task<List<OcrWordBox>?> hiTask = Task.Run(() => TryRecognizeWithTesseract(pixels, pxW, pxH, tessSpec), ct);
                await Task.WhenAll(enTask, hiTask).ConfigureAwait(false);

                List<OcrWordBox>? enWords = await enTask;
                List<OcrWordBox>? hiWords = await hiTask;
                if (enWords is not null && hiWords is { Count: > 0 })
                    return MergeBilingualOcrWords(enWords, hiWords);
                if (enWords is not null)
                    return enWords;
                if (hiWords is not null)
                    return SortWordsIntoReadingOrder(hiWords);
                throw new InvalidOperationException("Both WinRT OCR and Tesseract failed to recognize this page.");
            }
            if (tessSpec is not null)
            {
                List<OcrWordBox>? tessWords = await Task.Run(() => TryRecognizeWithTesseract(pixels, pxW, pxH, tessSpec), ct).ConfigureAwait(false);
                if (tessWords is not null)
                    return SortWordsIntoReadingOrder(tessWords);
            }
            if (GetInstalledLanguages().Count > 0)
                return await RunWinRtAsync(winrtEnTag ?? string.Empty).ConfigureAwait(false);
        }

        // 2. Explicit Hindi mode -> Tesseract 5.5 LSTM with Hindi primary ("hin+eng")
        if (isHindi)
        {
            string? tessSpec = HasTesseractModel("hin") ? (HasTesseractModel("eng") ? "hin+eng" : "hin") : null;
            if (tessSpec is not null)
            {
                List<OcrWordBox>? tessWords = await Task.Run(() => TryRecognizeWithTesseract(pixels, pxW, pxH, tessSpec, preferPureHindiRescue: true), ct).ConfigureAwait(false);
                if (tessWords is not null)
                    return SortWordsIntoReadingOrder(tessWords);
            }
        }

        // 2b. Explicit dropped-in Tesseract model ("tess:<code>")
        if (effectiveTag.StartsWith("tess:", StringComparison.OrdinalIgnoreCase))
        {
            string modelCode = effectiveTag[5..].Trim();
            if (!string.IsNullOrEmpty(modelCode) && HasTesseractModel(modelCode))
            {
                string spec = HasTesseractModel("eng") && !modelCode.Equals("eng", StringComparison.OrdinalIgnoreCase)
                    ? $"{modelCode}+eng" : modelCode;
                List<OcrWordBox>? modelWords = await Task.Run(() => TryRecognizeWithTesseract(pixels, pxW, pxH, spec), ct).ConfigureAwait(false);
                if (modelWords is not null)
                    return SortWordsIntoReadingOrder(modelWords);
            }
        }

        // 3. Fast Windows WinRT OCR for pure English or other Windows-installed OCR languages
        if (!isHindi && GetInstalledLanguages().Count > 0)
            return await RunWinRtAsync(effectiveTag).ConfigureAwait(false);

        // 3. Last-resort offline Tesseract English fallback if Windows has zero WinRT OCR packs
        if (HasTesseractModel("eng"))
        {
            List<OcrWordBox>? engTess = await Task.Run(() => TryRecognizeWithTesseract(pixels, pxW, pxH, "eng"), ct).ConfigureAwait(false);
            if (engTess is not null)
                return SortWordsIntoReadingOrder(engTess);
        }

        throw new InvalidOperationException("No offline OCR engine available (bundled tessdata and Windows OCR packs were both unavailable).");
    }

    /// <summary>Estimates small scanner tilt (-5° to +5°) via horizontal projection variance so Devanagari shirorekha lines stay level.</summary>
    internal static double EstimateSmallSkewAngleDeg(byte[] bgraPixels, int pxW, int pxH)
    {
        if (pxW < 180 || pxH < 120) return 0.0;
        int ds = Math.Max(1, Math.Max(pxW, pxH) / 400);
        int sw = Math.Max(1, pxW / ds);
        int sh = Math.Max(1, pxH / ds);

        var inkPts = new List<(int X, int Y)>(sw * sh / 12);
        for (int y = 2; y < sh - 2; y++)
        {
            int sy = Math.Min(pxH - 1, y * ds);
            int rowOff = sy * pxW * 4;
            for (int x = 2; x < sw - 2; x++)
            {
                int sx = Math.Min(pxW - 1, x * ds);
                int o = rowOff + sx * 4;
                int g = (bgraPixels[o + 2] * 77 + bgraPixels[o + 1] * 150 + bgraPixels[o] * 29) >> 8;
                if (g < 175) inkPts.Add((x, y));
            }
        }
        if (inkPts.Count < 80) return 0.0;

        double cx = sw * 0.5, cy = sh * 0.5;
        int bins = sh + 40;
        var proj = new int[bins];

        double ScoreAngle(double deg)
        {
            Array.Clear(proj);
            double rad = deg * (Math.PI / 180.0);
            double s = Math.Sin(rad), c = Math.Cos(rad);
            foreach (var (x, y) in inkPts)
            {
                int ry = (int)Math.Round(-(x - cx) * s + (y - cy) * c + cy) + 20;
                if ((uint)ry < (uint)bins) proj[ry]++;
            }
            double sumSq = 0;
            for (int i = 0; i < bins; i++) sumSq += (double)proj[i] * proj[i];
            return sumSq;
        }

        double zeroScore = ScoreAngle(0.0);
        double bestDeg = 0.0, bestScore = zeroScore;
        for (double a = -5.0; a <= 5.01; a += 0.5)
        {
            if (Math.Abs(a) < 0.1) continue;
            double sc = ScoreAngle(a);
            if (sc > bestScore) { bestScore = sc; bestDeg = a; }
        }
        if (Math.Abs(bestDeg) < 0.45 || bestScore < zeroScore * 1.12)
            return 0.0;

        double refined = bestDeg;
        for (double a = bestDeg - 0.4; a <= bestDeg + 0.41; a += 0.2)
        {
            double sc = ScoreAngle(a);
            if (sc > bestScore) { bestScore = sc; refined = a; }
        }
        return Math.Abs(refined) >= 0.45 ? refined : 0.0;
    }

    internal static byte[] RotateBgraBySmallAngle(byte[] src, int w, int h, double angleDeg)
    {
        var dst = new byte[src.Length];
        Array.Fill(dst, (byte)255);
        double rad = angleDeg * (Math.PI / 180.0);
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        double cx = w * 0.5, cy = h * 0.5;

        for (int y = 0; y < h; y++)
        {
            double dy = y - cy;
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
            {
                double dx = x - cx;
                // Inverse map from destination (deskewed by -angleDeg CCW) back to source pixel (rotated +angleDeg CW in Y-down image coords)
                double sx = dx * cos - dy * sin + cx;
                double sy = dx * sin + dy * cos + cy;
                int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
                if (x0 < 0 || y0 < 0 || x0 + 1 >= w || y0 + 1 >= h) continue;

                double fx = sx - x0, fy = sy - y0;
                int o00 = (y0 * w + x0) * 4;
                int o10 = o00 + 4;
                int o01 = o00 + w * 4;
                int o11 = o01 + 4;
                int doff = dstRow + x * 4;
                for (int ch = 0; ch < 3; ch++)
                {
                    double top = src[o00 + ch] * (1.0 - fx) + src[o10 + ch] * fx;
                    double bot = src[o01 + ch] * (1.0 - fx) + src[o11 + ch] * fx;
                    dst[doff + ch] = (byte)Math.Clamp(Math.Round(top * (1.0 - fy) + bot * fy), 0, 255);
                }
                dst[doff + 3] = 255;
            }
        }
        return dst;
    }

    internal static List<OcrWordBox> MapDeskewedWordsToOriginal(IReadOnlyList<OcrWordBox> words, int w, int h, double appliedDeskewDeg)
    {
        if (Math.Abs(appliedDeskewDeg) < 0.05) return words.ToList();
        double rad = appliedDeskewDeg * (Math.PI / 180.0);
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        double cx = w * 0.5, cy = h * 0.5;
        var mapped = new List<OcrWordBox>(words.Count);
        foreach (OcrWordBox b in words)
        {
            double mx = b.X + b.Width * 0.5 - cx;
            double my = b.Y + b.Height * 0.5 - cy;
            // Map deskewed word center back to original tilted image coordinates (matching RotateBgraBySmallAngle inverse map)
            double ox = mx * cos - my * sin + cx;
            double oy = mx * sin + my * cos + cy;
            double nx = Math.Clamp(ox - b.Width * 0.5, 0, Math.Max(0, w - b.Width));
            double ny = Math.Clamp(oy - b.Height * 0.5, 0, Math.Max(0, h - b.Height));
            mapped.Add(new OcrWordBox(b.Text, nx, ny, b.Width, b.Height));
        }
        return mapped;
    }

    public static async Task<OcrPageResult> RecognizeBitmapAsync(
        BitmapSource bmp,
        int pageIndex = 0,
        string? languageTag = null,
        CancellationToken ct = default)
    {
        string effectiveTag = string.IsNullOrWhiteSpace(languageTag) ? DefaultLanguageTag : languageTag;
        if (UsesPpOcr(effectiveTag, out string? ppModel) && bmp.PixelWidth >= 8 && bmp.PixelHeight >= 8)
        {
            if (!bmp.IsFrozen) { bmp = bmp.Clone(); bmp.Freeze(); }
            BitmapSource page = bmp;
            try
            {
                OcrPageResult? read = await Task.Run(() => RecognizeWithPpOcr(page, pageIndex, ppModel, ct), ct).ConfigureAwait(false);
                if (read is not null) return read;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLogger.Error("OCR", $"Page {pageIndex + 1}: the PP-OCR engine failed, using the older engines", ex);
            }
        }

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        (byte[] pixels, int pxW, int pxH, bool hasInk) = PreprocessBitmapForOcr(bmp);
        if (pxW < 8 || pxH < 8)
            return new OcrPageResult(pageIndex, string.Empty, [], pxW, pxH);

        // Extract raw BGRA once to diagnose extreme colored/inverted/low-contrast conditions without slowing clean pages
        var rawBgraSrc = bmp.Format == PixelFormats.Bgra32 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        byte[] rawBgra = new byte[pxW * pxH * 4];
        rawBgraSrc.CopyPixels(rawBgra, pxW * 4, 0);
        ExtremeScanDiagnostics extDiag = AnalyzeExtremeScanCondition(rawBgra, pxW, pxH);

        // Auto-deskew small scanner tilts (-5° to +5°) before OCR so Devanagari top bars stay horizontal
        double skewDeg = hasInk ? EstimateSmallSkewAngleDeg(pixels, pxW, pxH) : 0.0;
        byte[] workPixels = Math.Abs(skewDeg) >= 0.45 ? RotateBgraBySmallAngle(pixels, pxW, pxH, skewDeg) : pixels;

        List<OcrWordBox> bestWords = await RecognizePixelsSingleOrientationAsync(workPixels, pxW, pxH, effectiveTag, ct).ConfigureAwait(false);
        int bestScore = ScoreOcrQuality(bestWords);
        int bestRot = 0;

        // A dithered scan holds no colour, and these passes read the raw bitmap, where its specks would be taken for ink again.
        bool dithered = MeasureDither(LuminanceOf(rawBgra), pxW, pxH) > DitherThreshold;

        // Phase B1 Extreme OCR Rescue: fast cropped inverted-banner strip + color-agnostic pass only when chromatic/low-yield
        if (!dithered && (extDiag.IsExtreme || (bestScore < 32 && extDiag.MaxChromaDelta >= 28.0)))
        {
            byte[] alignedRaw = Math.Abs(skewDeg) >= 0.45 ? RotateBgraBySmallAngle(rawBgra, pxW, pxH, skewDeg) : rawBgra;

            if (extDiag.HasInvertedRegions)
            {
                ct.ThrowIfCancellationRequested();
                CroppedRescueStrip? strip = BuildInvertedBannerRescueBgra(alignedRaw, pxW, pxH);
                if (strip is CroppedRescueStrip s)
                {
                    List<OcrWordBox> rawInvWords = await RecognizePixelsSingleOrientationAsync(s.Pixels, s.Width, s.Height, effectiveTag, ct).ConfigureAwait(false);
                    if (rawInvWords.Count > 0)
                    {
                        var offsetInv = rawInvWords.Select(w => w with { X = w.X + s.OffsetX, Y = w.Y + s.OffsetY }).ToList();
                        bestWords = MergeRecoveredWordBoxes(bestWords, offsetInv);
                        bestScore = ScoreOcrQuality(bestWords);
                    }
                }
            }

            // Skip expensive full-page color-agnostic pass when only inverted dark headers triggered and standard OCR already succeeded
            bool needColorAgnostic = extDiag.HasChromaticBackgroundOrInk
                || (extDiag.HasSevereLowContrast && extDiag.MaxChromaDelta >= 45.0 && !extDiag.HasInvertedRegions)
                || (bestScore < 32 && extDiag.MaxChromaDelta >= 28.0);
            if (needColorAgnostic)
            {
                ct.ThrowIfCancellationRequested();
                (byte[] colorAgnosticPx, bool hasColorInk) = BuildColorAgnosticInkMap(alignedRaw, pxW, pxH);
                if (hasColorInk)
                {
                    List<OcrWordBox> extWords = await RecognizePixelsSingleOrientationAsync(colorAgnosticPx, pxW, pxH, effectiveTag, ct).ConfigureAwait(false);
                    if (extWords.Count > 0)
                    {
                        bestWords = MergeRecoveredWordBoxes(bestWords, extWords);
                        bestScore = ScoreOcrQuality(bestWords);
                        if (!hasInk) { pixels = colorAgnosticPx; hasInk = true; }
                    }
                }
            }
        }

        // If a non-blank scan returned very little recognizable text upright, auto-test 90°/270°/180° rotated scans!
        if (hasInk && bestScore < 28)
        {
            foreach (int rot in new[] { 90, 270, 180 })
            {
                ct.ThrowIfCancellationRequested();
                if (elapsed.Elapsed > RotationRetryBudget)
                {
                    AppLogger.Warn("OCR", $"Page {pageIndex + 1}: stopped trying other orientations after {elapsed.Elapsed.TotalSeconds:F0} s");
                    break;
                }
                byte[] rotPx = RotateBgraPixels(pixels, pxW, pxH, rot, out int rw, out int rh);
                List<OcrWordBox> cand = await RecognizePixelsSingleOrientationAsync(rotPx, rw, rh, effectiveTag, ct).ConfigureAwait(false);
                int candScore = ScoreOcrQuality(cand);
                if (candScore > bestScore + 10)
                {
                    bestScore = candScore;
                    bestWords = cand;
                    bestRot = rot;
                    skewDeg = 0.0;
                    if (candScore >= 120) break;
                }
            }
        }

        List<OcrWordBox> uprightWords = bestRot != 0
            ? SortWordsIntoReadingOrder(MapRotatedWordsToUpright(bestWords, pxW, pxH, bestRot))
            : (Math.Abs(skewDeg) >= 0.45
                ? SortWordsIntoReadingOrder(MapDeskewedWordsToOriginal(bestWords, pxW, pxH, skewDeg))
                : bestWords);

        // Phase B1 Strict Word-Level Bounding-Box Isolation (splits glued label:value boxes, ink-trims & de-bleeds overlaps)
        List<OcrWordBox> finalWords = OcrNumberJoiner.Join(RefineAndIsolateWordBoxes(uprightWords, pixels, pxW, pxH));
        return new OcrPageResult(pageIndex, BuildReadingOrderText(finalWords), finalWords, pxW, pxH);
    }

    /// <summary>
    /// Reads a page with the PP-OCR engine. <paramref name="model"/> null chooses English or Hindi for each line. A page that lies
    /// on its side or upside down is turned first. Returns null when nothing was found, so that the caller can try the older engines.
    /// </summary>
    private static OcrPageResult? RecognizeWithPpOcr(BitmapSource bmp, int pageIndex, string? model, CancellationToken ct)
    {
        int w = bmp.PixelWidth, h = bmp.PixelHeight;
        BitmapSource src = bmp.Format == PixelFormats.Bgra32 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        byte[] bgra = new byte[w * h * 4];
        src.CopyPixels(bgra, w * 4, 0);

        byte[] grey = LuminanceOf(bgra);
        if (MeasureDither(grey, w, h) > DitherThreshold)
        {
            SmoothDither(grey, w, h);
            for (int i = 0; i < grey.Length; i++) bgra[i * 4] = bgra[i * 4 + 1] = bgra[i * 4 + 2] = grey[i];
        }

        static double Quality(List<PpOcrLine> l) => l.Sum(x => x.Score * x.Text.Length);
        int turn = 0;
        List<PpOcrLine> lines = PpOcrEngine.Read(bgra, w, h, model, 0, out bool sideways, ct);
        int letters = lines.Sum(l => l.Text.Length);
        if (sideways)
        {
            // Left or right: a few lines tell. Upside-down lines give short nonsense with a low score.
            byte[] right = RotateBgraPixels(bgra, w, h, 90, out int tw, out int th), left = RotateBgraPixels(bgra, w, h, 270, out _, out _);
            bool isRight = Quality(PpOcrEngine.Read(right, tw, th, model, 8, out _, ct)) >= Quality(PpOcrEngine.Read(left, tw, th, model, 8, out _, ct));
            turn = isRight ? 90 : 270;
            lines = PpOcrEngine.Read(isRight ? right : left, tw, th, model, ct);
        }
        else if (letters > 0 && Quality(lines) / letters < 0.85)
        {
            byte[] turned = RotateBgraPixels(bgra, w, h, 180, out int tw, out int th);
            if (Quality(PpOcrEngine.Read(turned, tw, th, model, 8, out _, ct)) > Quality([.. lines.OrderByDescending(l => l.Text.Length).Take(8)]))
            {
                List<PpOcrLine> other = PpOcrEngine.Read(turned, tw, th, model, ct);
                if (Quality(other) > Quality(lines)) (lines, turn) = (other, 180);
            }
        }
        if (lines.Count == 0) return null;

        List<List<PpOcrLine>> rows = PpOcrEngine.Rows(lines);
        string text = string.Join('\n', rows.Select(r => string.Join(' ', r.Select(l => l.Text.Trim()))));
        List<OcrWordBox> words = [.. rows.SelectMany(r => r).SelectMany(l => l.Words)];

        // Same finishing steps as for the older engines, word by word so that the reading order of tilted pages survives:
        // "PAN:ABCPK1234F" becomes two boxes, and each box is fitted to its ink.
        byte[] ink = PreprocessBitmapForOcr(bmp).BgraPixels;
        int iw = w, ih = h;
        if (turn != 0) ink = RotateBgraPixels(ink, w, h, turn, out iw, out ih);
        var finished = new List<OcrWordBox>(words.Count + 8);
        foreach (OcrWordBox word in words) SplitGluedWordBoxInto(word, ink, iw, ih, true, finished);
        finished = [.. finished.Select(b => TrimWordBoxToInk(b, ink, iw, ih))];
        return new OcrPageResult(pageIndex, text, turn == 0 ? finished : MapRotatedWordsToUpright(finished, w, h, turn), w, h);
    }

    /// <summary>The PP-OCR engine serves every language choice the app offers; other Windows languages keep the Windows engine.</summary>
    private static bool UsesPpOcr(string tag, out string? model)
    {
        model = tag.StartsWith("en", StringComparison.OrdinalIgnoreCase) || tag.Equals("ppocr:latin", StringComparison.OrdinalIgnoreCase) ? PpOcrEngine.LatinModel
            : tag.Equals("ppocr:deva", StringComparison.OrdinalIgnoreCase) ? PpOcrEngine.DevanagariModel : null;
        return UsePpOcr && PpOcrEngine.IsAvailable
            && (tag.StartsWith("ppocr:", StringComparison.OrdinalIgnoreCase) || tag.StartsWith("en", StringComparison.OrdinalIgnoreCase)
                || tag.StartsWith("hi", StringComparison.OrdinalIgnoreCase) || tag.Equals(BilingualTag, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Off only to test or measure the older engines.</summary>
    internal static bool UsePpOcr { get; set; } = true;

    private static List<OcrWordBox> ExtractWordBoxes(OcrResult result)
    {
        var words = new List<OcrWordBox>();
        foreach (OcrLine line in result.Lines)
        {
            foreach (OcrWord w in line.Words)
            {
                var r = w.BoundingRect;
                if (!string.IsNullOrWhiteSpace(w.Text) && r.Width > 0 && r.Height > 0)
                    words.Add(new OcrWordBox(w.Text, r.X, r.Y, r.Width, r.Height));
            }
        }
        return words;
    }

    /// <summary>Script-gate thresholds for treating a page as Hindi in bilingual OCR (see MergeBilingualOcrWords).</summary>
    internal const int MinDevanagariLettersPerWord = 3;
    internal const int MinDevanagariWordsForHindiPage = 2;
    internal const int MinDevanagariSharePercent = 15;

    /// <summary>Merges English + Hindi OCR word boxes by spatial overlap, keeping Devanagari words from Hindi and clean Latin/IDs from English.</summary>
    internal static List<OcrWordBox> MergeBilingualOcrWords(IReadOnlyList<OcrWordBox> enWords, IReadOnlyList<OcrWordBox> hiWords)
    {
        // Require genuine Devanagari letters/digits >= Latin alnum (ignore danda U+0964/U+0965 so '1'->'।' never overrides a PAN)
        static bool HasDevanagari(string s)
        {
            int dev = 0, latin = 0;
            foreach (char ch in s)
            {
                if (ch is (>= '\u0900' and <= '\u0963') or (>= '\u0966' and <= '\u097F')) dev++;
                else if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')) latin++;
            }
            return dev > 0 && dev >= latin;
        }

        static bool IsNoisyLatinToken(string s)
        {
            int alnum = 0, punct = 0;
            foreach (char ch in s)
            {
                if (char.IsLetterOrDigit(ch)) alnum++;
                else if (!char.IsWhiteSpace(ch)) punct++;
            }
            return alnum <= 2 && punct >= alnum;
        }

        static double OverlapFraction(OcrWordBox a, OcrWordBox b)
        {
            double x1 = Math.Max(a.X, b.X);
            double y1 = Math.Max(a.Y, b.Y);
            double x2 = Math.Min(a.X + a.Width, b.X + b.Width);
            double y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
            if (x2 <= x1 || y2 <= y1) return 0.0;
            double inter = (x2 - x1) * (y2 - y1);
            double minArea = Math.Max(1.0, Math.Min(a.Width * a.Height, b.Width * b.Height));
            return inter / minArea;
        }

        var merged = new List<OcrWordBox>();
        int devCount = 0;

        // PAGE-LEVEL SCRIPT GATE: the Hindi+English Tesseract pass runs on every page in bilingual mode and
        // hallucinates Devanagari glyphs from noise/ruling lines on English pages (corrupting search, copy & export).
        // Only trust Devanagari when the page is genuinely Hindi: enough substantial words AND a meaningful share of the page.
        static int DevanagariLetterCount(string s)
        {
            int n = 0;
            foreach (char ch in s) if (ch is (>= '\u0900' and <= '\u0963') && ch != '\u093C') n++;
            return n;
        }
        int substantialDev = 0, hiTokens = 0;
        foreach (OcrWordBox hw in hiWords)
        {
            if (string.IsNullOrWhiteSpace(hw.Text)) continue;
            hiTokens++;
            if (HasDevanagari(hw.Text) && DevanagariLetterCount(hw.Text) >= MinDevanagariLettersPerWord) substantialDev++;
        }
        bool pageIsHindi = substantialDev >= MinDevanagariWordsForHindiPage
            && substantialDev * 100 >= hiTokens * MinDevanagariSharePercent;
        if (!pageIsHindi)
            return SortWordsIntoReadingOrder(enWords.ToList());

        foreach (OcrWordBox hw in hiWords)
        {
            if (HasDevanagari(hw.Text))
            {
                devCount++;
                merged.Add(hw);
            }
        }

        // On Hindi-dominant pages (>=40% Devanagari), reject short noisy WinRT Latin hallucinations (e.g. 'I', 'tt', 'l.')
        // while keeping digits, PAN/GSTIN/DIN codes, and genuine English words intact.
        bool hindiDominant = devCount >= 4 && devCount * 10 >= Math.Max(1, hiWords.Count) * 4;
        static bool IsLikelyWinRtHindiHallucination(string s)
        {
            int letters = 0, digits = 0, punct = 0;
            foreach (char ch in s)
            {
                if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) letters++;
                else if (ch is >= '0' and <= '9') digits++;
                else if (!char.IsWhiteSpace(ch)) punct++;
            }
            if (digits > 0) return false;
            return (letters <= 2 && punct > 0) || (letters <= 2 && s.Length <= 3);
        }

        foreach (OcrWordBox ew in enWords)
        {
            if (hindiDominant && IsLikelyWinRtHindiHallucination(ew.Text))
                continue;
            double minOv = IsNoisyLatinToken(ew.Text) ? 0.20 : 0.36;
            bool coveredByHindi = merged.Any(hw => OverlapFraction(ew, hw) >= minOv);
            if (!coveredByHindi)
                merged.Add(ew);
        }

        foreach (OcrWordBox hw in hiWords)
        {
            if (HasDevanagari(hw.Text)) continue;
            bool alreadyPresent = merged.Any(m => OverlapFraction(hw, m) >= 0.35);
            if (!alreadyPresent)
                merged.Add(hw);
        }

        return SortWordsIntoReadingOrder(merged);
    }

    private static List<OcrWordBox> SortWordsIntoReadingOrder(List<OcrWordBox> words)
    {
        if (words.Count <= 1) return words;
        words.Sort((a, b) => a.Y.CompareTo(b.Y));
        var lines = new List<List<OcrWordBox>>();
        foreach (OcrWordBox w in words)
        {
            double midY = w.Y + w.Height * 0.5;
            List<OcrWordBox>? target = null;
            for (int li = lines.Count - 1; li >= Math.Max(0, lines.Count - 4); li--)
            {
                OcrWordBox anchor = lines[li][0];
                double aMid = anchor.Y + anchor.Height * 0.5;
                double tol = Math.Max(6.0, Math.Min(anchor.Height, w.Height) * 0.60);
                if (Math.Abs(midY - aMid) <= tol) { target = lines[li]; break; }
            }
            if (target is null) lines.Add([w]);
            else target.Add(w);
        }

        var ordered = new List<OcrWordBox>(words.Count);
        foreach (var line in lines)
        {
            line.Sort((a, b) => a.X.CompareTo(b.X));
            ordered.AddRange(line);
        }
        return ordered;
    }

    internal static string BuildReadingOrderText(IReadOnlyList<OcrWordBox> orderedWords)
    {
        if (orderedWords.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        for (int i = 0; i < orderedWords.Count; i++)
        {
            OcrWordBox w = orderedWords[i];
            if (i > 0)
            {
                OcrWordBox prev = orderedWords[i - 1];
                bool newLine = w.Y > prev.Y + Math.Max(5.0, prev.Height * 0.6) || w.X + 4.0 < prev.X;
                sb.Append(newLine ? '\n' : ' ');
            }
            sb.Append(w.Text);
        }
        return sb.ToString();
    }

    /// <summary>Extracts OCR text from selected pages (or all pages) cleanly.</summary>
    public static async Task<string> ExtractOcrTextAsync(
        byte[] pdfBytes,
        string? password,
        IReadOnlyList<int> pageIndices,
        string? languageTag,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await Threads.OffTheWindow();
        if (pdfBytes is null || pdfBytes.Length == 0 || pageIndices.Count == 0) return string.Empty;
        var sw = Stopwatch.StartNew();
        var sb = new StringBuilder();
        using var engine = PdfEngine.OpenBytes(pdfBytes, "ocr.pdf", "ocr.pdf", password);

        for (int idx = 0; idx < pageIndices.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            int p = pageIndices[idx];
            if (p < 0 || p >= engine.PageCount) continue;

            progress?.Report($"OCR page {p + 1} ({idx + 1}/{pageIndices.Count})...");
            OcrPageResult res = await RecognizePageAsync(engine, p, languageTag, dpi: 300, ct).ConfigureAwait(false);

            if (sb.Length > 0) sb.AppendLine().AppendLine();
            sb.AppendLine($"--- Page {p + 1} ---");
            sb.Append(res.FullText);
        }

        AppLogger.Action("OCR", $"Extracted OCR text for {pageIndices.Count} page(s) in {sw.ElapsedMilliseconds}ms");
        return sb.ToString();
    }

    /// <summary>
    /// Embeds an invisible searchable PDFium text layer onto scanned pages AND untexted embedded scanned images
    /// on hybrid pages (e.g., assessment orders with pasted scanned exhibits), preserving 100% of original pixels.
    /// </summary>
    public static async Task<(byte[] PdfBytes, int PagesOcred)> MakeSearchablePdfAsync(
        byte[] pdfBytes,
        string? password,
        IReadOnlyList<int> pageIndices,
        bool skipPagesWithExistingText,
        string? languageTag,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        ICollection<OcrDoubt>? doubts = null)
    {
        await Threads.OffTheWindow();
        if (pdfBytes is null || pdfBytes.Length == 0 || pageIndices.Count == 0) return (pdfBytes ?? [], 0);
        var sw = Stopwatch.StartNew();
        var ocrResults = new List<OcrPageResult>();
        var coordMaps = new Dictionary<int, PageCoordMap>();
        var replaceInvisiblePages = new HashSet<int>();
        string effectiveTag = string.IsNullOrWhiteSpace(languageTag) ? DefaultLanguageTag : languageTag;

        using (var engine = PdfEngine.OpenBytes(pdfBytes, "ocr_src.pdf", "ocr_src.pdf", password))
        {
            List<int> uniquePages = pageIndices.Where(p => p >= 0 && p < engine.PageCount).Distinct().ToList();
            for (int idx = 0; idx < uniquePages.Count; idx++)
            {
                ct.ThrowIfCancellationRequested();
                int p = uniquePages[idx];

                int existingChars = engine.GetPageCharCount(p);
                if (skipPagesWithExistingText && existingChars >= 20)
                {
                    bool onlyInvisible = engine.HasOnlyInvisibleText(p);
                    string existingText = engine.GetPageText(p);
                    TextQualityReport tq = TextQualitySanitizer.EvaluateTextQuality(existingText);
                    bool replaceStaleOcr = onlyInvisible && (
                        tq.NeedsOcrFallback ||
                        (effectiveTag.StartsWith("hi", StringComparison.OrdinalIgnoreCase) && !existingText.Any(ch => ch is >= '\u0900' and <= '\u097F')));
                    bool rescueBrokenVisibleFont = !onlyInvisible && tq.NeedsOcrFallback;

                    if (!replaceStaleOcr && !rescueBrokenVisibleFont)
                    {
                        // Check for hybrid pages (digital text + pasted scanned image without text layer!)
                        List<PdfRect> untextedImgs = FindUntextedImageRegions(engine, p);
                        if (untextedImgs.Count == 0)
                        {
                            progress?.Report($"Page {p + 1}: already searchable (skipped)");
                            continue;
                        }

                        progress?.Report($"OCR {Words.N(untextedImgs.Count, "embedded scan")} on hybrid page {p + 1}...");
                        OcrPageResult hybridRes = await RecognizeImageRegionsAsync(engine, p, untextedImgs, languageTag, dpi: 300, ct).ConfigureAwait(false);
                        if (hybridRes.Words.Count > 0)
                            ocrResults.Add(hybridRes);
                        continue;
                    }

                    progress?.Report($"Replacing stale invisible OCR layer on page {p + 1} ({idx + 1}/{uniquePages.Count})...");
                }
                else
                {
                    progress?.Report($"Running offline OCR on page {p + 1} ({idx + 1}/{uniquePages.Count})...");
                }

                OcrPageResult res = await RecognizePageAsync(engine, p, languageTag, dpi: 300, ct).ConfigureAwait(false);
                if (existingChars > 0) res = WithoutVisibleText(engine, res);
                if (res.Words.Count > 0)
                {
                    ocrResults.Add(res);
                    // Only strip existing 3 Tr objects if the page actually has an invisible-only OCR layer;
                    // never dirty/rewrite visible digital vector pages (such as IRS Form 1042-S tables).
                    if (existingChars > 0 && engine.HasOnlyInvisibleText(p))
                        replaceInvisiblePages.Add(p);
                }
            }
            // Compute exact device->PDF coordinate maps + lightweight pre-OCR visual baselines while engine is open
            foreach (OcrPageResult ocrPage in ocrResults)
                coordMaps[ocrPage.PageIndex] = engine.GetPageCoordMap(ocrPage.PageIndex, ocrPage.ImageWidth, ocrPage.ImageHeight, 0);

            if (ocrResults.Count == 0)
                return (pdfBytes, 0);
            if (doubts is not null)
                foreach (OcrPageResult ocrPage in ocrResults)
                    foreach (OcrDoubt d in OcrNumberCheck.WithPictures(OcrNumberCheck.Check(ocrPage), engine, ocrPage, coordMaps[ocrPage.PageIndex])) doubts.Add(d);

            var baselineFrames = CaptureOcrVisualBaselines(engine, ocrResults);

            progress?.Report($"Embedding searchable text layer on {Words.N(ocrResults.Count, "page")}...");
            byte[] updated = await Task.Run(() =>
                EmbedInvisibleTextLayerSafe(pdfBytes, password, ocrResults, coordMaps, replaceInvisiblePages, baselineFrames), ct).ConfigureAwait(false);
            AppLogger.Action("OCR", $"Embedded invisible OCR text on {ocrResults.Count} page(s) in {sw.ElapsedMilliseconds}ms");
            return (updated, ocrResults.Count);
        }
    }

    /// <summary>
    /// Leaves out words that the page already shows as real text; a hidden copy on top would double every search hit and every copied word.
    /// Real text that is unreadable (a broken font) does not count.
    /// </summary>
    private static OcrPageResult WithoutVisibleText(PdfEngine engine, OcrPageResult res)
    {
        if (engine.HasOnlyInvisibleText(res.PageIndex) || TextQualitySanitizer.EvaluateTextQuality(engine.GetPageText(res.PageIndex)).NeedsOcrFallback) return res;
        PageCoordMap map = engine.GetPageCoordMap(res.PageIndex, res.ImageWidth, res.ImageHeight, 0);
        if (!map.IsValid) return res;
        var letters = engine.GetTextLayout(res.PageIndex).Chars.Where(c => c.HasBox).Select(c => map.PdfToDip((c.Left + c.Right) / 2, (c.Bottom + c.Top) / 2)).ToList();
        // Two letters may touch by chance; half of the word's letters do not.
        List<OcrWordBox> left = res.Words.FindAll(w => letters.Count(p => p.X >= w.X && p.X <= w.X + w.Width && p.Y >= w.Y && p.Y <= w.Y + w.Height) * 2 < Math.Max(1, w.Text.Length));
        return res with { Words = left };
    }

    private sealed record OcrVisualBaseline(int PageIndex, int Width, int Height, byte[] BgraPixels, int DarkPixelCount);

    private static List<OcrVisualBaseline> CaptureOcrVisualBaselines(PdfEngine engine, List<OcrPageResult> ocrPages)
    {
        var baselines = new List<OcrVisualBaseline>(ocrPages.Count);
        foreach (OcrPageResult op in ocrPages)
        {
            if (op.PageIndex < 0 || op.PageIndex >= engine.PageCount) continue;
            PdfPageSize sz = engine.PageSizes[op.PageIndex];
            ComputeRenderSize(sz, dpi: 96, maxSidePx: 640, out int w, out int h);
            BitmapSource bmp = engine.RenderPage(op.PageIndex, w, h, rotationSteps: 0, dpi: 96, forPrint: true, lcdText: false);
            byte[] px = ExtractBgraPixels(bmp, out int bw, out int bh);
            int dark = CountDarkPixels(px, bw, bh);
            baselines.Add(new OcrVisualBaseline(op.PageIndex, bw, bh, px, dark));
        }
        return baselines;
    }

    private static byte[] ExtractBgraPixels(BitmapSource bmp, out int w, out int h)
    {
        var bgra = bmp.Format == PixelFormats.Bgra32 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        w = bgra.PixelWidth;
        h = bgra.PixelHeight;
        byte[] px = new byte[w * h * 4];
        bgra.CopyPixels(px, w * 4, 0);
        return px;
    }

    private static int CountDarkPixels(byte[] px, int w, int h)
    {
        int dark = 0;
        int total = w * h;
        for (int i = 0; i < total; i++)
        {
            int o = i * 4;
            int lum = (px[o + 2] * 77 + px[o + 1] * 150 + px[o] * 29) >> 8;
            if (lum < 210) dark++;
        }
        return dark;
    }

    private static bool VerifyOcrVisualIntegrity(byte[] candidatePdf, string? password, List<OcrVisualBaseline> baselines, out string reason)
    {
        reason = string.Empty;
        if (baselines.Count == 0) return true;
        try
        {
            using var checkEng = PdfEngine.OpenBytes(candidatePdf, "ocr_verify.pdf", "ocr_verify.pdf", password);
            foreach (OcrVisualBaseline b in baselines)
            {
                if (b.PageIndex < 0 || b.PageIndex >= checkEng.PageCount)
                {
                    reason = $"Page {b.PageIndex + 1} missing after OCR save.";
                    return false;
                }
                BitmapSource afterBmp = checkEng.RenderPage(b.PageIndex, b.Width, b.Height, rotationSteps: 0, dpi: 96, forPrint: true, lcdText: false);
                byte[] afterPx = ExtractBgraPixels(afterBmp, out int aw, out int ah);
                if (aw != b.Width || ah != b.Height)
                {
                    reason = $"Page {b.PageIndex + 1} dimensions changed after OCR.";
                    return false;
                }

                int total = aw * ah;
                int lostDark = 0;
                int changed = 0;
                for (int i = 0; i < total; i++)
                {
                    int o = i * 4;
                    int dB = Math.Abs(b.BgraPixels[o] - afterPx[o]);
                    int dG = Math.Abs(b.BgraPixels[o + 1] - afterPx[o + 1]);
                    int dR = Math.Abs(b.BgraPixels[o + 2] - afterPx[o + 2]);
                    if (dB > 28 || dG > 28 || dR > 28)
                    {
                        changed++;
                        int lumBefore = (b.BgraPixels[o + 2] * 77 + b.BgraPixels[o + 1] * 150 + b.BgraPixels[o] * 29) >> 8;
                        int lumAfter = (afterPx[o + 2] * 77 + afterPx[o + 1] * 150 + afterPx[o] * 29) >> 8;
                        if (lumBefore < 210 && lumAfter > 235) lostDark++;
                    }
                }

                double changedFrac = (double)changed / Math.Max(1, total);
                double lostInkFrac = b.DarkPixelCount >= 80 ? (double)lostDark / b.DarkPixelCount : 0.0;
                if (lostInkFrac > 0.015 || changedFrac > 0.020)
                {
                    reason = $"Page {b.PageIndex + 1} visual integrity check failed (lostInk={lostInkFrac:P1}, changedPx={changedFrac:P1}).";
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            reason = $"Post-OCR verification open failed: {ex.Message}";
            return false;
        }
    }

    internal static bool IsWinAnsiEncodable(string text)
    {
        foreach (char c in text)
        {
            if (c is >= ' ' and <= '~') continue;
            if (c is '\u00A0' or '\u2013' or '\u2014' or '\u2018' or '\u2019' or '\u201C' or '\u201D'
                or '\u2022' or '\u2026' or '\u00A7' or '\u00B0' or '\u00A9' or '\u00AE' or '\u2122'
                or '\u00D7' or '\u00F7' or '\u00B1' or '\u20B9' or '\u00A3' or '\u20AC')
                continue;
            return false;
        }
        return true;
    }

    private static string EncodePdfLiteralAscii(string text)
    {
        var sb = new StringBuilder(text.Length + 12);
        sb.Append('(');
        foreach (char c in text)
        {
            string? multi = c switch
            {
                '\u2026' => "...",
                '\u00A9' => "(c)",
                '\u00AE' => "(R)",
                '\u2122' => "TM",
                '\u00B1' => "+/-",
                '\u20B9' => "Rs.",
                '\u00A3' => "GBP",
                '\u20AC' => "EUR",
                _ => null
            };
            if (multi is not null)
            {
                foreach (char mc in multi)
                {
                    if (mc is '(' or ')' or '\\') sb.Append('\\');
                    sb.Append(mc);
                }
                continue;
            }
            char mapped = c switch
            {
                '\u2013' or '\u2014' or '\u2022' => '-',
                '\u2018' or '\u2019' => '\'',
                '\u201C' or '\u201D' => '"',
                '\u00A0' => ' ',
                '\u00A7' => 'S',
                '\u00B0' => ' ',
                '\u00D7' => 'x',
                '\u00F7' => '/',
                _ => c
            };
            if (mapped < 32 || mapped > 126) continue;
            if (mapped is '(' or ')' or '\\') sb.Append('\\');
            sb.Append(mapped);
        }
        sb.Append(')');
        return sb.ToString();
    }

    /// <summary>
    /// Non-destructively appends an isolated Q / q BT 3 Tr ... ET Q invisible text stream via PDFsharp,
    /// leaving 100% of original page /Contents streams, Form XObjects, tables, paths &amp; AcroForms byte-untouched.
    /// </summary>
    // Widths of the standard Helvetica font for the characters 32 to 126, in thousandths of the font size.
    private static readonly short[] s_helveticaWidths =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556,
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778, 667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556,
        333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556, 556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,
    ];

    private static double HelveticaWidth(string text) => Math.Max(0.1, text.Sum(c => c is >= ' ' and <= '~' ? s_helveticaWidths[c - ' '] : 556) / 1000.0);

    private static byte[]? TryEmbedOverlayStreamNonDestructive(
        byte[] pdfBytes,
        string? password,
        List<OcrPageResult> pages,
        Dictionary<int, PageCoordMap> coordMaps,
        bool stripNonAsciiFallback = false)
    {
        try
        {
            using PdfDocument doc = PdfOperations.OpenSharpWithFallback(pdfBytes, password, PdfDocumentOpenMode.Modify);

            foreach (OcrPageResult ocrPage in pages)
            {
                if (ocrPage.PageIndex < 0 || ocrPage.PageIndex >= doc.PageCount) continue;
                PdfPage page = doc.Pages[ocrPage.PageIndex];
                double pageW = page.Width.Point;
                double pageH = page.Height.Point;
                double scaleX = pageW / Math.Max(1, ocrPage.ImageWidth);
                double scaleY = pageH / Math.Max(1, ocrPage.ImageHeight);
                coordMaps.TryGetValue(ocrPage.PageIndex, out PageCoordMap cmap);

                // Register isolated /F_KKOCR Type1 Helvetica font resource without modifying or shadowing any existing/inherited font entries
                PdfDictionary? resources = page.Elements.GetDictionary("/Resources");
                if (resources is null)
                {
                    resources = new PdfDictionary(doc);
                    // Preserve any inherited /Resources entries from parent /Pages tree nodes
                    PdfDictionary? parent = page.Elements.GetDictionary("/Parent");
                    int guard = 0;
                    while (parent is not null && guard++ < 16)
                    {
                        PdfDictionary? inherited = parent.Elements.GetDictionary("/Resources");
                        if (inherited is not null)
                        {
                            foreach (string key in inherited.Elements.Keys)
                            {
                                if (!resources.Elements.ContainsKey(key) && inherited.Elements[key] is { } val)
                                    resources.Elements[key] = val is PdfReference ? val : val.Clone();
                            }
                            break;
                        }
                        parent = parent.Elements.GetDictionary("/Parent");
                    }
                    page.Elements["/Resources"] = resources;
                }
                PdfDictionary? fonts = resources.Elements.GetDictionary("/Font");
                if (fonts is null)
                {
                    fonts = new PdfDictionary(doc);
                    resources.Elements["/Font"] = fonts;
                }
                if (!fonts.Elements.ContainsKey("/F_KKOCR"))
                {
                    var helv = new PdfDictionary(doc);
                    helv.Elements["/Type"] = new PdfName("/Font");
                    helv.Elements["/Subtype"] = new PdfName("/Type1");
                    helv.Elements["/BaseFont"] = new PdfName("/Helvetica");
                    helv.Elements["/Encoding"] = new PdfName("/WinAnsiEncoding");
                    doc.Internals.AddObject(helv);
                    fonts.Elements["/F_KKOCR"] = helv.Reference!;
                }

                var sb = new StringBuilder(Math.Max(512, ocrPage.Words.Count * 64));
                sb.AppendLine("Q");
                sb.AppendLine("q");
                sb.AppendLine("BT");
                sb.AppendLine("3 Tr");
                sb.AppendLine("/F_KKOCR 1 Tf");

                int emitted = 0;
                foreach (OcrWordBox w in ocrPage.Words)
                {
                    if (string.IsNullOrWhiteSpace(w.Text)) continue;
                    string lit = EncodePdfLiteralAscii(w.Text + " ");
                    if (lit.Length <= 2) continue;

                    double pdfX, pdfY, pdfW, pdfH;
                    double ux = 1.0, uy = 0.0, vx = 0.0, vy = 1.0;
                    if (cmap.IsValid)
                    {
                        var (start, end, top) = w.Baseline();
                        Point bl = cmap.DipToPdf(start), br = cmap.DipToPdf(end), tl = cmap.DipToPdf(top);
                        double wDx = br.X - bl.X, wDy = br.Y - bl.Y;
                        double hDx = tl.X - bl.X, hDy = tl.Y - bl.Y;
                        pdfW = Math.Max(2.0, Math.Sqrt(wDx * wDx + wDy * wDy));
                        pdfH = Math.Max(4.0, Math.Sqrt(hDx * hDx + hDy * hDy));
                        ux = wDx / pdfW; uy = wDy / pdfW;
                        vx = hDx / pdfH; vy = hDy / pdfH;
                        pdfX = bl.X;
                        pdfY = bl.Y;
                    }
                    else
                    {
                        pdfX = w.X * scaleX;
                        pdfW = Math.Max(2.0, w.Width * scaleX);
                        pdfH = Math.Max(4.0, w.Height * scaleY);
                        pdfY = pageH - ((w.Y + w.Height) * scaleY);
                    }

                    double fontSize = Math.Clamp(pdfH * 0.88, 4.0, 72.0);
                    double sx = pdfW / HelveticaWidth(w.Text);
                    double sy = fontSize;

                    double a = ux * sx, b = uy * sx, c = vx * sy, d = vy * sy;
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0:0.###} {1:0.###} {2:0.###} {3:0.###} {4:0.###} {5:0.###} Tm\n", a, b, c, d, pdfX, pdfY);
                    sb.Append(lit).AppendLine(" Tj");
                    emitted++;
                }

                sb.AppendLine("ET");
                sb.AppendLine("Q");
                if (emitted == 0 && !stripNonAsciiFallback) return null;

                // Bracket existing untouched page streams with q ... Q so any residual CTM/clip never affects our overlay
                PdfContent pre = page.Contents.PrependContent();
                pre.CreateStream(Encoding.ASCII.GetBytes("q\n"));
                PdfContent post = page.Contents.AppendContent();
                post.CreateStream(Encoding.ASCII.GetBytes(sb.ToString()));
            }

            using var msOut = new MemoryStream(pdfBytes.Length + 32768);
            doc.Save(msOut, closeStream: false);
            return msOut.ToArray();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OCR", "Non-destructive overlay stream path skipped (falling back to PDFium)", ex.Message);
            return null;
        }
    }

    private static byte[] EmbedInvisibleTextLayerSafe(
        byte[] pdfBytes,
        string? password,
        List<OcrPageResult> pages,
        Dictionary<int, PageCoordMap> coordMaps,
        HashSet<int> replaceInvisiblePages,
        List<OcrVisualBaseline> baselines)
    {
        bool allWinAnsi = pages.All(p => p.Words.All(w => IsWinAnsiEncodable(w.Text)));
        bool needsStripStale = replaceInvisiblePages.Count > 0;

        // 1. Prefer non-destructive isolated overlay stream append whenever possible (0 risk of rewriting Form 1042-S / complex tables!)
        if (allWinAnsi && !needsStripStale)
        {
            byte[]? overlayOut = TryEmbedOverlayStreamNonDestructive(pdfBytes, password, pages, coordMaps);
            if (overlayOut is not null)
            {
                if (VerifyOcrVisualIntegrity(overlayOut, password, baselines, out string ovReason))
                    return overlayOut;
                AppLogger.Warn("OCR", $"Non-destructive OCR overlay failed visual check ({ovReason}) — trying PDFium fallback");
            }
        }

        // 2. PDFium CID/Unicode/stale-strip path (verified by mandatory pixel-integrity check!)
        byte[] pdfiumOut = EmbedInvisibleTextLayer(pdfBytes, password, pages, coordMaps, replaceInvisiblePages);
        if (VerifyOcrVisualIntegrity(pdfiumOut, password, baselines, out string pdfiumReason))
            return pdfiumOut;

        AppLogger.Warn("OCR", $"PDFium OCR rewrite altered page graphics ({pdfiumReason}) — retrying with non-destructive isolated overlay stream.");

        // 3. Rescue fallback: preserve 100% of original vector tables via isolated overlay stream rather than ever corrupting page graphics
        byte[]? rescueOut = TryEmbedOverlayStreamNonDestructive(pdfBytes, password, pages, coordMaps, stripNonAsciiFallback: true);
        if (rescueOut is not null && VerifyOcrVisualIntegrity(rescueOut, password, baselines, out _))
            return rescueOut;

        throw new InvalidOperationException(
            $"OCR aborted to protect document integrity: embedding searchable text altered page vector graphics ({pdfiumReason}). Original PDF was left untouched.");
    }

    private static byte[] EmbedInvisibleTextLayer(
        byte[] pdfBytes,
        string? password,
        List<OcrPageResult> pages,
        Dictionary<int, PageCoordMap> coordMaps,
        HashSet<int>? replaceInvisiblePages = null)
    {
        lock (PdfiumNative.SyncRoot)
        {
            SafeHGlobalBuffer? mem = null;
            IntPtr doc = IntPtr.Zero;
            IntPtr font = IntPtr.Zero;
            try
            {
                mem = SafeHGlobalBuffer.FromBytes(pdfBytes);
                doc = PdfiumNative.FPDF_LoadMemDocument(mem.Pointer, pdfBytes.Length, password);
                if (doc == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to open PDF for OCR text embedding.");

                string allOcrSample = string.Join(" ", pages.SelectMany(p => p.Words).Select(w => w.Text));
                font = PdfOperations.LoadBestFontLocked(doc, allOcrSample, "Helvetica", bold: false);
                if (font == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium failed to load OCR embedding font.");

                foreach (OcrPageResult ocrPage in pages)
                {
                    IntPtr page = PdfiumNative.FPDF_LoadPage(doc, ocrPage.PageIndex);
                    if (page == IntPtr.Zero) continue;
                    try
                    {
                        // Strip stale 3 Tr invisible OCR objects on full-page re-OCR so new words never stack on broken text
                        if (replaceInvisiblePages?.Contains(ocrPage.PageIndex) == true)
                        {
                            int objCount = PdfiumNative.FPDFPage_CountObjects(page);
                            for (int oi = objCount - 1; oi >= 0; oi--)
                            {
                                IntPtr existingObj = PdfiumNative.FPDFPage_GetObject(page, oi);
                                if (existingObj != IntPtr.Zero &&
                                    PdfiumNative.FPDFPageObj_GetType(existingObj) == PdfiumNative.FPDF_PAGEOBJ_TEXT &&
                                    PdfiumNative.FPDFTextObj_GetTextRenderMode(existingObj) == PdfiumNative.FPDF_TEXTRENDERMODE_INVISIBLE)
                                {
                                    if (PdfiumNative.FPDFPage_RemoveObject(page, existingObj))
                                        PdfiumNative.FPDFPageObj_Destroy(existingObj);
                                }
                            }
                        }

                        double pageW = PdfiumNative.FPDF_GetPageWidth(page);
                        double pageH = PdfiumNative.FPDF_GetPageHeight(page);
                        double scaleX = pageW / Math.Max(1, ocrPage.ImageWidth);
                        double scaleY = pageH / Math.Max(1, ocrPage.ImageHeight);
                        coordMaps.TryGetValue(ocrPage.PageIndex, out PageCoordMap cmap);

                        foreach (OcrWordBox w in ocrPage.Words)
                        {
                            if (string.IsNullOrWhiteSpace(w.Text)) continue;

                            double pdfX, pdfY, pdfW, pdfH;
                            double ux = 1.0, uy = 0.0, vx = 0.0, vy = 1.0;
                            if (cmap.IsValid)
                            {
                                var (start, end, top) = w.Baseline();
                                Point bl = cmap.DipToPdf(start), br = cmap.DipToPdf(end), tl = cmap.DipToPdf(top);
                                double wDx = br.X - bl.X, wDy = br.Y - bl.Y;
                                double hDx = tl.X - bl.X, hDy = tl.Y - bl.Y;
                                pdfW = Math.Max(2.0, Math.Sqrt(wDx * wDx + wDy * wDy));
                                pdfH = Math.Max(4.0, Math.Sqrt(hDx * hDx + hDy * hDy));
                                ux = wDx / pdfW; uy = wDy / pdfW;
                                vx = hDx / pdfH; vy = hDy / pdfH;
                                pdfX = bl.X;
                                pdfY = bl.Y;
                            }
                            else
                            {
                                pdfX = w.X * scaleX;
                                pdfW = Math.Max(2.0, w.Width * scaleX);
                                pdfH = Math.Max(4.0, w.Height * scaleY);
                                pdfY = pageH - ((w.Y + w.Height) * scaleY);
                            }

                            float fontSize = (float)Math.Clamp(pdfH * 0.88, 4.0, 72.0);
                            IntPtr txtObj = PdfiumNative.FPDFPageObj_CreateTextObj(doc, font, fontSize);
                            if (txtObj == IntPtr.Zero) continue;

                            PdfiumNative.FPDFText_SetText(txtObj, w.Text);
                            PdfiumNative.FPDFTextObj_SetTextRenderMode(txtObj, PdfiumNative.FPDF_TEXTRENDERMODE_INVISIBLE);

                            double stretchX = 1.0;
                            if (PdfiumNative.FPDFPageObj_GetBounds(txtObj, out float bL, out _, out float bR, out _))
                            {
                                double naturalW = bR - bL;
                                if (naturalW > 1.0)
                                    stretchX = pdfW / naturalW;
                            }
                            PdfiumNative.FPDFText_SetText(txtObj, w.Text + " ");

                            PdfiumNative.FPDFPageObj_Transform(txtObj, ux * stretchX, uy * stretchX, vx, vy, pdfX, pdfY);
                            PdfiumNative.FPDFPage_InsertObject(page, txtObj);
                        }

                        PdfiumNative.FPDFPage_GenerateContent(page);
                    }
                    finally
                    {
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }

                using var ms = new MemoryStream(pdfBytes.Length + 65536);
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
                if (!ok) throw new InvalidOperationException("PDFium failed to save searchable OCR PDF.");
                return QpdfGraphicsStates.Keep(pdfBytes, ms.ToArray(), password);
            }
            finally
            {
                if (font != IntPtr.Zero) PdfiumNative.FPDFFont_Close(font);
                if (doc != IntPtr.Zero) PdfiumNative.FPDF_CloseDocument(doc);
                mem?.Dispose();
            }
        }
    }
}
