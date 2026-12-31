using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Wpf.Ui.Controls;
using ComboBox = System.Windows.Controls.ComboBox;
using Grid = System.Windows.Controls.Grid;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

// ===========================================================================
// Screen 9: Settings Studio (880x560 — Exact Blueprint 6-Category Nav Rail)
// ===========================================================================
public sealed class SettingsDialog : FluentWindow
{
    private readonly Func<bool>? _confirmBeforeInstall;
    private readonly PersistedWindowState _uxState;
    private int _selectedCategory;

    private readonly StackPanel _navPanel;
    private readonly StackPanel _panePanel;

    private string _workspaceMode;
    private bool _darkTheme;
    private string _ocrLanguageTag;
    private int _pageCacheBudget;
    private bool _crashRecovery;
    private bool _defaultSaveAsCopy;
    private bool _backupBeforeOverwrite;
    private bool _lockOpenFiles;
    private bool _strictOffline;
    private bool _alwaysCheckSignatures = PdfSignatureService.AlwaysCheckOnline;
    private bool _autoCheckDeps;
    private bool _autoCheckAppUpdates;
    private bool _includePreReleases;
    private bool _openEachNewWindow;
    private bool _showSidebarDefault;
    private bool _reducedMotion;
    private string _userDisplayName;
    private bool _promptOnCloseMultipleTabs;
    private bool _highClaritySupersampling;
    private string _purgeMsg = string.Empty;

    public string SelectedWorkspaceMode => _workspaceMode;
    public bool SelectedDarkTheme => _darkTheme;
    public string SelectedOcrLanguageTag => _ocrLanguageTag;
    public int SelectedPageCacheBudget => _pageCacheBudget;
    public bool SelectedCrashRecovery => _crashRecovery;
    public bool SelectedDefaultSaveAsCopy => _defaultSaveAsCopy;
    public bool SelectedBackupBeforeOverwrite => _backupBeforeOverwrite;
    public bool SelectedLockOpenFilesAgainstDelete => _lockOpenFiles;
    public bool SelectedStrictOfflineMode => _strictOffline;
    public bool SelectedAlwaysCheckSignatures => _alwaysCheckSignatures;
    public bool SelectedAutoCheckDeps => _autoCheckDeps;
    public bool SelectedAutoCheckAppUpdates => _autoCheckAppUpdates;
    public bool SelectedIncludePreReleases => _includePreReleases;
    public bool SelectedOpenEachPdfInNewWindow => _openEachNewWindow;
    public bool SelectedShowSidebarByDefault => _showSidebarDefault;
    public bool SelectedReducedMotion => _reducedMotion;
    public string SelectedUserDisplayName => (_userDisplayName ?? string.Empty).Trim();
    public bool SelectedPromptOnCloseMultipleTabs => _promptOnCloseMultipleTabs;
    public bool SelectedHighClaritySupersampling => _highClaritySupersampling;

    public bool ReplayFirstRunRequested { get; private set; }
    public bool ShowWhatsNewRequested { get; private set; }

    private static readonly (int Id, string Label, string Icon)[] Categories =
    [
        (0, "Appearance", "markup"),
        (1, "Layout", "splitview"),
        (2, "Reading & Saving", "open"),
        (3, "Scans & Speed", "ocr"),
        (4, "Privacy & Updates", "dsc")
    ];

