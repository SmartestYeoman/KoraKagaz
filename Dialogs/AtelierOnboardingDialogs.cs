using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using Grid = System.Windows.Controls.Grid;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

// ===========================================================================
// Screen 1: Animated First-Run Setup (860px — Warm Swiss Atelier)
// ===========================================================================
public sealed class FirstRunSetupDialog : FluentWindow
{
    private readonly ContentPresenter _logoHost;
    private readonly ThemeOptionRefs _lightBtn;
    private readonly ThemeOptionRefs _darkBtn;

    private sealed record ThemeOptionRefs(
        ToggleButton Button,
        Border Frame,
        TextBlock Title,
        TextBlock CheckGlyph);

    private readonly TextBox _nameBox;

    public bool SelectedDarkTheme { get; private set; }
    /// <summary>Whether the app may look for new versions of itself and of its parts on its own.</summary>
    public bool SelectedAutoUpdateChecks { get; private set; }
    public string SelectedUserDisplayName => (_nameBox.Text ?? string.Empty).Trim();

    /// <param name="lookForUpdates">How the switch for updates starts; as it is set now when not given. On at the very first start.</param>
    public FirstRunSetupDialog(bool initialDarkTheme = false, string initialDisplayName = "", bool? lookForUpdates = null)
    {
        SelectedDarkTheme = initialDarkTheme;
        SelectedAutoUpdateChecks = lookForUpdates ?? AppUpdaterService.AutoCheckEnabled;

        var shell = DialogChrome.CreateStudioShell(
            this,
            "KoraKagaz",
            width: 700,
            height: null,
            resizable: false,
            showLogo: true);

        var bodyStack = new StackPanel();

        // Hero Row: 64x64 Animated Folded Folio + Layered K + Headline
        var heroDock = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        _logoHost = new ContentPresenter
        {
            Width = 64,
            Height = 64,
            Margin = new Thickness(0, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(_logoHost, Dock.Left);
        heroDock.Children.Add(_logoHost);

        var heroText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var h1 = new TextBlock
        {
            Text = "Welcome to KoraKagaz",
            FontSize = 20,
            FontWeight = FontWeights.ExtraBold
        };
        h1.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        var h2 = new TextBlock
        {
            Text = "Your PDFs are opened, edited and signed on this computer. Three short questions, and you can change every answer later in Settings.",
            FontSize = 12.2,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 580,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 4, 0, 0)
        };
        h2.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        heroText.Children.Add(h1);
        heroText.Children.Add(h2);
        heroDock.Children.Add(heroText);
        bodyStack.Children.Add(heroDock);

        // Step 2: Live Paper Surface Theme Bar (Clearly Separated & Highlighted Theme Option Buttons)
        var themeDock = new DockPanel { LastChildFill = true };

        var btnPair = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _lightBtn = BuildThemeOptionButton(
            label: "Light",
            swatchBg: Color.FromRgb(0xFA, 0xF8, 0xF5),
            swatchBorder: Color.FromRgb(0xB8, 0xB0, 0xA3),
            onClick: () => SetLiveTheme(false));
        _lightBtn.Button.Margin = new Thickness(0, 0, 8, 0);
        _darkBtn = BuildThemeOptionButton(
            label: "Dark",
            swatchBg: Color.FromRgb(0x0F, 0x0E, 0x0D),
            swatchBorder: Color.FromRgb(0x35, 0x31, 0x2C),
            onClick: () => SetLiveTheme(true));

        btnPair.Children.Add(_lightBtn.Button);
        btnPair.Children.Add(_darkBtn.Button);
        DockPanel.SetDock(btnPair, Dock.Right);
        themeDock.Children.Add(btnPair);

        var themeLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        themeLeft.Children.Add(DialogChrome.Eyebrow("1. Light or dark", topMargin: 0, bottomMargin: 3));
        var themeDesc = new TextBlock
        {
            Text = "You can switch at any time on the home screen.",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        themeDesc.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        themeLeft.Children.Add(themeDesc);
        themeDock.Children.Add(themeLeft);

        var themeBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 0, 0, 12),
            Child = themeDock
        };
        themeBar.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        themeBar.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        bodyStack.Children.Add(themeBar);

        // Step 3: Optional Display Name for Personalized Home Greetings
        var nameDock = new DockPanel { LastChildFill = true };
        _nameBox = new TextBox
        {
            Width = 240,
            Height = 32,
            FontSize = 12.2,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(10, 0, 10, 0),
            Text = initialDisplayName ?? string.Empty
        };
        var namePlaceholder = new TextBlock
        {
            Text = "Your name",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(11, 0, 8, 0),
            IsHitTestVisible = false,
            Visibility = string.IsNullOrWhiteSpace(initialDisplayName) ? Visibility.Visible : Visibility.Collapsed
        };
        namePlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk3Brush");
        _nameBox.TextChanged += (_, _) =>
            namePlaceholder.Visibility = string.IsNullOrEmpty(_nameBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        var nameInputHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
        nameInputHost.Children.Add(_nameBox);
        nameInputHost.Children.Add(namePlaceholder);
        DockPanel.SetDock(nameInputHost, Dock.Right);
        nameDock.Children.Add(nameInputHost);

        var nameLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        nameLeft.Children.Add(DialogChrome.Eyebrow("2. Your name (optional)", topMargin: 0, bottomMargin: 3));
        var nameDesc = new TextBlock
        {
            Text = "Shown on the home screen only.",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        nameDesc.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        nameLeft.Children.Add(nameDesc);
        nameDock.Children.Add(nameLeft);

        var nameBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 12, 16, 12),
            Child = nameDock
        };
        nameBar.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        nameBar.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        nameBar.Margin = new Thickness(0, 0, 0, 12);
        bodyStack.Children.Add(nameBar);

        // Step 4: nothing is looked up online before this is answered
        var updates = new StackPanel();
        updates.Children.Add(DialogChrome.Eyebrow("3. Updates", topMargin: 0, bottomMargin: 3));
        updates.Children.Add(DialogChrome.ToggleSwitchRow("Tell me when there is a new version", SelectedAutoUpdateChecks, on => SelectedAutoUpdateChecks = on, out _));
        var updatesText = new TextBlock
        {
            Text = "The app then asks GitHub and Microsoft's package list whether there is something newer. Nothing about you or your documents is sent, and nothing is installed without asking. You can change this in Settings at any time.",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        updatesText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        updates.Children.Add(updatesText);
        var updatesBar = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(16, 12, 16, 12), Child = updates };
        updatesBar.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        updatesBar.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        bodyStack.Children.Add(updatesBar);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(bodyStack, new Thickness(26, 20, 26, 18)));

