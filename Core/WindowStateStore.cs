using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;

namespace KoraKagaz;

public sealed record PersistedWindowState(
    bool IsMaximized = true,
    double Left = double.NaN,
    double Top = double.NaN,
    double Width = 1400,
    double Height = 870,
    bool IsDarkTheme = true,
    string OcrLanguage = "auto-bilingual",
    int PageCacheBudget = 16,
    bool EnableCrashRecovery = true,
    bool DefaultSaveAsCopy = false,
    bool StrictOfflineMode = false,
    bool AutoCheckDependencies = true,
    DateTime? LastDependencyCheckUtc = null,
    bool OpenEachPdfInNewWindow = false,
    bool ShowSidebarByDefault = true,
    bool ReducedMotion = false,
    bool AutoCheckAppUpdates = true,
    bool IncludePreReleaseUpdates = true,
    string SkippedAppVersion = "",
    DateTime? LastAppUpdateCheckUtc = null,
    string CachedUpdateFeedUrl = "",
    string CachedUpdateFeedETag = "",
    string LastOpenDirectory = "",
    string LastSaveDirectory = "",
    string LastOutputDirectory = "",
    bool BackupBeforeOverwrite = false);

public static class WindowStateStore
{
    private static readonly string StorePath = AppDataPaths.GetPath("window_state.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public static PersistedWindowState Load(string? customPath = null)
    {
        string path = customPath ?? StorePath;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return new PersistedWindowState();
                string json = File.ReadAllText(path);
                PersistedWindowState? loaded = JsonSerializer.Deserialize<PersistedWindowState>(json, JsonOpts);
                if (loaded is null) return new PersistedWindowState();
                return ClampToVirtualScreen(loaded);
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(50 * (attempt + 1));
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Settings", "Could not read window_state.json; using defaults", ex.Message);
                return new PersistedWindowState();
            }
        }
        return new PersistedWindowState();
    }

    public static void Save(PersistedWindowState state, string? customPath = null)
    {
        string path = customPath ?? StorePath;
        string tmp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Settings", "Could not save window_state.json", ex.Message);
        }
        finally
        {
            if (File.Exists(tmp)) { try { File.Delete(tmp); } catch (Exception) { /* Best-effort temp file cleanup */ } }
        }
    }

    public static PersistedWindowState ClampToVirtualScreen(PersistedWindowState state)
    {
        double vw = Math.Max(1024.0, SystemParameters.VirtualScreenWidth);
        double vh = Math.Max(700.0, SystemParameters.VirtualScreenHeight);
        double vl = SystemParameters.VirtualScreenLeft;
        double vt = SystemParameters.VirtualScreenTop;

        double w = !double.IsFinite(state.Width) || state.Width < 960 ? 1400 : Math.Min(state.Width, vw);
        double h = !double.IsFinite(state.Height) || state.Height < 620 ? 870 : Math.Min(state.Height, vh);

        double l = double.IsFinite(state.Left) ? state.Left : double.NaN;
        double t = double.IsFinite(state.Top) ? state.Top : double.NaN;
        if (!double.IsNaN(l) && !double.IsNaN(t))
        {
            if (l + w < vl + 80 || l > vl + vw - 80 || t < vt - 10 || t > vt + vh - 80)
            {
                l = double.NaN;
                t = double.NaN;
            }
        }
        int cacheBudget = Math.Clamp(state.PageCacheBudget, 6, 64);
        return state with { Left = l, Top = t, Width = w, Height = h, PageCacheBudget = cacheBudget };
    }
}


/// <summary>
/// KoraKagaz Signature Studio Aesthetic (single opinionated identity — zero generic color-picker presets):
/// - Dark ("Obsidian"): deep matte charcoal (#111214 desk -> #17181C chrome -> #1F2127 cards -> #23262E wells)
/// - Light ("Paper"): tactile warm rag paper (#E7E6E2 desk -> #F5F4F0 chrome -> #FFFFFF pure sheets -> #ECEBE6 wells)
/// - Signature Mark: KoraKagaz Crimson (#E4452B Dark / #C9361F Light) pulled straight from the folded-K badge, used with restraint.
/// </summary>
public static class KoraKagazTheme
{
    public static readonly Color DarkAccent = Color.FromRgb(220, 38, 56);   // Crimson Lacquer
    public static readonly Color LightAccent = Color.FromRgb(185, 28, 44);  // Deep Wax Crimson

