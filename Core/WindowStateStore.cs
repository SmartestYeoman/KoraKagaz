using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace KoraKagaz;

public sealed record PersistedWindowState(
    bool IsMaximized = true,
    double Left = double.NaN,
    double Top = double.NaN,
    double Width = 1400,
    double Height = 870,
    bool IsDarkTheme = false,
    string OcrLanguage = "auto-bilingual",
    int PageCacheBudget = 16,
    bool EnableCrashRecovery = true,
    bool DefaultSaveAsCopy = false,
    bool StrictOfflineMode = false,
    bool AutoCheckDependencies = false,
    DateTime? LastDependencyCheckUtc = null,
    bool OpenEachPdfInNewWindow = false,
    bool ShowSidebarByDefault = true,
    bool ReducedMotion = false,
    bool AutoCheckAppUpdates = false,
    bool IncludePreReleaseUpdates = false,
    string SkippedAppVersion = "",
    DateTime? LastAppUpdateCheckUtc = null,
    string CachedUpdateFeedUrl = "",
    string CachedUpdateFeedETag = "",
    string LastOpenDirectory = "",
    string LastSaveDirectory = "",
    string LastOutputDirectory = "",
    bool BackupBeforeOverwrite = false,
    bool LockOpenFilesAgainstDelete = false,
    string WorkspaceMode = "focused",
    bool OnboardingCompleted = false,
    string LastSeenWhatsNewVersion = "",
    string UserDisplayName = "",
    bool PromptOnCloseMultipleTabs = true,
    bool HighClaritySupersampling = true,
    bool AlwaysCheckSignaturesOnline = false,
    bool HomeRecentAsPages = false,
    bool FirstPageAlone = false);

public static class WindowStateStore
{
    private static readonly string StorePath = AppDataPaths.GetPath("window_state.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private static readonly Lock Gate = new();

    public static PersistedWindowState Load(string? customPath = null) => TryLoad(customPath ?? StorePath) ?? new PersistedWindowState();

    /// <summary>Null when the settings are there but cannot be read.</summary>
    private static PersistedWindowState? TryLoad(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return new PersistedWindowState();
                return JsonSerializer.Deserialize<PersistedWindowState>(File.ReadAllText(path), JsonOpts) is { } loaded ? ClampToVirtualScreen(loaded) : new PersistedWindowState();
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(50 * attempt);
            }
            catch (Exception ex)
            {
                SafeFile.NotRead(path);
                AppLogger.Warn("Settings", "Could not read window_state.json; using defaults", ex.Message);
                return null;
            }
        }
    }

    /// <summary>Changes a part of what is stored and leaves the rest. Does nothing when the rest cannot be read.</summary>
    internal static void Change(Func<PersistedWindowState, PersistedWindowState> change, string? customPath = null)
    {
        lock (Gate)
            if (TryLoad(customPath ?? StorePath) is { } now) Save(change(now), customPath);
    }

    /// <summary>False when it could not be written.</summary>
    public static bool Save(PersistedWindowState state, string? customPath = null)
    {
        string path = customPath ?? StorePath;
        string payload = JsonSerializer.Serialize(state, JsonOpts);
        try
        {
            lock (Gate) SafeFile.WriteText(path, payload);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Settings", "Could not save window_state.json", ex.Message);
            return false;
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
        string wsMode = string.Equals(state.WorkspaceMode, "power", StringComparison.OrdinalIgnoreCase) ? "power" : "focused";
        return state with { Left = l, Top = t, Width = w, Height = h, PageCacheBudget = cacheBudget, WorkspaceMode = wsMode };
    }
}

/// <summary>
/// KoraKagaz v2.3.2 — Signature Studio Design Tokens (Velvet Obsidian Carbon & Crisp Cotton Studio).
/// - Crisp Cotton Studio (Light):   #F2EFE9 chrome | #FAF8F5 surface | #FFFFFF elevated | #E2DED6 canvas | #EAE5DC well | #D4CEC3 border | #181615 ink | #C81E30 accent
/// - Obsidian Carbon (Dark):        #080807 chrome | #100F0E surface | #161513 elevated | #040404 canvas | #0C0B0A well | #211F1C border | #DBD5CC ink | #A92E3C velvet garnet (ZERO blue tint, ZERO eye-poke)
/// Atomically synchronizes WPF-UI ApplicationThemeManager, ApplicationAccentColorManager, and every custom + native WPF brush.
/// </summary>
public static class KoraKagazTheme
{
    public static readonly Color LightAccent = Color.FromRgb(0xC8, 0x1E, 0x30); // #C81E30 Deep Wax Crimson
    public static readonly Color DarkAccent  = Color.FromRgb(0xC2, 0x2D, 0x40);