        // Footer
        var footLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = DialogChrome.StatusDot("success", 6);
        dot.Margin = new Thickness(0, 0, 7, 0);
        var footTxt = new TextBlock { Text = "No usage data is collected", FontSize = 11.5 };
        footTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        footLeft.Children.Add(dot);
        footLeft.Children.Add(footTxt);

        var launchBtn = DialogChrome.PrimaryButton("Start", (_, _) => DialogResult = true);
        shell.SetFooter([footLeft], [launchBtn]);

        SyncThemeButtons();
        Loaded += (_, _) =>
        {
            ReplayIntro();
            MotionEffects.FadeSlideIn(h1, fromY: 6, durationMs: 110, delayMs: 30);
            MotionEffects.FadeSlideIn(h2, fromY: 6, durationMs: 110, delayMs: 65);
        };
        Closed += (_, _) =>
        {
            // Detach visual tree on close so RepeatBehavior.Forever preview clocks stop immediately.
            _logoHost.Content = null;
            Content = null;
        };
    }

    private void ReplayIntro() => _logoHost.Content = KoraKagazBrand.CreateLogoMark(64, animated: true);

    private void SetLiveTheme(bool dark)
    {
        SelectedDarkTheme = dark;
        SyncThemeButtons();
        KoraKagazTheme.Apply(dark);
    }

    private void SyncThemeButtons()
    {
        ApplyThemeOptionState(_lightBtn, selected: !SelectedDarkTheme);
        ApplyThemeOptionState(_darkBtn, selected: SelectedDarkTheme);
    }

    private static void ApplyThemeOptionState(ThemeOptionRefs opt, bool selected)
    {
        opt.Button.IsChecked = selected;
        opt.Frame.BorderThickness = new Thickness(selected ? 1.75 : 1.0);
        opt.Frame.SetResourceReference(Border.BackgroundProperty, selected ? "KoraKagazAccentSoftBrush" : "KoraKagazSurfaceElevBrush");
        opt.Frame.SetResourceReference(Border.BorderBrushProperty, selected ? "KoraKagazAccentBrush" : "KoraKagazBorderStrongBrush");
        opt.Title.FontWeight = selected ? FontWeights.Bold : FontWeights.Medium;
        opt.Title.SetResourceReference(TextBlock.ForegroundProperty, selected ? "KoraKagazAccentTextBrush" : "KoraKagazInkBrush");
        opt.CheckGlyph.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
    }

    private static ThemeOptionRefs BuildThemeOptionButton(string label, Color swatchBg, Color swatchBorder, Action onClick)
    {
        var swatch = new Ellipse
        {
            Width = 12,
            Height = 12,
            Fill = new SolidColorBrush(swatchBg),
            Stroke = new SolidColorBrush(swatchBorder),
            StrokeThickness = 1.2,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var title = new TextBlock
        {
            Text = label,
            FontSize = 11.8,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };

        var chk = new TextBlock
        {
            Text = "✓",
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        chk.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazAccentTextBrush");

        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(swatch);
        sp.Children.Add(title);
        sp.Children.Add(chk);

        var frame = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 6, 11, 6),
            SnapsToDevicePixels = false,
            Child = sp
        };

        var tb = new ToggleButton
        {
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
        tb.Click += (_, _) => onClick();
        return new ThemeOptionRefs(tb, frame, title, chk);
    }

}

