using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace KoraKagaz;

// The home screen: a place for a file, the tools, the recent files
public partial class MainWindow
{
    private const double PageCardWidth = 184, PageCardPicture = 206;

    private bool _homeRecentAsList = true;
    private CancellationTokenSource? _homePictures;

    // Without any use yet these come first
    private static readonly string[] FirstTools = ["merge", "compress", "split", "export", "ocr", "sign", "redact", "edit_text", "office", "annexure", "reconcile", "password"];
    private bool _homeAllTools;
    private List<RecentFileItem>? _clearedRecent;

    private void BuildHome()
    {
        void Small(string icon, string name, string tip, RoutedEventHandler open)
        {
            var b = new Button { Style = (Style)FindResource("AtelierIconBtn"), Width = 34, Height = 34, Margin = new Thickness(6, 0, 0, 0), Content = AtelierIcons.Create(icon, 17, "KoraKagazInk2Brush"), ToolTip = tip };
            AutomationProperties.SetName(b, name);
            b.Click += open;
            HomeAppRows.Children.Add(b);
        }
        Small("ai", "AI Assistant", "AI Assistant: set up what an AI may see", AiConfigure_Click);
        Small("star", "What's New", "What's new in this version", HomeWhatsNew_Click);
        Small("nightPage", "Light or Dark", "Switch between the light and the dark look", ToggleTheme_Click);
        Small("settings", "Settings", "Settings (Ctrl+,)", Settings_Click);

        HomeAsPagesBtn.Content = AtelierIcons.Create("organize", 14, "KoraKagazInk2Brush");
        HomeAsListBtn.Content = AtelierIcons.Create("list", 14, "KoraKagazInk2Brush");
        HomeEmptyPicture.Content = KoraKagazBrand.CreateOpenPaperGlyph(84);
        HomeChosenCloseBtn.Content = AtelierIcons.Create("close", 12, "KoraKagazInk2Brush");
        HomeAskPanel.MouseEnter += (_, _) => HomeFileFrame.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "KoraKagazAccentBorderBrush");
        HomeAskPanel.MouseLeave += (_, _) => HomeFileFrame.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "KoraKagazBorderStrongBrush");
        DialogChrome.SetKeyboardInside(HomePanel, true);
        RebuildHomeTools();
    }

    private static string ColourOf(string group) => group switch
    {
        "Pages" or "Finish pages" => "KoraKagazInfoBrush",
        "Convert" => "KoraKagazSuccessBrush",
        "Protect" => "KoraKagazWarnBrush",
        _ => "KoraKagazInk2Brush"
    };

    /// <summary>The tools of the home screen: the ones used most first, or all of them in their groups.</summary>
    internal void RebuildHomeTools()
    {
        HomeToolRows.Children.Clear();
        HomeAllToolsBtn.Content = _homeAllTools ? "Fewer tools" : $"All {Tools.Length} tools";
        if (_homeAllTools)
        {
            foreach (IGrouping<string, AppTool> group in Tools.GroupBy(t => t.Group))
            {
                TextBlock head = HomeText(group.Key, 11.5, "KoraKagazInk3Brush", FontWeights.SemiBold);
                head.Margin = new Thickness(7, HomeToolRows.Children.Count == 0 ? 0 : 10, 0, 3);
                HomeToolRows.Children.Add(head);
                HomeToolRows.Children.Add(Tiles(group));
            }
        }
        else
        {
            IEnumerable<AppTool> used = ToolUsageStore.GetTopUsed(40).Where(u => u.Count >= 2).Select(u => UsedTool(u.Key)).OfType<AppTool>();
            HomeToolRows.Children.Add(Tiles(used.Concat(FirstTools.Select(Tool)).Distinct().Take(12)));
        }
        SizeHomeTiles();

        Panel Tiles(IEnumerable<AppTool> tools)
        {
            var grid = new UniformGrid { Columns = 4 };
            foreach (AppTool tool in tools) grid.Children.Add(HomeTile(tool.Icon, tool.Name, tool.What, ColourOf(tool.Group), () => RunFromHome(tool), tool.Keys));
            return grid;
        }
    }

    // Some tools are counted by what they make
    private AppTool? UsedTool(string key) => key switch
    {
        "word" or "excel" or "powerpoint" or "html" or "markdown" or "export_images" => Tool("export"),
        "office_to_pdf" => Tool("office"),
        "images_to_pdf" => Tool("images"),
        "batch_studio" => Tool("batch"),
        _ => Tools.FirstOrDefault(t => t.Key == key)
    };

    private void HomeAllTools_Click(object sender, RoutedEventArgs e)
    {
        _homeAllTools = !_homeAllTools;
        RebuildHomeTools();
    }

    /// <summary>Starts a tool on the open PDF. Without one, a tool that needs a PDF asks for the file first.</summary>
    private void RunTool(AppTool tool) => RunTool(tool.Name, tool.NeedsPdf, tool.Open);

    private void RunTool(string name, bool needsPdf, RoutedEventHandler open)
    {
        if (!needsPdf || _activeView.Engine is not null) open(this, new RoutedEventArgs());
        else if (PickPdfFile($"Choose the PDF for: {name}") is { } path) RunUiAction("Tools", name, () => OpenThenAsync(path, open));
    }

    /// <summary>Starts a tool from the home screen, where the file is always chosen, whatever else is open.</summary>
    private void RunFromHome(AppTool tool)
    {
        if (!tool.NeedsPdf) { tool.Open(this, new RoutedEventArgs()); return; }
        if (PickPdfFile($"Choose the PDF for: {tool.Name}") is { } path) RunUiAction("Home", tool.Name, () => OpenThenAsync(path, tool.Open));
    }

    private async Task OpenThenAsync(string path, RoutedEventHandler tool)
    {
        await OpenPdfFilesAsync([path]);
        if (!_showingHome && _activeView.Engine is { } open && string.Equals(open.FilePath, path, StringComparison.OrdinalIgnoreCase)) tool(this, new RoutedEventArgs());
    }

    private Button HomeTile(string icon, string name, string text, string colour, Action run, string? keys = null)
    {
        Viewbox sign = AtelierIcons.Create(icon, 20, colour, 1.5);
        sign.Tag = $"icon:{icon}";
        var plate = new Border { Width = 38, Height = 38, CornerRadius = new CornerRadius(9), Child = sign, Margin = new Thickness(0, 0, 11, 0) };
        plate.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        TextBlock head = HomeText(name, 13, "KoraKagazInkBrush", FontWeights.SemiBold), line = HomeText(text, 11.2, "KoraKagazInk2Brush");
        line.Margin = new Thickness(0, 2, 0, 0);
        line.TextWrapping = TextWrapping.Wrap;
        line.MaxHeight = 31;
        var body = new DockPanel { Children = { plate, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { head, line } } } };
        var tile = new Button { Style = (Style)FindResource("AtelierTileBtn"), Content = body, ToolTip = keys is null ? text : $"{text} ({keys})", Tag = line };
        AutomationProperties.SetName(tile, name);
        tile.Click += (_, _) => run();
        return tile;
    }

    // Four tiles in a row, three or two where the window is narrow
    private void SizeHomeTiles()
    {
        double width = Math.Min(HomeRecentScroller.ViewportWidth - 72, HomeColumn.MaxWidth);
        if (width < 200) return;
        int columns = Math.Clamp((int)(width / 235), 2, 4);
        foreach (UniformGrid grid in HomeToolRows.Children.OfType<UniformGrid>()) grid.Columns = columns;
        HomeChosenTiles.Columns = Math.Clamp((int)((width - 190) / 235), 1, 3);
    }

    private void UpdateHomeGreeting()
    {
        if (HomeGreetingText is not null) HomeGreetingText.Text = UxLifecycleService.HomeGreeting(_uxState.UserDisplayName);
    }

    // The scrollbar comes and goes with the length of the list and takes its width from the cards
    private void HomeRecentScroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportWidthChange == 0) return;
        SizePageCards();
        SizeHomeTiles();
    }

    // As many cards as fit at their normal width; they share what is left over, so the row ends where everything else ends.
    // A few files on a wide screen keep their size instead of being blown up.
    private void SizePageCards()
    {
        double width = Math.Min(HomeRecentScroller.ViewportWidth - 72, HomeColumn.MaxWidth) + 16;
        if (width < PageCardWidth) return;
        int perRow = (int)(width / (PageCardWidth + 16));
        double each = Math.Floor(width / perRow) - 16;
        foreach (Border card in RecentPagesPanel.Children) card.Width = each;
    }

    private void HomeRecentLook_Click(object sender, RoutedEventArgs e)
    {
        _homeRecentAsList = ReferenceEquals(sender, HomeAsListBtn);
        RebuildRecentList();
        PersistAppPreferencesNow();
    }

    private void RecentSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string q = RecentSearchBox.Text;
        RecentSearchPlaceholder.Visibility = string.IsNullOrEmpty(q) ? Visibility.Visible : Visibility.Collapsed;
        RebuildRecentList(q);
    }

    private void RebuildRecentList(string? filter = null)
    {
        if (RecentFilesPanel is null) return;
        _homePictures?.Cancel();
        _homePictures = new CancellationTokenSource();
        RecentFilesPanel.Children.Clear();
        RecentPagesPanel.Children.Clear();

        List<RecentFileItem> all = RecentFilesStore.Load();
        string q = (filter ?? RecentSearchBox.Text).Trim();
        List<RecentFileItem> shown = all.Where(r => (!_homeRecPinnedOnly || r.IsPinned)
            && (q.Length == 0 || r.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) || r.FolderPath.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();

        if (all.Count == 0) _homeRecSelectMode = false;
        _selectedRecentPaths.IntersectWith(all.Select(r => r.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase));

        // Tools for the list appear with the list, and the search only once there is something to search in
        Visibility If(bool yes) => yes ? Visibility.Visible : Visibility.Collapsed;
        HomeRecentHead.Visibility = If(all.Count > 0);
        RecentSearchHost.Visibility = If(all.Count > 5 || q.Length > 0);
        RecentClearedBar.Visibility = If(all.Count == 0 && _clearedRecent is not null);
        if (all.Count > 0) _clearedRecent = null;
        else if (_clearedRecent is { } cleared) RecentClearedText.Text = $"The list is empty. {cleared.Count} file{(cleared.Count == 1 ? " is" : "s are")} still where {(cleared.Count == 1 ? "it was" : "they were")}.";
        RemoveMissingBtn.Visibility = Visibility.Collapsed;
        SelectRecentBtn.IsChecked = _homeRecSelectMode;
        SelectRecentBtn.Content = _homeRecSelectMode ? "Done" : "Select";
        HomeAsListBtn.IsChecked = _homeRecentAsList;
        HomeAsPagesBtn.IsChecked = !_homeRecentAsList;
        RecentListCard.Visibility = If(_homeRecentAsList && shown.Count > 0);
        RecentPagesPanel.Visibility = If(!_homeRecentAsList && shown.Count > 0);
        NoRecentText.Visibility = If(shown.Count == 0 && all.Count > 0);
        NoRecentText.Text = q.Length > 0 ? "No recent file has this name." : "No pinned files. Point at a file and click the star to pin it.";
        SyncRemoveSelectedRecentButton();

        foreach (RecentFileItem item in shown)
            (_homeRecentAsList ? (Panel)RecentFilesPanel : RecentPagesPanel).Children.Add(_homeRecentAsList ? RecentRow(item) : RecentPageCard(item, _homePictures.Token));
        SizePageCards();
        _ = MarkMissingAsync(shown, _homePictures.Token);
    }

    // Looked up beside the window: a folder on a sleeping network drive answers only after many seconds
    private async Task MarkMissingAsync(List<RecentFileItem> shown, CancellationToken ct)
    {
        HashSet<string> gone = await Task.Run(() => shown.Select(r => r.FilePath).Where(p => !File.Exists(p)).ToHashSet(StringComparer.OrdinalIgnoreCase), CancellationToken.None);
        if (ct.IsCancellationRequested || gone.Count == 0) return;
        foreach (FrameworkElement host in RecentFilesPanel.Children.Cast<FrameworkElement>().Concat(RecentPagesPanel.Children.Cast<FrameworkElement>()))
            if (host.ToolTip is string path && gone.Contains(path)) { host.Opacity = 0.45; host.ToolTip = $"No longer there: {path}"; }
        _missingRecent = [.. gone];
        RemoveMissingBtn.Content = $"Take off {gone.Count} missing";
        RemoveMissingBtn.Visibility = Visibility.Visible;
    }

    private List<string> _missingRecent = [];

    private void RemoveMissing_Click(object sender, RoutedEventArgs e)
    {
        RecentFilesStore.RemoveMany(_missingRecent);
        RebuildRecentList();
    }

    /// <summary>What a row and a page card have in common: open, pin, take off the list, select; by mouse and by keyboard.</summary>
    private (CheckBox Select, Button Pin, Button Remove) WireRecent(Border host, RecentFileItem item, Action<bool> inUseChanged)
    {
        string path = item.FilePath;
        Style iconStyle = (Style)FindResource("AtelierIconBtn");
        var select = new CheckBox { IsChecked = _selectedRecentPaths.Contains(path), Focusable = false, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(select, $"Select {item.FileName}");
        select.Checked += (_, _) => { _selectedRecentPaths.Add(path); SyncRemoveSelectedRecentButton(); };
        select.Unchecked += (_, _) => { _selectedRecentPaths.Remove(path); SyncRemoveSelectedRecentButton(); };

        Button Small(string icon, double size, string tip, Action act)
        {
            var b = new Button { Style = iconStyle, Content = AtelierIcons.Create(icon, size, icon == "star" && item.IsPinned ? "KoraKagazAccentTextBrush" : "KoraKagazInk2Brush"), Width = 26, Height = 26, Padding = new Thickness(0), Focusable = false, VerticalAlignment = VerticalAlignment.Center, ToolTip = tip };
            AutomationProperties.SetName(b, tip);
            b.Click += (_, ev) => { ev.Handled = true; act(); };
            return b;
        }
        void TogglePin() { RecentFilesStore.TogglePin(path); RebuildRecentList(); }
        void TakeOff() { _selectedRecentPaths.Remove(path); PagePreviews.Forget(path); RecentFilesStore.Remove(path); RebuildRecentList(); }
        void Open()
        {
            if (File.Exists(path)) { OpenPdfFile(path); return; }
            if (MessageBox.Show(this, $"This file is no longer there:\n{path}\n\nTake it off the list?", "File Not Found", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) TakeOff();
        }
        void Act() { if (_homeRecSelectMode) select.IsChecked = select.IsChecked != true; else Open(); }

        Button pin = Small("star", 14, item.IsPinned ? "Unpin" : "Pin", TogglePin);
        Button remove = Small("close", 11, "Take off this list (the file stays where it is)", TakeOff);

        host.Cursor = Cursors.Hand;
        host.Focusable = true;
        host.FocusVisualStyle = null;
        host.ToolTip = path;
        AutomationProperties.SetName(host, $"Open {item.FileName}");
        void InUse()
        {
            bool yes = host.IsMouseOver || host.IsKeyboardFocusWithin;
            pin.Opacity = yes || item.IsPinned ? 1 : 0;
            remove.Opacity = yes ? 1 : 0;
            inUseChanged(yes);
        }
        host.MouseEnter += (_, _) => InUse();
        host.MouseLeave += (_, _) => InUse();
        host.IsKeyboardFocusWithinChanged += (_, _) => InUse();
        host.Loaded += (_, _) => InUse();
        host.KeyDown += (_, ev) =>
        {
            if (ev.Key is not (Key.Enter or Key.Space or Key.Delete)) return;
            ev.Handled = true;
            if (ev.Key == Key.Delete) TakeOff(); else Act();
        };
        host.MouseLeftButtonUp += (_, ev) =>
        {
            if (ev.OriginalSource is DependencyObject d && (FindVisualAncestor<Button>(d) is not null || FindVisualAncestor<CheckBox>(d) is not null)) return;
            Act();
        };

        var menu = new ContextMenu();
        void Entry(string text, Action act) { var m = new System.Windows.Controls.MenuItem { Header = text }; m.Click += (_, _) => act(); menu.Items.Add(m); }
        Entry("Open", Open);
        Entry("Show in Folder", () =>
        {
            if (File.Exists(path)) Outside.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
        });
        Entry(item.IsPinned ? "Unpin" : "Pin", TogglePin);
        Entry("Take Off This List", TakeOff);
        host.ContextMenu = menu;
        return (select, pin, remove);
    }

    private static TextBlock HomeText(string text, double size, string brush, FontWeight? weight = null, double right = 0, bool alignRight = false)
    {
        var tb = new TextBlock { Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, right, 0), TextAlignment = alignRight ? TextAlignment.Right : TextAlignment.Left };
        tb.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return tb;
    }

    private Border RecentPageCard(RecentFileItem item, CancellationToken ct)
    {
        var picture = new Image { Stretch = Stretch.UniformToFill, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Stretch, StretchDirection = StretchDirection.Both };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        var stage = new Grid { Height = PageCardPicture, ClipToBounds = true };
        stage.SetResourceReference(Panel.BackgroundProperty, "KoraKagazWellBrush");
        var stand = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        stage.Children.Add(stand);
        stage.Children.Add(picture);

        string pages = item.PageCount > 0 ? $"{item.PageCount.ToString(CultureInfo.CurrentCulture)} page{(item.PageCount == 1 ? "" : "s")}  ·  " : "";
        TextBlock name = HomeText(item.FileName, 12, "KoraKagazInkBrush", FontWeights.SemiBold);
        TextBlock meta = HomeText(pages + item.RelativeTimeLabel, 10.8, "KoraKagazInk2Brush");
        meta.Margin = new Thickness(0, 2, 0, 0);
        var foot = new Border { Padding = new Thickness(11, 9, 11, 10), BorderThickness = new Thickness(0, 1, 0, 0), Child = new StackPanel { Children = { name, meta } } };
        foot.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        var body = new DockPanel();
        DockPanel.SetDock(foot, Dock.Bottom);
        body.Children.Add(foot);
        body.Children.Add(stage);
        // The rounded frame cannot cut its content by itself
        body.SizeChanged += (_, _) => body.Clip = new RectangleGeometry(new Rect(0, 0, body.ActualWidth, body.ActualHeight), 9, 9);

        var card = new Border { Width = PageCardWidth, Margin = new Thickness(8, 0, 8, 16), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Child = body, RenderTransform = new TranslateTransform() };
        card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");

        var (select, pin, remove) = WireRecent(card, item, inUse =>
        {
            card.SetResourceReference(Border.BorderBrushProperty, inUse ? "KoraKagazAccentBorderBrush" : "KoraKagazBorderBrush");
            MotionEffects.GlideRibbon((TranslateTransform)card.RenderTransform, TranslateTransform.YProperty, inUse ? -3 : 0, durationMs: 120);
        });

        if (_homeRecSelectMode)
        {
            select.VerticalAlignment = VerticalAlignment.Top;
            select.Margin = new Thickness(9, 9, 0, 0);
            stage.Children.Add(select);
        }
        else
        {
            foreach (Button b in new[] { pin, remove })
            {
                b.VerticalAlignment = VerticalAlignment.Top;
                b.HorizontalAlignment = HorizontalAlignment.Right;
                b.SetResourceReference(BackgroundProperty, "KoraKagazSurfaceElevBrush");
                stage.Children.Add(b);
            }
            pin.Margin = new Thickness(0, 7, 7, 0);
            remove.Margin = new Thickness(0, 7, 38, 0);
        }

        if (PagePreviews.Known(item.FilePath) is { } known) picture.Source = known.Picture;
        _ = LoadPictureAsync();
        return card;

        async Task LoadPictureAsync()
        {
            try
            {
                double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
                PagePreviews.Preview p = await PagePreviews.GetAsync(item.FilePath, (int)Math.Ceiling(PageCardWidth * 1.25 * dpi), ct);
                if (ct.IsCancellationRequested) return;
                if (p.Picture is not null) { picture.Source = p.Picture; return; }
                picture.Source = null;
                (string icon, string text) = p.State switch
                {
                    PagePreviews.State.Locked => ("lock", "Password needed"),
                    PagePreviews.State.Missing => ("warning", "File not found"),
                    _ => ("createPdf", "")
                };
                var sign = AtelierIcons.Create(icon, 30, "KoraKagazInk3Brush", 1.3);
                sign.HorizontalAlignment = HorizontalAlignment.Center;
                stand.Children.Add(sign);
                if (text.Length > 0)
                {
                    TextBlock label = HomeText(text, 11, "KoraKagazInk2Brush");
                    label.Margin = new Thickness(0, 8, 0, 0);
                    stand.Children.Add(label);
                }
            }
            catch (OperationCanceledException) { /* the list was drawn anew */ }
        }
    }

    private Border RecentRow(RecentFileItem item)
    {
        var grid = new Grid();
        foreach (GridLength w in new[] { new GridLength(34), new GridLength(1.6, GridUnitType.Star), new GridLength(1.2, GridUnitType.Star), new GridLength(68), new GridLength(80), new GridLength(92), new GridLength(34), new GridLength(32) })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var row = new Border { Padding = new Thickness(14, 8, 14, 8), BorderThickness = new Thickness(0, 1, 0, 0), Background = Brushes.Transparent, Child = grid };
        row.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        var (select, pin, remove) = WireRecent(row, item, inUse =>
        {
            if (inUse) row.SetResourceReference(Border.BackgroundProperty, "KoraKagazHoverBrush"); else row.Background = Brushes.Transparent;
        });

        FrameworkElement sign = _homeRecSelectMode ? select : AtelierIcons.Create("createPdf", 17, "KoraKagazAccentTextBrush");
        sign.HorizontalAlignment = HorizontalAlignment.Left;
        TextBlock folder = HomeText(item.FolderPath, 11, "KoraKagazInk3Brush", right: 8);
        folder.Margin = new Thickness(8, 0, 8, 0);
        UIElement[] cells =
        [
            sign, HomeText(item.FileName, 12, "KoraKagazInkBrush", FontWeights.SemiBold), folder,
            HomeText(item.PageCount <= 0 ? "–" : item.LastPage > 1 ? $"{item.LastPage.ToString(CultureInfo.CurrentCulture)} of {item.PageCount.ToString(CultureInfo.CurrentCulture)}" : item.PageCount.ToString(CultureInfo.CurrentCulture), 11, "KoraKagazInk2Brush", right: 10, alignRight: true),
            HomeText(item.SizeLabel, 11, "KoraKagazInk2Brush", right: 10, alignRight: true),
            HomeText(item.RelativeTimeLabel, 11, "KoraKagazInk2Brush", right: 14, alignRight: true), pin, remove
        ];
        for (int i = 0; i < cells.Length; i++) { Grid.SetColumn(cells[i], i); grid.Children.Add(cells[i]); }
        return row;
    }

    private void SyncRemoveSelectedRecentButton()
    {
        if (RemoveSelectedRecentBtn is null) return;
        RemoveSelectedRecentBtn.Visibility = _homeRecSelectMode && _selectedRecentPaths.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RemoveSelectedRecentBtn.Content = $"Take Off List ({_selectedRecentPaths.Count})";
    }
}