    public SettingsDialog(
        bool defaultSaveAsCopy,
        bool openEachPdfInNewWindow = false,
        Func<bool>? confirmBeforeInstall = null,
        bool backupBeforeOverwrite = false,
        bool lockOpenFilesAgainstDelete = false,
        PersistedWindowState? uxState = null)
    {
        _confirmBeforeInstall = confirmBeforeInstall;
        _uxState = uxState ?? new PersistedWindowState();

        _workspaceMode = UxLifecycleService.IsPowerStudioMode(_uxState) ? "power" : "focused";
        _darkTheme = KoraKagazTheme.IsDark;
        _ocrLanguageTag = PdfOcrService.DefaultLanguageTag;
        _pageCacheBudget = PdfViewControl.PageCacheBudget;
        _crashRecovery = SessionRecoveryStore.Enabled;
        _defaultSaveAsCopy = defaultSaveAsCopy;
        _backupBeforeOverwrite = backupBeforeOverwrite;
        _lockOpenFiles = lockOpenFilesAgainstDelete;
        _strictOffline = PdfSignatureService.StrictOfflineRevocation;
        _autoCheckDeps = DependencyUpdaterService.AutoCheckEnabled;
        _autoCheckAppUpdates = AppUpdaterService.AutoCheckEnabled;
        _includePreReleases = AppUpdaterService.IncludePreReleases;
        _openEachNewWindow = openEachPdfInNewWindow;
        _showSidebarDefault = PdfViewControl.ShowSidebarByDefault;
        _reducedMotion = MotionEffects.ReducedMotion;
        _userDisplayName = _uxState.UserDisplayName ?? string.Empty;
        _promptOnCloseMultipleTabs = _uxState.PromptOnCloseMultipleTabs;
        _highClaritySupersampling = _uxState.HighClaritySupersampling;

        var shell = DialogChrome.CreateStudioShell(
            this,
            "Settings",
            width: 880,
            height: 560,
            resizable: true,
            minWidth: 740,
            minHeight: 480,
            iconKey: "settings");

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _navPanel = new StackPanel();
        var navBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(10),
            Child = _navPanel
        };
        navBorder.SetResourceReference(Border.BackgroundProperty, "KoraKagazChromeBrush");
        navBorder.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        Grid.SetColumn(navBorder, 0);
        split.Children.Add(navBorder);