// ===========================================================================
// What's New in KoraKagaz 3.0 Spotlight Modal (760px — Crisp 2x2 Grid)
// ===========================================================================
public sealed class WhatsNewSpotlightDialog : FluentWindow
{
    public string? RequestedActionKey { get; private set; }

    public WhatsNewSpotlightDialog(string version)
    {
        var shell = DialogChrome.CreateStudioShell(
            this,
            $"What's New in KoraKagaz {version}",
            width: 760,
            height: 476,
            resizable: false,
            showLogo: true);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var cards = new (int Row, int Col, string Tag, string Meta, string Title, string Desc, string Cta, string Key)[]
        {
            (0, 0, "Office to PDF", "", "Charts and diagrams are drawn",
                "Word, Excel and PowerPoint files now keep their charts, diagrams, text boxes, shapes and slide design when they become a PDF.",
                "Open Home", "home"),
            (0, 2, "Word and Excel", "", "Exports look like the PDF",
                "Pale watermarks stay pale, hyphens at the end of a line stay, and headings and typewriter text look as they do in the PDF.",
                "Find a Tool", "command"),
            (2, 0, "Redaction", "", "Looks in more places",
                "Pivot tables, old signatures and damaged parts of Office files no longer keep private details. Every file left out is named.",
                "Settings", "settings"),
            (2, 2, "Forms and notes", "", "What you type stays in place",
                "Values reach the right field also in government forms. Bookmarks and notes made by other programs keep their place and look.",
                "Find a Tool", "command")
        };

        var cardBorders = new List<Border>();
        for (int i = 0; i < cards.Length; i++)
        {
            var c = cards[i];

            // 4-row Grid aligns all CTA buttons evenly across left/right cards
            var cardGrid = new Grid();
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Top row: LastChildFill=False keeps the tag pill strictly compact (ZERO horizontal overflow!)
            var top = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
            var tagPill = DialogChrome.NewPill(c.Tag);
            DockPanel.SetDock(tagPill, Dock.Left);
            top.Children.Add(tagPill);

            var meta = new TextBlock { Text = c.Meta, FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center };
            if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) meta.FontFamily = mf;
            meta.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            DockPanel.SetDock(meta, Dock.Right);
            top.Children.Add(meta);
            Grid.SetRow(top, 0);
            cardGrid.Children.Add(top);

            var titleTb = new TextBlock { Text = c.Title, FontSize = 13.2, FontWeight = FontWeights.Bold };
            titleTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            Grid.SetRow(titleTb, 1);
            cardGrid.Children.Add(titleTb);

            var descTb = new TextBlock { Text = c.Desc, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 12) };
            descTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            Grid.SetRow(descTb, 2);
            cardGrid.Children.Add(descTb);