    public static bool IsDark { get; private set; } = true;

    public static Color GetAccentColor(bool isDark) => isDark ? DarkAccent : LightAccent;

    public static void Apply(bool isDark)
    {
        IsDark = isDark;
        Color acc = GetAccentColor(isDark);

        // Lock WPF-UI's global accent manager to KoraKagaz Crimson (never inherit Windows system blue).
        try
        {
            ApplicationAccentColorManager.Apply(acc, isDark ? ApplicationTheme.Dark : ApplicationTheme.Light);
        }
        catch (Exception ex) { AppLogger.Warn("Theme", "WPF-UI accent manager apply fallback", ex.Message); }

        ResourceDictionary? res = Application.Current?.Resources;
        if (res is null) return;

        static SolidColorBrush Br(byte a, byte r, byte g, byte b)
        {
            var bObj = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            bObj.Freeze();
            return bObj;
        }
        static SolidColorBrush BrC(Color c, byte a = 255) => Br(a, c.R, c.G, c.B);

        Color accHover = isDark ? Color.FromRgb(238, 56, 74) : Color.FromRgb(155, 20, 34);
        Color accDeep = isDark ? Color.FromRgb(185, 28, 44) : Color.FromRgb(132, 16, 28);

        // Explicit WPF-UI accent resource overrides so CheckBox, RadioButton, Slider, TextBox focus,
        // ToggleSwitch, and selection highlights stay 100% Crimson across every dialog and theme.
        res["SystemAccentColor"] = acc;
        res["SystemAccentColorPrimary"] = acc;
        res["SystemAccentColorSecondary"] = accHover;
        res["SystemAccentColorTertiary"] = accDeep;
        res["SystemAccentColorPrimaryBrush"] = BrC(acc);
        res["SystemAccentColorSecondaryBrush"] = BrC(accHover);
        res["SystemAccentColorTertiaryBrush"] = BrC(accDeep);
        res["AccentFillColorDefaultBrush"] = BrC(acc);
        res["AccentFillColorSecondaryBrush"] = BrC(accHover);
        res["AccentFillColorTertiaryBrush"] = BrC(accDeep);
        res["AccentFillColorSelectedTextBackgroundBrush"] = BrC(acc, isDark ? (byte)0x55 : (byte)0x38);
        res["AccentTextFillColorPrimaryBrush"] = isDark ? Br(0xFF, 0xFF, 0x6B, 0x78) : BrC(acc);
        res["AccentTextFillColorSecondaryBrush"] = isDark ? Br(0xFF, 0xFF, 0x85, 0x90) : BrC(accHover);
        res["AccentTextFillColorTertiaryBrush"] = BrC(acc);
        res["TextControlBorderBrushFocused"] = BrC(acc);
        res[SystemColors.HighlightBrushKey] = BrC(acc, isDark ? (byte)0x8C : (byte)0x42);
        res[SystemColors.HighlightTextBrushKey] = isDark ? Br(0xFF, 0xFF, 0xFF, 0xFF) : Br(0xFF, 0x18, 0x16, 0x15);
        res[SystemColors.InactiveSelectionHighlightBrushKey] = BrC(acc, isDark ? (byte)0x44 : (byte)0x26);
        res["TextControlSelectionHighlightColor"] = Color.FromArgb(isDark ? (byte)0x8C : (byte)0x46, acc.R, acc.G, acc.B);

        // Core KoraKagaz Swiss Folio accent & semantic tokens
        res["KoraKagazAccentBrush"] = BrC(acc);
        res["KoraKagazAccentSoftBgBrush"] = BrC(acc, isDark ? (byte)0x24 : (byte)0x17);
        res["KoraKagazAccentSoftHoverBrush"] = BrC(acc, isDark ? (byte)0x3D : (byte)0x28);
        res["KoraKagazAccentSoftBorderBrush"] = BrC(acc, isDark ? (byte)0x7E : (byte)0x68);
        res["KoraKagazBetaFgBrush"] = isDark ? Br(0xFF, 0xFF, 0x6B, 0x78) : Br(0xFF, 0xA6, 0x18, 0x26);
        res["KoraKagazOnAccentTextBrush"] = Br(0xFF, 0xFF, 0xFF, 0xFF);
        res["KoraKagazIconDuotoneFillBrush"] = Br(isDark ? (byte)0x24 : (byte)0x16, acc.R, acc.G, acc.B);
        res["KoraKagazFocusRingBrush"] = BrC(acc);
        res["KoraKagazSuccessBrush"] = isDark ? Br(0xFF, 0x34, 0xC7, 0x96) : Br(0xFF, 0x13, 0x85, 0x5D);
        res["KoraKagazSuccessSoftBgBrush"] = isDark ? Br(0x22, 0x34, 0xC7, 0x96) : Br(0x18, 0x13, 0x85, 0x5D);
        res["KoraKagazSuccessSoftBorderBrush"] = isDark ? Br(0x66, 0x34, 0xC7, 0x96) : Br(0x55, 0x13, 0x85, 0x5D);
        res["KoraKagazWarningFgBrush"] = isDark ? Br(0xFF, 0xFB, 0xBF, 0x24) : Br(0xFF, 0xA1, 0x5C, 0x07);
        res["KoraKagazWarningSoftBgBrush"] = isDark ? Br(0x22, 0xF5, 0x9E, 0x0B) : Br(0x1A, 0xD9, 0x77, 0x06);
        res["KoraKagazWarningSoftBorderBrush"] = isDark ? Br(0x66, 0xF5, 0x9E, 0x0B) : Br(0x5A, 0xD9, 0x77, 0x06);
        res["KoraKagazDangerFgBrush"] = isDark ? Br(0xFF, 0xFF, 0x75, 0x82) : Br(0xFF, 0xB9, 0x1C, 0x2C);
        res["KoraKagazDangerSoftBgBrush"] = isDark ? Br(0x26, 0xDC, 0x26, 0x38) : Br(0x18, 0xDC, 0x26, 0x38);
        res["KoraKagazDangerSoftBorderBrush"] = isDark ? Br(0x78, 0xDC, 0x26, 0x38) : Br(0x60, 0xDC, 0x26, 0x38);
        var heroGlow = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        heroGlow.GradientStops.Add(new GradientStop(Color.FromArgb(isDark ? (byte)0x44 : (byte)0x2C, acc.R, acc.G, acc.B), 0.0));
        heroGlow.GradientStops.Add(new GradientStop(Color.FromArgb(isDark ? (byte)0x1C : (byte)0x12, acc.R, acc.G, acc.B), 0.55));
        heroGlow.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, acc.R, acc.G, acc.B), 1.0));
        heroGlow.Freeze();
        res["KoraKagazHeroGlowBrush"] = heroGlow;
        res["KoraKagazPageBrush"] = Br(0xFF, 0xF6, 0xF2, 0xE9);
        res["KoraKagazPageBackBrush"] = isDark ? Br(0xFF, 0xD8, 0xD3, 0xC8) : Br(0xFF, 0xDF, 0xDA, 0xD0);
        res["KoraKagazPageInkBrush"] = Br(0xFF, 0x25, 0x26, 0x29);

        if (isDark)
        {
            // Warm Obsidian Stationery (Swiss Folio Dark)
            res["KoraKagazDeskBrush"] = Br(0xFF, 0x0C, 0x0B, 0x0C);
            res["KoraKagazChromeBrush"] = Br(0xFF, 0x13, 0x12, 0x14);
            res["KoraKagazSurfaceBrush"] = Br(0xFF, 0x1A, 0x18, 0x1B);
            res["KoraKagazSurfaceHoverBrush"] = Br(0xFF, 0x23, 0x20, 0x25);
            res["KoraKagazWellBrush"] = Br(0xFF, 0x15, 0x14, 0x17);
            res["KoraKagazFloatingHudBrush"] = Br(0xFA, 0x18, 0x16, 0x1A);
            res["KoraKagazBorderBrush"] = Br(0xFF, 0x2B, 0x28, 0x2F);
            res["KoraKagazDividerBrush"] = Br(0xFF, 0x20, 0x1E, 0x24);
            res["KoraKagazHoverBrush"] = Br(0xFF, 0x25, 0x22, 0x27);
            res["KoraKagazPressedBrush"] = Br(0xFF, 0x2E, 0x2B, 0x31);
            res["KoraKagazHoverBorderBrush"] = Br(0xFF, 0x3D, 0x37, 0x41);
            res["KoraKagazActiveTabBrush"] = Br(0xFF, 0x1A, 0x18, 0x1B);
            res["KoraKagazSubtleIconFillBrush"] = Br(0x1C, 0xFF, 0xFF, 0xFF);
            res["KoraKagazScrollThumbBrush"] = Br(0x38, 0xFF, 0xFF, 0xFF);
            res["KoraKagazScrollThumbHoverBrush"] = Br(0x74, 0xDC, 0x26, 0x38);
            res["KoraKagazTextSecondaryBrush"] = Br(0xFF, 0xAC, 0xA6, 0xA0);
            res["KoraKagazTextTertiaryBrush"] = Br(0xFF, 0x91, 0x8B, 0x85);
            res["KoraKagazHeroBrush"] = Br(0xFF, 0x15, 0x13, 0x17);
            res["KoraKagazHeroOutlineBrush"] = Br(0xFF, 0x32, 0x28, 0x2D);
        }
        else
        {
            // Warm Cotton Rag Stationery (Swiss Folio Light)
            res["KoraKagazDeskBrush"] = Br(0xFF, 0xE6, 0xE2, 0xD9);
            res["KoraKagazChromeBrush"] = Br(0xFF, 0xF0, 0xED, 0xE7);
            res["KoraKagazSurfaceBrush"] = Br(0xFF, 0xFA, 0xF9, 0xF6);
            res["KoraKagazSurfaceHoverBrush"] = Br(0xFF, 0xF3, 0xF0, 0xEA);
            res["KoraKagazWellBrush"] = Br(0xFF, 0xE8, 0xE4, 0xDC);
            res["KoraKagazFloatingHudBrush"] = Br(0xFC, 0xFA, 0xF9, 0xF6);
            res["KoraKagazBorderBrush"] = Br(0xFF, 0xD4, 0xCE, 0xC3);
            res["KoraKagazDividerBrush"] = Br(0xFF, 0xE1, 0xDC, 0xD2);
            res["KoraKagazHoverBrush"] = Br(0xFF, 0xE4, 0xDF, 0xD6);
            res["KoraKagazPressedBrush"] = Br(0xFF, 0xDA, 0xD4, 0xC9);
            res["KoraKagazHoverBorderBrush"] = Br(0xFF, 0xC4, 0xBD, 0xB0);
            res["KoraKagazActiveTabBrush"] = Br(0xFF, 0xFA, 0xF9, 0xF6);
            res["KoraKagazSubtleIconFillBrush"] = Br(0x12, 0x18, 0x16, 0x15);
            res["KoraKagazScrollThumbBrush"] = Br(0x36, 0x1A, 0x17, 0x15);
            res["KoraKagazScrollThumbHoverBrush"] = Br(0x74, 0xB9, 0x1C, 0x2C);
            res["KoraKagazTextSecondaryBrush"] = Br(0xFF, 0x58, 0x53, 0x4E);
            res["KoraKagazTextTertiaryBrush"] = Br(0xFF, 0x5E, 0x58, 0x52);
            res["KoraKagazHeroBrush"] = Br(0xFF, 0xF5, 0xF2, 0xEC);
            res["KoraKagazHeroOutlineBrush"] = Br(0xFF, 0xDB, 0xD4, 0xC8);
        }
    }
}