        _panePanel = new StackPanel();
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(22, 18, 22, 18),
            Content = _panePanel
        };
        var paneBorder = new Border { Child = scroll };
        paneBorder.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        Grid.SetColumn(paneBorder, 1);
        split.Children.Add(paneBorder);

        shell.Workspace.Children.Add(split);

        var footLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = DialogChrome.StatusDot("success", 6); dot.Margin = new Thickness(0, 0, 7, 0);
        var ft = new TextBlock { Text = $"KoraKagaz v{AppUpdaterService.CurrentVersion}", FontSize = 11.5 };
        ft.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        footLeft.Children.Add(dot); footLeft.Children.Add(ft);

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var saveBtn = DialogChrome.PrimaryButton("Save Settings", (_, _) => DialogResult = true);
        shell.SetFooter([footLeft], [cancelBtn, saveBtn]);

        Render();
    }

    internal void SelectCategoryForAudit(int index)
    {
        _selectedCategory = Math.Clamp(index, 0, Categories.Length - 1);
        Render();
    }

    private void Render()
    {
        RenderNav();
        RenderPane();
    }

    private void RenderNav()
    {
        _navPanel.Children.Clear();
        foreach (var c in Categories)
        {
            bool active = _selectedCategory == c.Id;
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var ic = AtelierIcons.Create(c.Icon, 13.5, active ? "KoraKagazAccentTextBrush" : "KoraKagazInk2Brush");
            ic.Margin = new Thickness(0, 0, 8, 0);
            var tb = new TextBlock { Text = c.Label, FontSize = 12, FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
            tb.SetResourceReference(TextBlock.ForegroundProperty, active ? "KoraKagazAccentTextBrush" : "KoraKagazInk2Brush");
            sp.Children.Add(ic); sp.Children.Add(tb);

            var bd = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 3),
                Cursor = Cursors.Hand,
                Child = sp
            };
            bd.SetResourceReference(Border.BackgroundProperty, active ? "KoraKagazSurfaceBrush" : "KoraKagazChromeBrush");
            bd.SetResourceReference(Border.BorderBrushProperty, active ? "KoraKagazBorderBrush" : "KoraKagazChromeBrush");
            int idx = c.Id;
            DialogChrome.ClickableByKeyboard(bd, c.Label, () => { _selectedCategory = idx; Render(); DialogChrome.FocusNamed(_navPanel, c.Label); });
            _navPanel.Children.Add(bd);
        }
    }

    private void RenderPane()
    {
        _panePanel.Children.Clear();
        switch (_selectedCategory)
        {
            case 0: RenderAppearancePane(); break;
            case 1: RenderWorkspacePane(); break;
            case 2: RenderReadingSavingPane(); break;
            case 3: RenderOcrPerformancePane(); break;
            default: RenderPrivacyUpdatesPane(); break;
        }
    }

    private void RenderAppearancePane()
    {
        _panePanel.Children.Add(DialogChrome.Eyebrow("Light or dark", 0, 8));

        ToggleButton MakeThemeCard(string label, Color swatchBg, Color swatchBorder, bool isDarkCard)
        {
            bool selected = _darkTheme == isDarkCard;
            var sw = new System.Windows.Shapes.Ellipse
            {
                Width = 13,
                Height = 13,
                Fill = new SolidColorBrush(swatchBg),
                Stroke = new SolidColorBrush(swatchBorder),
                StrokeThickness = 1.2,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var txt = new TextBlock
            {
                Text = label,
                FontSize = 12,
                FontWeight = selected ? FontWeights.Bold : FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center
            };
            txt.SetResourceReference(TextBlock.ForegroundProperty, selected ? "KoraKagazAccentTextBrush" : "KoraKagazInkBrush");

            var inner = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            inner.Children.Add(sw);
            inner.Children.Add(txt);
            if (selected)
            {
                var chk = new TextBlock { Text = "✓", FontSize = 11.5, FontWeight = FontWeights.Bold, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                chk.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazAccentTextBrush");
                inner.Children.Add(chk);
            }

            var frame = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(selected ? 1.75 : 1.0),
                Padding = new Thickness(13, 8, 13, 8),
                SnapsToDevicePixels = false,
                Child = inner
            };
            frame.SetResourceReference(Border.BackgroundProperty, selected ? "KoraKagazAccentSoftBrush" : "KoraKagazSurfaceElevBrush");
            frame.SetResourceReference(Border.BorderBrushProperty, selected ? "KoraKagazAccentBrush" : "KoraKagazBorderStrongBrush");

            var tb = new ToggleButton
            {
                IsChecked = selected,
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Content = frame,
                Template = new ControlTemplate(typeof(ToggleButton))
                {
                    VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
                }
            };
            System.Windows.Automation.AutomationProperties.SetName(tb, label);
            if (TryFindResource("AtelierFocusRing") is Style ring) tb.FocusVisualStyle = ring;
            tb.Click += (_, _) =>
            {
                _darkTheme = isDarkCard;
                KoraKagazTheme.Apply(isDarkCard);
                Render();
                UpdateLayout();
                DialogChrome.FocusNamed(_panePanel, label);
            };
            return tb;
        }

        var themeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
        var lt = MakeThemeCard("Light", Color.FromRgb(0xFA, 0xF8, 0xF5), Color.FromRgb(0xB8, 0xB0, 0xA3), isDarkCard: false);
        lt.Margin = new Thickness(0, 0, 10, 0);
        var dk = MakeThemeCard("Dark", Color.FromRgb(0x0F, 0x0E, 0x0D), Color.FromRgb(0x35, 0x31, 0x2C), isDarkCard: true);
        themeRow.Children.Add(lt);
        themeRow.Children.Add(dk);
        _panePanel.Children.Add(themeRow);

        _panePanel.Children.Add(DialogChrome.Eyebrow("Your name", 0, 6));
        var nameCardStack = new StackPanel();
        var nameInput = new TextBox
        {
            Height = 32,
            FontSize = 12.2,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            Text = _userDisplayName
        };
        System.Windows.Automation.AutomationProperties.SetName(nameInput, "Your name");
        var nameHint = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_userDisplayName)
                ? "Leave it empty for a greeting without a name"
                : UxLifecycleService.HomeGreeting(_userDisplayName),
            FontSize = 11.2,
            Margin = new Thickness(0, 5, 0, 0)
        };
        nameHint.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        nameInput.TextChanged += (_, _) =>
        {
            _userDisplayName = nameInput.Text ?? string.Empty;
            nameHint.Text = string.IsNullOrWhiteSpace(_userDisplayName)
                ? "Leave it empty for a greeting without a name"
                : UxLifecycleService.HomeGreeting(_userDisplayName);
        };
        nameCardStack.Children.Add(nameInput);
        nameCardStack.Children.Add(nameHint);
        var nameCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 14), Child = nameCardStack };
        nameCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        nameCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        _panePanel.Children.Add(nameCard);


        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("No animations", _reducedMotion, on => _reducedMotion = on, out _));
    }

    private void RenderWorkspacePane()
    {
        _panePanel.Children.Add(DialogChrome.Eyebrow("Layout", 0, 8));
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Border ModeCard(string title, string desc, bool isPower)
        {
            bool active = (_workspaceMode == "power") == isPower;
            var sp = new StackPanel();
            var t = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.Bold };
            t.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            var d = new TextBlock { Text = desc, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            d.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            sp.Children.Add(t); sp.Children.Add(d);

            var bd = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1.5), Padding = new Thickness(14, 12, 14, 12), Cursor = Cursors.Hand, Child = sp };
            bd.SetResourceReference(Border.BackgroundProperty, active ? "KoraKagazAccentSoftBrush" : "KoraKagazSurfaceElevBrush");
            bd.SetResourceReference(Border.BorderBrushProperty, active ? "KoraKagazAccentBrush" : "KoraKagazBorderBrush");
            DialogChrome.ClickableByKeyboard(bd, title, () => { _workspaceMode = isPower ? "power" : "focused"; Render(); UpdateLayout(); DialogChrome.FocusNamed(_panePanel, title); });
            return bd;
        }

        var c1 = ModeCard("Simple", "One toolbar and the page.", false);
        var c2 = ModeCard("With quick tools", "A second bar with the tools used most.", true);
        Grid.SetColumn(c1, 0); Grid.SetColumn(c2, 2);
        grid.Children.Add(c1); grid.Children.Add(c2);
        _panePanel.Children.Add(grid);

        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Show the page list when a PDF opens", _showSidebarDefault, on => _showSidebarDefault = on, out _));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Open every PDF in its own window instead of a tab", _openEachNewWindow, on => _openEachNewWindow = on, out _));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Ask before closing a window with several tabs", _promptOnCloseMultipleTabs, on => _promptOnCloseMultipleTabs = on, out _));
    }

    private void RenderReadingSavingPane()
    {
        _panePanel.Children.Add(DialogChrome.Eyebrow("Saving", 0, 8));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Ctrl+S always asks for a new name, the original stays as it is", _defaultSaveAsCopy, on => _defaultSaveAsCopy = on, out _));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Keep the old version as a .bak file when saving", _backupBeforeOverwrite, on => _backupBeforeOverwrite = on, out _));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Open PDFs cannot be deleted or renamed in the Explorer", _lockOpenFiles, on => _lockOpenFiles = on, out _));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Keep encrypted recovery copies in case the PC crashes (deleted when you close the app)", _crashRecovery, on => _crashRecovery = on, out _));
    }

    private void RenderOcrPerformancePane()
    {
        _panePanel.Children.Add(DialogChrome.Eyebrow("Scans and speed", 0, 8));

        var pair = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = new StackPanel();
        left.Children.Add(DialogChrome.FieldLabel("Language of scans"));
        var ocrCombo = new ComboBox { Height = 30, FontSize = 12 };
        ocrCombo.Items.Add("Hindi and English");
        ocrCombo.Items.Add("English only");
        ocrCombo.Items.Add("Hindi only");
        ocrCombo.SelectedIndex = _ocrLanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1
                               : _ocrLanguageTag.StartsWith("hi", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        ocrCombo.SelectionChanged += (_, _) => _ocrLanguageTag = ocrCombo.SelectedIndex switch { 1 => "en", 2 => "hi", _ => "auto-bilingual" };
        left.Children.Add(ocrCombo);
        Grid.SetColumn(left, 0);

        var right = new StackPanel();
        right.Children.Add(DialogChrome.FieldLabel("Pages kept ready in memory"));
        var cacheCombo = new ComboBox { Height = 30, FontSize = 12 };
        cacheCombo.Items.Add("8 pages (little memory)");
        cacheCombo.Items.Add("16 pages (recommended)");
        cacheCombo.Items.Add("24 pages");
        cacheCombo.Items.Add("40 pages (smoothest)");
        cacheCombo.SelectedIndex = _pageCacheBudget <= 10 ? 0 : _pageCacheBudget <= 20 ? 1 : _pageCacheBudget <= 30 ? 2 : 3;
        cacheCombo.SelectionChanged += (_, _) => _pageCacheBudget = cacheCombo.SelectedIndex switch { 0 => 8, 2 => 24, 3 => 40, _ => 16 };
        right.Children.Add(cacheCombo);
        Grid.SetColumn(right, 2);

        pair.Children.Add(left); pair.Children.Add(right);
        _panePanel.Children.Add(pair);

        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Draw thin text and lines darker", _highClaritySupersampling, on => _highClaritySupersampling = on, out _));

        var hw = HardwareProfile.Current;
        _panePanel.Children.Add(DialogChrome.MetricStrip(
            "Detected Hardware Profile",
            $"{hw.Tier} Tier ({hw.TotalRamGb:0.#} GB RAM · {hw.LogicalCores} threads)",
            out _, out _, out _,
            initialDetail: $"PDFs larger than {hw.StreamThresholdBytes / (1024 * 1024)} MB automatically stream directly from disk with zero RAM spikes."));
    }

    private void RenderPrivacyUpdatesPane()
    {
        _panePanel.Children.Add(DialogChrome.Eyebrow("Privacy & Updates", 0, 8));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Strict offline mode: no update checks, and signatures are checked without asking the issuer whether a certificate was cancelled", _strictOffline, on => _strictOffline = on, out _));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Check certificates online as soon as a signed PDF is opened (off: a bar above the PDF asks first)", _alwaysCheckSignatures, on => _alwaysCheckSignatures = on, out _));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Look for new versions when the app starts", _autoCheckAppUpdates, on => _autoCheckAppUpdates = on, out _));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Also offer test versions", _includePreReleases, on => _includePreReleases = on, out _));
        _panePanel.Children.Add(DialogChrome.ToggleSwitchRow("Look for updates of the PDF and OCR parts every week", _autoCheckDeps, on => _autoCheckDeps = on, out _));

        _panePanel.Children.Add(DialogChrome.HairlineDivider(10, 12));

        var wrap = new WrapPanel();
        var updBtn = DialogChrome.SecondaryButton("Check for Updates...", (_, _) =>
        {
            var dlg = new AppUpdateDialog(autoCheckOnOpen: true, confirmBeforeInstall: _confirmBeforeInstall) { Owner = this };
            dlg.ShowDialog();
            _autoCheckAppUpdates = AppUpdaterService.AutoCheckEnabled;
            _includePreReleases = AppUpdaterService.IncludePreReleases;
            Render();
        });
        updBtn.Margin = new Thickness(0, 0, 8, 6);

        var engBtn = DialogChrome.SecondaryButton("Installed Parts...", (_, _) =>
        {
            var dlg = new EnginesAndDependenciesDialog { Owner = this };
            dlg.ShowDialog();
            _autoCheckDeps = DependencyUpdaterService.AutoCheckEnabled;
            Render();
        });
        engBtn.Margin = new Thickness(0, 0, 8, 6);

        var purgeBtn = DialogChrome.SecondaryButton("Delete Temporary and Recovery Files", (_, _) =>
        {
            int n = SessionRecoveryStore.PurgeAll();
            _purgeMsg = n > 0 ? $"{n} temporary files deleted." : "There was nothing to delete.";
            Render();
        });
        purgeBtn.Margin = new Thickness(0, 0, 0, 6);

        var newBtn = DialogChrome.SecondaryButton("What's New", (_, _) => { ShowWhatsNewRequested = true; DialogResult = true; });
        newBtn.Margin = new Thickness(0, 0, 8, 6);
        var startBtn = DialogChrome.SecondaryButton("First-start Questions", (_, _) => { ReplayFirstRunRequested = true; DialogResult = true; });
        startBtn.Margin = new Thickness(0, 0, 8, 6);

        wrap.Children.Add(updBtn);
        wrap.Children.Add(newBtn);
        wrap.Children.Add(startBtn);
        wrap.Children.Add(engBtn);
        wrap.Children.Add(purgeBtn);
        _panePanel.Children.Add(wrap);

        if (!string.IsNullOrEmpty(_purgeMsg))
            _panePanel.Children.Add(DialogChrome.DiagnosticStrip(_purgeMsg, "success", topMargin: 10));
    }
}