            string actionKey = c.Key;
            var btn = new Button { Content = c.Cta, HorizontalAlignment = HorizontalAlignment.Left };
            if (Application.Current?.TryFindResource("AtelierSoftPillBtn") is Style s) btn.Style = s;
            btn.Click += (_, _) => { RequestedActionKey = actionKey; DialogResult = true; };
            Grid.SetRow(btn, 3);
            cardGrid.Children.Add(btn);

            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 14, 16, 14),
                SnapsToDevicePixels = true,
                Child = cardGrid
            };
            card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            Grid.SetRow(card, c.Row);
            Grid.SetColumn(card, c.Col);
            grid.Children.Add(card);
            cardBorders.Add(card);
        }

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(grid, new Thickness(20, 16, 20, 16)));

        var footNote = new TextBlock { Text = "Shown once for every version", FontSize = 11.5 };
        footNote.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var gotItBtn = DialogChrome.PrimaryButton("Got it", (_, _) => DialogResult = true);
        shell.SetFooter([footNote], [gotItBtn]);

        Loaded += (_, _) =>
        {
            for (int i = 0; i < cardBorders.Count; i++)
                MotionEffects.FadeSlideIn(cardBorders[i], fromY: 6, durationMs: 105, delayMs: i * 28);
        };
    }
}

public enum MultiTabCloseChoice
{
    Cancel,
    CloseCurrentTab,
    CloseAllTabsAndExit
}

public sealed class CloseMultipleTabsDialog : FluentWindow
{
    public MultiTabCloseChoice Choice { get; private set; } = MultiTabCloseChoice.Cancel;
    public bool DontAskAgain { get; private set; }

    public CloseMultipleTabsDialog(int openTabCount, string currentTabName, int unsavedCount)
    {
        var shell = DialogChrome.CreateStudioShell(
            this,
            $"Close {openTabCount} Open Tabs?",
            width: 500,
            height: null,
            resizable: false,
            subtitleChip: unsavedCount > 0 ? $"{unsavedCount} unsaved" : $"{openTabCount} tabs",
            iconKey: "close");

        var body = new StackPanel();
        var lead = new TextBlock
        {
            Text = $"You have {openTabCount} PDF tabs open in this window. Close only the current tab or close all tabs and exit KoraKagaz?",
            FontSize = 12.6,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        lead.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        body.Children.Add(lead);

        var curBox = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 12)
        };
        curBox.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        curBox.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        var curStack = new StackPanel();
        var curLbl = new TextBlock { Text = "ACTIVE TAB", FontSize = 9.8, FontWeight = FontWeights.SemiBold };
        curLbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk3Brush");
        var curVal = new TextBlock { Text = currentTabName, FontSize = 12.2, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        curVal.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        curStack.Children.Add(curLbl);
        curStack.Children.Add(curVal);
        curBox.Child = curStack;
        body.Children.Add(curBox);

        var chk = new CheckBox
        {
            Content = "Don't ask again when all open tabs are already saved",
            FontSize = 11.6,
            IsChecked = false
        };
        chk.Checked += (_, _) => DontAskAgain = true;
        chk.Unchecked += (_, _) => DontAskAgain = false;
        body.Children.Add(chk);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(body, new Thickness(22, 18, 22, 16)));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { Choice = MultiTabCloseChoice.Cancel; DialogResult = false; }, isCancel: true);
        var curBtn = DialogChrome.SecondaryButton("Close Current Tab", (_, _) => { Choice = MultiTabCloseChoice.CloseCurrentTab; DialogResult = true; });
        var allBtn = DialogChrome.PrimaryButton($"Close All {openTabCount} Tabs", (_, _) => { Choice = MultiTabCloseChoice.CloseAllTabsAndExit; DialogResult = true; });
        shell.SetFooter([], [cancelBtn, curBtn, allBtn]);
    }
}