    public static bool IsDark { get; private set; }

    public static event Action<bool>? ThemeChanged;

    public static Color GetAccentColor(bool isDark) => isDark ? DarkAccent : LightAccent;

    public static void Apply(bool isDark)
    {
        // Every single colour that is set makes the whole window look up its colours again. Between these two calls it does so only once, at the end.
        ResourceDictionary? all = Application.Current?.Resources;
        all?.BeginInit();
        try { SetColours(isDark); }
        finally { all?.EndInit(); }
    }

    private static void SetColours(bool isDark)
    {
        IsDark = isDark;
        ApplicationTheme targetTheme = isDark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        Color acc = GetAccentColor(isDark);

        // 1. Synchronize WPF-UI base theme FIRST so built-in control templates match target theme.
        try
        {
            if (ApplicationThemeManager.GetAppTheme() != targetTheme)
                ApplicationThemeManager.Apply(targetTheme, WindowBackdropType.None, false);
        }
        catch (Exception ex) { AppLogger.Warn("Theme", "WPF-UI theme apply fallback", ex.Message); }

        // 2. Lock WPF-UI accent manager to KoraKagaz Crimson (never inherit Windows system blue).
        try
        {
            ApplicationAccentColorManager.Apply(acc, targetTheme);
        }
        catch (Exception ex) { AppLogger.Warn("Theme", "WPF-UI accent apply fallback", ex.Message); }

        ResourceDictionary? res = Application.Current?.Resources;
        if (res is null) return;

        static SolidColorBrush Br(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }
        static SolidColorBrush BrC(Color c, byte a = 255) => Br(a, c.R, c.G, c.B);

        Color accHover = isDark ? Color.FromRgb(0xD4, 0x3B, 0x4E) : Color.FromRgb(0xA6, 0x16, 0x25);
        Color accDeep  = isDark ? Color.FromRgb(0x8B, 0x23, 0x30) : Color.FromRgb(0x88, 0x12, 0x1E);
        Color accText  = isDark ? Color.FromRgb(0xE6, 0x85, 0x90) : acc;

        // 3. WPF-UI System Accent Overrides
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
        res["AccentFillColorSelectedTextBackgroundBrush"] = BrC(acc, isDark ? (byte)0x52 : (byte)0x38);
        res["AccentTextFillColorPrimaryBrush"] = BrC(accText);
        res["AccentTextFillColorSecondaryBrush"] = isDark ? Br(0xFF, 0xE2, 0x8A, 0x94) : BrC(accHover);
        res["AccentTextFillColorTertiaryBrush"] = BrC(accText);
        res["TextControlBorderBrushFocused"] = isDark ? Br(0xFF, 0x7E, 0x43, 0x4A) : BrC(acc);
        res[SystemColors.HighlightBrushKey] = BrC(acc, isDark ? (byte)0x7A : (byte)0x42);
        res[SystemColors.HighlightTextBrushKey] = isDark ? Br(0xFF, 0xF2, 0xEC, 0xE8) : Br(0xFF, 0x18, 0x16, 0x15);
        res[SystemColors.InactiveSelectionHighlightBrushKey] = BrC(acc, isDark ? (byte)0x3C : (byte)0x26);
        res["TextControlSelectionHighlightColor"] = Color.FromArgb(isDark ? (byte)0x7A : (byte)0x46, acc.R, acc.G, acc.B);

        // 4. Harmonized Studio Semantic Tokens (Blended Luxury Dark & Crisp Cotton Light)
        SolidColorBrush accentBrush       = BrC(acc);
        SolidColorBrush accentHoverBrush  = BrC(accHover);
        SolidColorBrush accentTextBrush   = BrC(accText);
        SolidColorBrush accentSoftBrush   = isDark ? Br(0x3D, 0xC8, 0x35, 0x48) : BrC(acc, 0x17);
        SolidColorBrush accentSoftHover   = isDark ? Br(0x52, 0xC8, 0x35, 0x48) : BrC(acc, 0x2A);
        SolidColorBrush accentBorderBrush = isDark ? Br(0x9E, 0xC8, 0x44, 0x54) : BrC(acc, 0x68);
        SolidColorBrush accentFgBrush     = isDark ? Br(0xFF, 0xF2, 0xEC, 0xE8) : Br(0xFF, 0xFF, 0xFF, 0xFF);

        res["KoraKagazAccentBrush"]           = accentBrush;
        res["KoraKagazAccentHoverBrush"]      = accentHoverBrush;
        res["KoraKagazAccentTextBrush"]       = accentTextBrush;
        res["KoraKagazAccentSoftBrush"]       = accentSoftBrush;
        res["KoraKagazAccentSoftBgBrush"]     = accentSoftBrush;
        res["KoraKagazAccentSoftHoverBrush"]  = accentSoftHover;
        res["KoraKagazAccentBorderBrush"]     = accentBorderBrush;
        res["KoraKagazAccentSoftBorderBrush"] = accentBorderBrush;
        res["KoraKagazAccentFgBrush"]         = accentFgBrush;
        res["KoraKagazOnAccentTextBrush"]     = accentFgBrush;
        res["KoraKagazBetaFgBrush"]           = accentTextBrush;
        res["KoraKagazFocusRingBrush"]        = isDark ? Br(0xFF, 0x9C, 0x3D, 0x48) : accentBrush;

        // Blended Button & Active Toggle Brushes (zero harsh boxy outlines or neon red glare in Dark Mode)
        res["KoraKagazBtnBgBrush"]              = isDark ? Br(0xFF, 0x2A, 0x27, 0x24) : Br(0xFF, 0xFF, 0xFF, 0xFF);
        res["KoraKagazBtnBorderBrush"]          = isDark ? Br(0xFF, 0x3E, 0x39, 0x35) : Br(0xFF, 0xCF, 0xC8, 0xBC);
        res["KoraKagazBtnHoverBgBrush"]         = isDark ? Br(0xFF, 0x34, 0x30, 0x2C) : Br(0xFF, 0xF6, 0xF3, 0xEE);
        res["KoraKagazBtnHoverBorderBrush"]     = isDark ? Br(0xFF, 0x57, 0x50, 0x49) : Br(0xFF, 0xB5, 0xAC, 0xA0);
        res["KoraKagazToggleActiveBgBrush"]     = isDark ? Br(0xFF, 0x38, 0x16, 0x1C) : BrC(acc, 0x19);
        res["KoraKagazToggleActiveBorderBrush"] = isDark ? Br(0xFF, 0xA8, 0x3B, 0x4A) : BrC(acc, 0x62);
        res["KoraKagazToggleActiveFgBrush"]     = isDark ? Br(0xFF, 0xF4, 0xA4, 0xAE) : accentBrush;

        SolidColorBrush successBrush       = isDark ? Br(0xFF, 0x52, 0xA6, 0x7E) : Br(0xFF, 0x0F, 0x7B, 0x52);
        SolidColorBrush successSoftBrush   = isDark ? Br(0x1C, 0x52, 0xA6, 0x7E) : Br(0x1A, 0x0F, 0x7B, 0x52);
        SolidColorBrush successBorderBrush = isDark ? Br(0x4C, 0x52, 0xA6, 0x7E) : Br(0x55, 0x0F, 0x7B, 0x52);

        SolidColorBrush infoBrush          = isDark ? Br(0xFF, 0x6E, 0x94, 0xC4) : Br(0xFF, 0x1D, 0x4E, 0xD8);
        SolidColorBrush infoSoftBrush      = isDark ? Br(0x1C, 0x6E, 0x94, 0xC4) : Br(0x18, 0x1D, 0x4E, 0xD8);
        SolidColorBrush infoBorderBrush    = isDark ? Br(0x4A, 0x6E, 0x94, 0xC4) : Br(0x52, 0x1D, 0x4E, 0xD8);

        SolidColorBrush warnBrush          = isDark ? Br(0xFF, 0xC8, 0x9B, 0x54) : Br(0xFF, 0xB4, 0x53, 0x09);
        SolidColorBrush warnSoftBrush      = isDark ? Br(0x1E, 0xC8, 0x9B, 0x54) : Br(0x1C, 0xD9, 0x77, 0x06);
        SolidColorBrush warnBorderBrush    = isDark ? Br(0x4E, 0xC8, 0x9B, 0x54) : Br(0x5A, 0xD9, 0x77, 0x06);

        res["KoraKagazSuccessBrush"]           = successBrush;
        res["KoraKagazSuccessSoftBrush"]       = successSoftBrush;
        res["KoraKagazSuccessSoftBgBrush"]     = successSoftBrush;
        res["KoraKagazSuccessBorderBrush"]     = successBorderBrush;
        res["KoraKagazSuccessSoftBorderBrush"] = successBorderBrush;

        res["KoraKagazInfoBrush"]              = infoBrush;
        res["KoraKagazInfoSoftBrush"]          = infoSoftBrush;
        res["KoraKagazInfoBorderBrush"]        = infoBorderBrush;

        res["KoraKagazWarnBrush"]              = warnBrush;
        res["KoraKagazWarningFgBrush"]         = warnBrush;
        res["KoraKagazWarnSoftBrush"]          = warnSoftBrush;
        res["KoraKagazWarningSoftBgBrush"]     = warnSoftBrush;
        res["KoraKagazWarnBorderBrush"]        = warnBorderBrush;
        res["KoraKagazWarningSoftBorderBrush"] = warnBorderBrush;

        res["KoraKagazDangerFgBrush"]          = BrC(accText);
        res["KoraKagazDangerSoftBgBrush"]      = accentSoftBrush;
        res["KoraKagazDangerSoftBorderBrush"]  = accentBorderBrush;

        // 5. High-Contrast Layered Surface, Border & Ink Tokens
        SolidColorBrush chrome, surface, surfaceElev, canvas, well, border, borderStrong;
        SolidColorBrush hover, activeBg, ink, ink2, ink3, glass, dim, scrollThumb;

        if (isDark)
        {
            // Warm charcoal: each layer is a visible step lighter than the one below, so panels need no hard lines
            canvas       = Br(0xFF, 0x0F, 0x0E, 0x0D);
            chrome       = Br(0xFF, 0x16, 0x14, 0x13);
            well         = Br(0xFF, 0x19, 0x17, 0x16);
            surface      = Br(0xFF, 0x1D, 0x1B, 0x19);
            surfaceElev  = Br(0xFF, 0x26, 0x23, 0x21);
            border       = Br(0xFF, 0x33, 0x2F, 0x2C);
            borderStrong = Br(0xFF, 0x48, 0x43, 0x3E);
            hover        = Br(0x11, 0xFF, 0xF5, 0xE8); // delicate champagne-glass micro hover
            activeBg     = Br(0x1C, 0xFF, 0xF5, 0xE8);
            ink          = Br(0xFF, 0xEC, 0xE7, 0xE0);
            ink2         = Br(0xFF, 0xB4, 0xAC, 0xA2);
            ink3         = Br(0xFF, 0x93, 0x8B, 0x81);
            glass        = Br(0xF8, 0x26, 0x23, 0x21);
            dim          = Br(0xD2, 0x00, 0x00, 0x00);
            scrollThumb  = Br(0x30, 0xFF, 0xF3, 0xE4);
        }
        else
        {
            // Crisp Cotton Studio (clean white elevated cards over sculpted ivory chrome & desk)
            chrome       = Br(0xFF, 0xF2, 0xEF, 0xE9); // #F2EFE9
            surface      = Br(0xFF, 0xFA, 0xF8, 0xF5); // #FAF8F5
            surfaceElev  = Br(0xFF, 0xFF, 0xFF, 0xFF); // #FFFFFF
            canvas       = Br(0xFF, 0xE2, 0xDE, 0xD6); // #E2DED6
            well         = Br(0xFF, 0xEA, 0xE5, 0xDC); // #EAE5DC
            border       = Br(0xFF, 0xD4, 0xCE, 0xC3); // #D4CEC3
            borderStrong = Br(0xFF, 0xB8, 0xB0, 0xA3); // #B8B0A3
            hover        = Br(0x10, 0x18, 0x16, 0x15);
            activeBg     = Br(0x1A, 0x18, 0x16, 0x15);
            ink          = Br(0xFF, 0x18, 0x16, 0x15); // #181615
            ink2         = Br(0xFF, 0x57, 0x52, 0x4B); // #57524B
            ink3         = Br(0xFF, 0x7B, 0x75, 0x6C); // #7B756C
            glass        = Br(0xF5, 0xFF, 0xFD, 0xFA);
            dim          = Br(0x78, 0x12, 0x12, 0x15);
            scrollThumb  = Br(0xFF, 0xB8, 0xB0, 0xA3);
        }

        // Exact Studio Surface Keys
        res["KoraKagazChromeBrush"]       = chrome;
        res["KoraKagazSurfaceBrush"]      = surface;
        res["KoraKagazSurfaceElevBrush"]  = surfaceElev;
        res["KoraKagazCanvasBrush"]       = canvas;
        res["KoraKagazWellBrush"]         = well;
        res["KoraKagazBorderBrush"]       = border;
        res["KoraKagazBorderStrongBrush"] = borderStrong;
        res["KoraKagazHoverBrush"]        = hover;
        res["KoraKagazActiveBgBrush"]     = activeBg;
        res["KoraKagazInkBrush"]          = ink;
        res["KoraKagazInk2Brush"]         = ink2;
        res["KoraKagazInk3Brush"]         = ink3;
        res["KoraKagazGlassBrush"]        = glass;
        res["KoraKagazDimBrush"]          = dim;
        res["KoraKagazScrollThumbBrush"]  = scrollThumb;
        res["KoraKagazIconDuotoneFillBrush"] = isDark ? Br(0x26, 0xA9, 0x2E, 0x3C) : Br(0x22, 0xC8, 0x1E, 0x30);
        res["KoraKagazSubtleIconFillBrush"]  = isDark ? Br(0x14, 0xFF, 0xF4, 0xE6) : Br(0x12, 0x18, 0x16, 0x15);
        res["KoraKagazCardTopRimBrush"]      = isDark ? Br(0x12, 0xFF, 0xF4, 0xE6) : Br(0xE8, 0xFF, 0xFF, 0xFF);
        res["KoraKagazCardHoverBgBrush"]     = isDark ? Br(0xFF, 0x2D, 0x2A, 0x27) : Br(0xFF, 0xFF, 0xFF, 0xFF);

        // Fixed Signature Paper Brushes (consistent warm cotton folio across BOTH Dark & Light themes)
        res["KoraKagazPageBrush"]     = Br(0xFF, 0xF8, 0xF4, 0xEC);
        res["KoraKagazPageBackBrush"] = Br(0xFF, 0xDF, 0xDA, 0xD0);
        res["KoraKagazPageInkBrush"]  = Br(0xFF, 0x23, 0x20, 0x1E);

        // Semantic Compatibility Aliases (for rendering/code-behind files)
        res["KoraKagazDeskBrush"]          = canvas;
        res["KoraKagazDividerBrush"]       = border;
        res["KoraKagazHoverBorderBrush"]   = borderStrong;
        res["KoraKagazSurfaceHoverBrush"]  = isDark ? Br(0xFF, 0x2A, 0x27, 0x24) : Br(0xFF, 0xF3, 0xEF, 0xE8);
        res["KoraKagazPressedBrush"]       = activeBg;
        res["KoraKagazActiveTabBrush"]     = isDark ? surfaceElev : surface;
        res["KoraKagazFloatingHudBrush"]   = glass;
        res["KoraKagazTextPrimaryBrush"]   = ink;
        res["KoraKagazTextSecondaryBrush"] = ink2;
        res["KoraKagazTextTertiaryBrush"]  = ink3;
        res["KoraKagazScrollThumbHoverBrush"] = Br(0x7E, acc.R, acc.G, acc.B);

        // 6. Lock WPF-UI Native Control Brushes so Light & Dark NEVER desync
        res["TextFillColorPrimaryBrush"]            = ink;
        res["TextFillColorSecondaryBrush"]          = ink2;
        res["TextFillColorTertiaryBrush"]           = ink3;
        res["ApplicationBackgroundBrush"]           = chrome;
        res["SolidBackgroundFillColorBaseBrush"]    = chrome;
        res["SolidBackgroundFillColorSecondaryBrush"] = surface;
        res["SolidBackgroundFillColorTertiaryBrush"]  = well;
        res["CardBackgroundFillColorDefaultBrush"]  = surfaceElev;
        res["CardStrokeColorDefaultBrush"]          = border;
        res["ControlFillColorDefaultBrush"]         = surfaceElev;
        res["ControlFillColorSecondaryBrush"]       = well;
        res["ControlFillColorTertiaryBrush"]        = chrome;
        res["ControlStrokeColorDefaultBrush"]       = borderStrong;
        res["ControlStrokeColorSecondaryBrush"]     = border;
        res["ControlElevationBorderBrush"]          = borderStrong;
        res["TextControlBackground"]                = surfaceElev;
        res["TextControlBackgroundPointerOver"]     = surfaceElev;
        res["TextControlBackgroundFocused"]         = surfaceElev;
        res["TextControlBorderBrush"]               = borderStrong;
        res["TextControlForeground"]                = ink;
        res["TextControlForegroundFocused"]         = ink;
        res["TextControlPlaceholderForeground"]     = ink3;

        ThemeChanged?.Invoke(isDark);
    }
}
