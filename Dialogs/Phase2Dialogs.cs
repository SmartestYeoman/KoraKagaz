using System.Windows.Media.Imaging;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Image = System.Windows.Controls.Image;
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using PasswordBox = System.Windows.Controls.PasswordBox;
using RadioButton = System.Windows.Controls.RadioButton;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using ToggleButton = System.Windows.Controls.Primitives.ToggleButton;

namespace KoraKagaz;

internal static class DialogChrome
{
    public static Grid CreateShell(FluentWindow win, string title, double width, double? height = null, bool resizable = false)
    {
        win.Title = title;
        double maxW = Math.Max(460.0, SystemParameters.WorkArea.Width - 36.0);
        double maxH = Math.Max(360.0, SystemParameters.WorkArea.Height - 36.0);
        win.Width = Math.Min(width, maxW);
        if (height is double h)
        {
            win.Height = Math.Min(h, maxH);
        }
        else
        {
            win.SizeToContent = SizeToContent.Height;
        }
        win.ResizeMode = resizable ? ResizeMode.CanResizeWithGrip : ResizeMode.NoResize;
        win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        win.ExtendsContentIntoTitleBar = true;
        win.WindowBackdropType = WindowBackdropType.Mica;
        win.WindowCornerPreference = WindowCornerPreference.Round;
        win.UseLayoutRounding = true;
        win.SnapsToDevicePixels = true;
        TextOptions.SetTextRenderingMode(win, TextRenderingMode.ClearType);

        var root = new Grid();
        root.SetResourceReference(Panel.BackgroundProperty, "KoraKagazChromeBrush");
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new TitleBar { Title = title, ShowMaximize = resizable, ShowMinimize = false, ShowClose = true };
        Grid.SetRow(bar, 0);
        root.Children.Add(bar);

        var body = new Grid { Margin = new Thickness(20, 10, 20, 20) };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        // Close any DialogChrome dialog on Escape once open dropdowns, menus, or child handlers finish.
        win.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled) return;
            if (Keyboard.FocusedElement is System.Windows.Controls.ComboBox { IsDropDownOpen: true }
                or System.Windows.Controls.Primitives.MenuBase
                or System.Windows.Controls.MenuItem)
                return;
            e.Handled = true;
            win.Close();
        };

        win.Content = root;
        return body;
    }

    public static TextBlock SectionLabel(string text, double topMargin = 0) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        FontSize = 12,
        Opacity = 0.85,
        Margin = new Thickness(0, topMargin, 0, 6)
    };

    /// <summary>Crisp crimson-tinted BETA pill badge (WCAG AA contrast in both Obsidian Dark &amp; Warm Paper Light themes).</summary>
    public static Border CreateBetaBadge(bool compact = true, Thickness? margin = null)
    {
        var txt = new TextBlock
        {
            Text = "BETA",
            FontSize = compact ? 8.6 : 9.4,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        txt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazBetaFgBrush");

        var pill = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = compact ? new Thickness(5, 1, 5, 1) : new Thickness(6, 1.5, 6, 1.5),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = margin ?? new Thickness(6, 0, 0, 0),
            ToolTip = "Beta feature — actively refined for complex documents",
            Child = txt
        };
        pill.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBgBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentSoftBorderBrush");
        return pill;
    }

    // -----------------------------------------------------------------------
    // DialogChrome v2 — Modern Card-Based Dialog & Tool UI Design System (D7)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Elevated rounded section card with uniform Swiss Folio surface stepping,
    /// hairline border, optional title/subtitle header, and optional right-aligned badge/control.
    /// </summary>
    public static Border SectionCard(
        string? title,
        string? subtitle,
        UIElement content,
        Thickness? margin = null,
        Thickness? padding = null,
        UIElement? headerRight = null)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = padding ?? new Thickness(14, 11, 14, 12),
            Margin = margin ?? new Thickness(0, 0, 0, 10)
        };
        card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(subtitle) && headerRight is null)
        {
            card.Child = content;
            return card;
        }

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (headerRight is not null)
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerTextStack = new StackPanel();
        if (!string.IsNullOrWhiteSpace(title))
        {
            headerTextStack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12.6,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
        }
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = new TextBlock
            {
                Text = subtitle,
                FontSize = 11.2,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
            headerTextStack.Children.Add(sub);
        }
        Grid.SetColumn(headerTextStack, 0);
        headerGrid.Children.Add(headerTextStack);

        if (headerRight is not null)
        {
            if (headerRight is FrameworkElement fe)
            {
                fe.VerticalAlignment = VerticalAlignment.Center;
                if (fe.Margin == new Thickness(0))
                    fe.Margin = new Thickness(10, 0, 0, 0);
            }
            Grid.SetColumn(headerRight, 1);
            headerGrid.Children.Add(headerRight);
        }

        Grid.SetRow(headerGrid, 0);
        Grid.SetRow(content, 1);
        layout.Children.Add(headerGrid);
        layout.Children.Add(content);
        card.Child = layout;
        return card;
    }

    /// <summary>
    /// Collapsible card for progressive disclosure of secondary / advanced options.
    /// </summary>
    public static Border ExpandableCard(
        string title,
        string? subtitle,
        UIElement content,
        bool isExpanded = false,
        Thickness? margin = null)
    {
        var headerStack = new StackPanel();
        headerStack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.4,
            FontWeight = FontWeights.SemiBold
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = new TextBlock
            {
                Text = subtitle,
                FontSize = 11.0,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1, 0, 0)
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
            headerStack.Children.Add(sub);
        }

        var innerWrap = new Border
        {
            Padding = new Thickness(2, 8, 2, 2),
            Child = content
        };

        var exp = new Expander
        {
            Header = headerStack,
            IsExpanded = isExpanded,
            Content = innerWrap,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0)
        };

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = margin ?? new Thickness(0, 0, 0, 10),
            Child = exp
        };
        card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        return card;
    }

    /// <summary>
    /// Creates an aligned 2-column form grid (fixed label column + star input column) for use inside SectionCard.
    /// </summary>
    public static Grid CreateFormGrid(double labelWidth = 148)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        return g;
    }

    /// <summary>
    /// Appends a single aligned label + control row to a DialogChrome form grid.
    /// </summary>
    public static void AddFormRow(Grid formGrid, string label, UIElement control, double bottomMargin = 8)
    {
        int row = formGrid.RowDefinitions.Count;
        formGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var lbl = new TextBlock
        {
            Text = label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 10, bottomMargin)
        };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        Grid.SetRow(lbl, row);
        Grid.SetColumn(lbl, 0);
        formGrid.Children.Add(lbl);

        if (control is FrameworkElement fe)
        {
            var m = fe.Margin;
            fe.Margin = new Thickness(m.Left, m.Top, m.Right, m.Bottom + bottomMargin);
        }
        Grid.SetRow(control, row);
        Grid.SetColumn(control, 1);
        formGrid.Children.Add(control);
    }

    /// <summary>
    /// Sticky bottom dialog action bar with hairline top divider, optional left secondary actions, and right-aligned CTA group.
    /// </summary>
    public static Border CreateActionBar(UIElement[]? leftItems, UIElement[] rightItems, double topMargin = 10)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (leftItems is { Length: > 0 })
        {
            var leftPanel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            foreach (var item in leftItems)
            {
                if (item is FrameworkElement fe && fe.Margin == new Thickness(0))
                    fe.Margin = new Thickness(0, 0, 8, 0);
                leftPanel.Children.Add(item);
            }
            Grid.SetColumn(leftPanel, 0);
            grid.Children.Add(leftPanel);
        }

        var rightPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        for (int i = 0; i < rightItems.Length; i++)
        {
            var item = rightItems[i];
            if (item is Button btn && btn.IsDefault)
                StylePrimaryButton(btn);
            if (item is FrameworkElement fe && i < rightItems.Length - 1 && fe.Margin == new Thickness(0))
                fe.Margin = new Thickness(0, 0, 8, 0);
            rightPanel.Children.Add(item);
        }
        Grid.SetColumn(rightPanel, 1);
        grid.Children.Add(rightPanel);

        var bar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 10, 0, 0),
            Margin = new Thickness(0, topMargin, 0, 0),
            Child = grid
        };
        bar.SetResourceReference(Border.BorderBrushProperty, "KoraKagazDividerBrush");
        return bar;
    }

    /// <summary>
    /// Applies the Swiss Folio crimson accent primary CTA style to a dialog button.
    /// </summary>
    public static void StylePrimaryButton(Button btn)
    {
        btn.SetResourceReference(FrameworkElement.StyleProperty, "DialogPrimaryCtaButton");
    }

    /// <summary>
    /// Crisp compact pill badge for summary counts, file types, or mode indicators.
    /// </summary>
    public static Border CreateInfoPill(string text, bool accent = false)
        => CreateStatusPill(text, accent ? "accent" : "neutral");

    /// <summary>
    /// Semantic status pill using unified Dark/Light Swiss Folio tokens ("success" | "warning" | "danger" | "accent" | "neutral").
    /// </summary>
    public static Border CreateStatusPill(string text, string tone = "neutral")
    {
        var (bgKey, bdKey, fgKey) = tone.ToLowerInvariant() switch
        {
            "success" => ("KoraKagazSuccessSoftBgBrush", "KoraKagazSuccessSoftBorderBrush", "KoraKagazSuccessBrush"),
            "warning" => ("KoraKagazWarningSoftBgBrush", "KoraKagazWarningSoftBorderBrush", "KoraKagazWarningFgBrush"),
            "danger" => ("KoraKagazDangerSoftBgBrush", "KoraKagazDangerSoftBorderBrush", "KoraKagazDangerFgBrush"),
            "accent" => ("KoraKagazAccentSoftBgBrush", "KoraKagazAccentSoftBorderBrush", "KoraKagazBetaFgBrush"),
            _ => ("KoraKagazWellBrush", "KoraKagazBorderBrush", "KoraKagazTextSecondaryBrush")
        };

        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.0,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);

        var pill = new Border
        {
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = tb
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgKey);
        pill.SetResourceReference(Border.BorderBrushProperty, bdKey);
        return pill;
    }
}

// ===========================================================================
// 1. Merge PDFs Dialog
// ===========================================================================
public sealed class MergeDialog : FluentWindow
{
    private sealed class MergeRow
    {
        public required string DisplayName { get; init; }
        public required string FilePath { get; init; }
        public byte[]? InMemoryBytes { get; init; }
        public string? Password { get; init; }
        public int PageCount { get; init; }
        public string PageRange { get; set; } = "All";
        public string FolderHint => string.IsNullOrEmpty(FilePath) ? "Open document in memory" : (Path.GetDirectoryName(FilePath) ?? FilePath);
        public string PageBadge => $"{PageCount} pg";
        public string RangeBadge => $"Pages: {PageRange}";
        public string Summary => $"{PageCount} page{(PageCount == 1 ? "" : "s")}  •  Pages: {PageRange}";
        public override string ToString() => $"{DisplayName} ({Summary})";
    }

    private sealed class MergePreviewPage
    {
        public required MergeRow SourceRow { get; init; }
        public required int SourcePageIndex { get; init; }
        public int RotationDelta { get; set; }
        public BitmapSource? Thumbnail { get; set; }
    }

    private readonly ObservableCollection<MergeRow> _items = [];
    private readonly List<MergePreviewPage> _previewPages = [];
    private readonly ListBox _listBox;
    private readonly TextBox _rangeBox;
    private readonly TextBlock _mergeSummaryText;
    private readonly Grid _filesViewGrid;
    private readonly DockPanel _previewViewPanel;
    private readonly WrapPanel _previewCardsPanel;
    private readonly ToggleButton _previewToggleBtn;
    private readonly TextBlock _previewStatusText;
    private int _selectedPreviewIdx = -1;
    private int _dragPreviewIdx = -1;
    private Point _dragPreviewStartPt;
    private bool _previewDirty = true;
    private bool _previewCustomized;
    private bool _isClosed;
    private CancellationTokenSource? _thumbCts;
    private readonly IReadOnlyList<(string Name, string Path, byte[] Bytes, string? Password, int Pages)> _openTabs;

    public List<MergeSource> ResultSources { get; } = [];
    public List<MergePageSpec>? ResultPagePlan { get; private set; }

    public MergeDialog(IReadOnlyList<(string Name, string Path, byte[] Bytes, string? Password, int Pages)> openTabs)
    {
        _openTabs = openTabs;
        Grid body = DialogChrome.CreateShell(this, "Merge PDFs — Stack & Arrange", 900, 680, resizable: true);
        body.MinWidth = 680;
        body.MinHeight = 500;
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        var addFilesBtn = new Button { Content = "+ Add PDFs...", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 6, 4) };
        addFilesBtn.Click += (_, _) => AddFiles();
        topBar.Children.Add(addFilesBtn);

        if (_openTabs.Count > 0)
        {
            var addOpenBtn = new Button { Content = $"Add Open Tabs ({_openTabs.Count})", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 6, 4) };
            addOpenBtn.Click += (_, _) => AddOpenTabs();
            topBar.Children.Add(addOpenBtn);
        }

        var upBtn = new Button { Content = "Move Up", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 6, 4) };
        upBtn.Click += (_, _) => MoveSelected(-1);
        var downBtn = new Button { Content = "Move Down", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 6, 4) };
        downBtn.Click += (_, _) => MoveSelected(1);
        var remBtn = new Button { Content = "Remove", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 10, 4) };
        remBtn.Click += (_, _) => RemoveSelected();

        _previewToggleBtn = new ToggleButton
        {
            Content = "Preview & Arrange Pages",
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 0, 4),
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Visual thumbnail grid to reorder, rotate, or delete individual pages before merging"
        };
        _previewToggleBtn.Checked += (_, _) => ShowPreviewMode(true);
        _previewToggleBtn.Unchecked += (_, _) => ShowPreviewMode(false);

        topBar.Children.Add(upBtn);
        topBar.Children.Add(downBtn);
        topBar.Children.Add(remBtn);
        topBar.Children.Add(_previewToggleBtn);
        Grid.SetRow(topBar, 0);
        body.Children.Add(topBar);

        _filesViewGrid = new Grid();
        _listBox = new ListBox
        {
            ItemsSource = _items,
            AllowDrop = true,
            MinHeight = 260,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Tag = "Drop PDF files here or click '+ Add PDFs...' • Drag rows up/down to reorder"
        };
        _listBox.ItemTemplate = BuildMergeRowTemplate();
        ListBoxDragReorderBehavior.Attach(
            _listBox,
            _items,
            onReordered: () =>
            {
                _previewDirty = true;
                _previewCustomized = false;
                UpdateMergeSummary();
            },
            onExternalFilesDropped: files =>
            {
                foreach (string f in files)
                {
                    if (f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        TryAddFile(f);
                }
            });
        _listBox.SelectionChanged += (_, _) => SyncRangeBox();
        _listBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Delete) { e.Handled = true; RemoveSelected(); } };
        _filesViewGrid.Children.Add(_listBox);
        Grid.SetRow(_filesViewGrid, 1);
        body.Children.Add(_filesViewGrid);

        _previewViewPanel = new DockPanel { Visibility = Visibility.Collapsed };
        var previewBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var pLeft = new Button { Content = "← Move Left", Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 6, 0) };
        pLeft.Click += (_, _) => MoveSelectedPreview(-1);
        var pRight = new Button { Content = "Move Right →", Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 6, 0) };
        pRight.Click += (_, _) => MoveSelectedPreview(1);
        var pRot = new Button { Content = "Rotate 90°", Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 6, 0) };
        pRot.Click += (_, _) => RotateSelectedPreview(90);
        var pDel = new Button { Content = "Delete Page", Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(0, 0, 10, 0) };
        pDel.Click += (_, _) => DeleteSelectedPreview();
        _previewStatusText = new TextBlock { Text = "Drag cards or use buttons to arrange pages", FontSize = 11.5, Opacity = 0.76, VerticalAlignment = VerticalAlignment.Center };
        previewBar.Children.Add(pLeft);
        previewBar.Children.Add(pRight);
        previewBar.Children.Add(pRot);
        previewBar.Children.Add(pDel);
        previewBar.Children.Add(_previewStatusText);
        DockPanel.SetDock(previewBar, Dock.Top);
        _previewViewPanel.Children.Add(previewBar);

        _previewCardsPanel = new WrapPanel { Margin = new Thickness(4) };
        _previewCardsPanel.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragPreviewIdx < 0 || _dragPreviewIdx >= _previewPages.Count) return;
            if ((e.GetPosition(_previewCardsPanel) - _dragPreviewStartPt).Length < 6.0) return;
            int dragIdx = _dragPreviewIdx;
            _dragPreviewIdx = -1;
            DragDrop.DoDragDrop(_previewCardsPanel, dragIdx, DragDropEffects.Move);
        };
        _previewCardsPanel.PreviewMouseLeftButtonUp += (_, _) => _dragPreviewIdx = -1;
        var previewScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _previewCardsPanel };
        _previewViewPanel.Children.Add(previewScroll);
        Grid.SetRow(_previewViewPanel, 1);
        body.Children.Add(_previewViewPanel);

        var rangeRow = new DockPanel { Margin = new Thickness(0, 12, 0, 14) };
        var rangeLbl = new TextBlock { Text = "Pages for selected file (All or 1-3, 5):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        DockPanel.SetDock(rangeLbl, Dock.Left);
        _rangeBox = new TextBox { Text = "All", IsEnabled = false };
        _rangeBox.LostFocus += (_, _) => CommitRangeEdit();
        _rangeBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) CommitRangeEdit(); };
        rangeRow.Children.Add(rangeLbl);
        rangeRow.Children.Add(_rangeBox);
        Grid.SetRow(rangeRow, 2);
        body.Children.Add(rangeRow);

        Closed += (_, _) => { _isClosed = true; _thumbCts?.Cancel(); _thumbCts?.Dispose(); _thumbCts = null; };

        _mergeSummaryText = new TextBlock
        {
            Text = "Output: 0 files",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _mergeSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 6, 16, 6) };
        var mergeBtn = new Button { Content = "Merge PDFs", IsDefault = true, Padding = new Thickness(18, 6, 18, 6), FontWeight = FontWeights.SemiBold };
        mergeBtn.Click += (_, _) => ConfirmMerge();

        Border actionBar = DialogChrome.CreateActionBar([_mergeSummaryText], [cancelBtn, mergeBtn]);
        Grid.SetRow(actionBar, 3);
        body.Children.Add(actionBar);
        _items.CollectionChanged += (_, _) => { _previewDirty = true; _previewCustomized = false; UpdateMergeSummary(); if (_previewToggleBtn.IsChecked == true) RebuildPreviewGrid(); };

        if (_openTabs.Count >= 1)
            AddOpenTabs();
    }

    private static DataTemplate BuildMergeRowTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        var c0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c0.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        var c1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c2 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c2.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var cGrip = new FrameworkElementFactory(typeof(ColumnDefinition));
        cGrip.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        grid.AppendChild(cGrip);
        grid.AppendChild(c0);
        grid.AppendChild(c1);
        grid.AppendChild(c2);

        var grip = ListBoxDragReorderBehavior.BuildDragGripFactory();
        grip.SetValue(Grid.ColumnProperty, 0);
        grid.AppendChild(grip);

        var textStack = new FrameworkElementFactory(typeof(StackPanel));
        textStack.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        textStack.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 10, 2));
        textStack.SetValue(Grid.ColumnProperty, 1);

        var nameTxt = new FrameworkElementFactory(typeof(TextBlock));
        nameTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(MergeRow.DisplayName)));
        nameTxt.SetValue(TextBlock.FontSizeProperty, 12.2);
        nameTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        nameTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        textStack.AppendChild(nameTxt);

        var pathTxt = new FrameworkElementFactory(typeof(TextBlock));
        pathTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(MergeRow.FolderHint)));
        pathTxt.SetValue(TextBlock.FontSizeProperty, 10.6);
        pathTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        pathTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        textStack.AppendChild(pathTxt);
        grid.AppendChild(textStack);

        var rangePill = new FrameworkElementFactory(typeof(Border));
        rangePill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        rangePill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        rangePill.SetValue(Border.PaddingProperty, new Thickness(6, 2, 6, 2));
        rangePill.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        rangePill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        rangePill.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        rangePill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        rangePill.SetValue(Grid.ColumnProperty, 2);

        var rangeTxt = new FrameworkElementFactory(typeof(TextBlock));
        rangeTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(MergeRow.RangeBadge)));
        rangeTxt.SetValue(TextBlock.FontSizeProperty, 10.6);
        rangeTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        rangePill.AppendChild(rangeTxt);
        grid.AppendChild(rangePill);

        var pgPill = new FrameworkElementFactory(typeof(Border));
        pgPill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        pgPill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        pgPill.SetValue(Border.PaddingProperty, new Thickness(6, 2, 6, 2));
        pgPill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        pgPill.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBgBrush");
        pgPill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentSoftBorderBrush");
        pgPill.SetValue(Grid.ColumnProperty, 3);

        var pgTxt = new FrameworkElementFactory(typeof(TextBlock));
        pgTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(MergeRow.PageBadge)));
        pgTxt.SetValue(TextBlock.FontSizeProperty, 10.6);
        pgTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        pgTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazBetaFgBrush");
        pgPill.AppendChild(pgTxt);
        grid.AppendChild(pgPill);

        return new DataTemplate { VisualTree = grid };
    }

    private void CommitRangeEdit()
    {
        if (_listBox.SelectedItem is MergeRow row)
        {
            row.PageRange = string.IsNullOrWhiteSpace(_rangeBox.Text) ? "All" : _rangeBox.Text.Trim();
            int sel = _listBox.SelectedIndex;
            _listBox.Items.Refresh();
            _listBox.SelectedIndex = sel;
            _previewDirty = true;
            _previewCustomized = false;
            UpdateMergeSummary();
        }
    }

    private void UpdateMergeSummary()
    {
        if (_items.Count == 0)
        {
            _mergeSummaryText.Text = "Add 2 or more PDFs to merge";
            return;
        }
        int totalPages = 0;
        long totalBytes = 0;
        bool hasRangeErr = false;
        foreach (MergeRow r in _items)
        {
            totalBytes += r.InMemoryBytes?.LongLength ?? 0;
            try
            {
                totalPages += string.IsNullOrWhiteSpace(r.PageRange) || r.PageRange.Equals("All", StringComparison.OrdinalIgnoreCase)
                    ? r.PageCount
                    : PdfOperations.ParsePageRanges(r.PageRange, r.PageCount).Count;
            }
            catch
            {
                hasRangeErr = true;
            }
        }
        if (_previewCustomized)
        {
            _mergeSummaryText.Text = $"Output: {_items.Count} file(s) • {_previewPages.Count} page{(_previewPages.Count == 1 ? "" : "s")} (arranged) • ~{PdfOperations.FormatSizeShort(totalBytes)}";
            return;
        }
        _mergeSummaryText.Text = hasRangeErr
            ? $"{_items.Count} file(s) • check page range syntax"
            : $"Output: {_items.Count} file(s) • {totalPages} pages • ~{PdfOperations.FormatSizeShort(totalBytes)}";
    }

    private void AddOpenTabs()
    {
        foreach (var t in _openTabs)
        {
            if (_items.Any(r => r.InMemoryBytes is not null && string.Equals(r.FilePath, t.Path, StringComparison.OrdinalIgnoreCase)))
                continue;
            _items.Add(new MergeRow
            {
                DisplayName = t.Name,
                FilePath = t.Path,
                InMemoryBytes = t.Bytes,
                Password = t.Password,
                PageCount = t.Pages
            });
        }
        if (_listBox.SelectedIndex < 0 && _items.Count > 0) _listBox.SelectedIndex = 0;
    }

    private void AddFiles()
    {
        var dlg = new OpenFileDialog { Filter = "PDF Documents (*.pdf)|*.pdf", Multiselect = true };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (dlg.ShowDialog(this) != true) return;
        if (dlg.FileNames.Length > 0) DialogPathMemory.RememberOpenPath(dlg.FileNames[0]);
        foreach (string f in dlg.FileNames)
            TryAddFile(f);
    }

    private void TryAddFile(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            string? pwd = null;
            int pages;
            while (true)
            {
                try
                {
                    using var eng = PdfEngine.OpenBytes(bytes, path, Path.GetFileName(path), pwd);
                    pages = eng.PageCount;
                    break;
                }
                catch (PdfPasswordRequiredException)
                {
                    var pdlg = new PasswordDialog(Path.GetFileName(path)) { Owner = this };
                    if (pdlg.ShowDialog() != true) return;
                    pwd = pdlg.EnteredPassword;
                }
            }
            _items.Add(new MergeRow
            {
                DisplayName = Path.GetFileName(path),
                FilePath = path,
                InMemoryBytes = bytes,
                Password = pwd,
                PageCount = pages
            });
            _listBox.SelectedIndex = _items.Count - 1;
        }
        catch (Exception ex)
        {
            AppLogger.Error("MergeDialog", $"Failed to add '{path}'", ex);
            MessageBox.Show(this, ex.Message, "Could Not Add PDF", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void MoveSelected(int delta)
    {
        int i = _listBox.SelectedIndex;
        int target = i + delta;
        if (i < 0 || target < 0 || target >= _items.Count) return;
        _items.Move(i, target);
        _listBox.SelectedIndex = target;
    }

    private void RemoveSelected()
    {
        int i = _listBox.SelectedIndex;
        if (i < 0) return;
        _items.RemoveAt(i);
        if (_items.Count > 0) _listBox.SelectedIndex = Math.Min(i, _items.Count - 1);
    }

    private void SyncRangeBox()
    {
        if (_listBox.SelectedItem is MergeRow row)
        {
            _rangeBox.IsEnabled = true;
            _rangeBox.Text = row.PageRange;
        }
        else
        {
            _rangeBox.IsEnabled = false;
            _rangeBox.Text = "All";
        }
    }

    private void ShowPreviewMode(bool show)
    {
        CommitRangeEdit();
        _filesViewGrid.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        _previewViewPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show && _previewDirty)
            RebuildPreviewGrid();
    }

    private void RebuildPreviewGrid()
    {
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = new CancellationTokenSource();
        CancellationToken ct = _thumbCts.Token;

        _previewPages.Clear();
        _selectedPreviewIdx = -1;
        foreach (MergeRow row in _items)
        {
            List<int> indices;
            try { indices = PdfOperations.ParsePageRanges(row.PageRange, row.PageCount); }
            catch { indices = Enumerable.Range(0, row.PageCount).ToList(); }
            foreach (int pIdx in indices)
                _previewPages.Add(new MergePreviewPage { SourceRow = row, SourcePageIndex = pIdx });
        }
        _previewDirty = false;
        RenderPreviewCards();
        _ = LoadPreviewThumbnailsAsync(ct);
    }

    private void RenderPreviewCards()
    {
        _previewCardsPanel.Children.Clear();
        var palette = new[]
        {
            Color.FromRgb(228, 69, 43), Color.FromRgb(42, 132, 255), Color.FromRgb(30, 142, 78),
            Color.FromRgb(142, 68, 173), Color.FromRgb(211, 84, 0), Color.FromRgb(22, 160, 133)
        };
        for (int i = 0; i < _previewPages.Count; i++)
        {
            int idx = i;
            MergePreviewPage pg = _previewPages[i];
            int srcIdx = Math.Max(0, _items.IndexOf(pg.SourceRow));
            Color badgeColor = palette[srcIdx % palette.Length];
            bool selected = idx == _selectedPreviewIdx;

            var card = new Border
            {
                Width = 116,
                Margin = new Thickness(5),
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(selected ? 2 : 1),
                BorderBrush = selected ? new SolidColorBrush(badgeColor) : (TryFindResource("CardStrokeColorDefaultBrush") as Brush ?? Brushes.Gray),
                Background = TryFindResource("SolidBackgroundFillColorSecondaryBrush") as Brush ?? Brushes.Transparent,
                AllowDrop = true,
                Cursor = System.Windows.Input.Cursors.Hand
            };
            card.Tag = badgeColor;
            card.MouseLeftButtonDown += (_, e) =>
            {
                _selectedPreviewIdx = idx;
                _dragPreviewIdx = e.ClickCount == 1 ? idx : -1;
                _dragPreviewStartPt = e.GetPosition(_previewCardsPanel);
                HighlightSelectedPreviewCard();
            };
            card.Drop += (_, e) =>
            {
                if (e.Data.GetDataPresent(typeof(int)) && e.Data.GetData(typeof(int)) is int fromIdx && fromIdx != idx && fromIdx >= 0 && fromIdx < _previewPages.Count)
                {
                    MergePreviewPage moved = _previewPages[fromIdx];
                    _previewPages.RemoveAt(fromIdx);
                    _previewPages.Insert(idx, moved);
                    _selectedPreviewIdx = idx;
                    _previewCustomized = true;
                    RenderPreviewCards();
                    UpdateMergeSummary();
                }
            };

            var st = new StackPanel();
            var thumbHost = new Border
            {
                Width = 98,
                Height = 128,
                Background = Brushes.White,
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            if (pg.Thumbnail is not null)
            {
                var im = new Image
                {
                    Source = pg.Thumbnail,
                    Stretch = Stretch.Uniform,
                    LayoutTransform = pg.RotationDelta != 0 ? new RotateTransform(pg.RotationDelta) : Transform.Identity
                };
                RenderOptions.SetBitmapScalingMode(im, BitmapScalingMode.HighQuality);
                thumbHost.Child = im;
            }
            else
            {
                thumbHost.Child = new TextBlock { Text = $"P{pg.SourcePageIndex + 1}", Foreground = Brushes.DimGray, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
            }
            st.Children.Add(thumbHost);

            var lblRow = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
            var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(badgeColor), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(dot, Dock.Left);
            lblRow.Children.Add(dot);
            string rotTag = pg.RotationDelta != 0 ? $" ({pg.RotationDelta}°)" : "";
            lblRow.Children.Add(new TextBlock
            {
                Text = $"{idx + 1}. {Path.GetFileNameWithoutExtension(pg.SourceRow.DisplayName)} p{pg.SourcePageIndex + 1}{rotTag}",
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = $"{pg.SourceRow.DisplayName} — Page {pg.SourcePageIndex + 1}{rotTag}"
            });
            st.Children.Add(lblRow);
            card.Child = st;
            _previewCardsPanel.Children.Add(card);
        }
        _previewStatusText.Text = $"{_previewPages.Count} page(s) in merged output — drag cards to reorder";
    }

    private void HighlightSelectedPreviewCard()
    {
        Brush normalBorder = TryFindResource("CardStrokeColorDefaultBrush") as Brush ?? Brushes.Gray;
        for (int i = 0; i < _previewCardsPanel.Children.Count; i++)
        {
            if (_previewCardsPanel.Children[i] is not Border b) continue;
            bool sel = i == _selectedPreviewIdx;
            b.BorderThickness = new Thickness(sel ? 2 : 1);
            b.BorderBrush = (sel && b.Tag is Color c) ? new SolidColorBrush(c) : normalBorder;
        }
    }

    private async Task LoadPreviewThumbnailsAsync(CancellationToken ct)
    {
        var groups = _previewPages.GroupBy(p => p.SourceRow).ToList();
        foreach (var grp in groups)
        {
            if (ct.IsCancellationRequested) return;
            MergeRow row = grp.Key;
            var pages = grp.ToList();
            try
            {
                await Task.Run(() =>
                {
                    byte[] bytes = row.InMemoryBytes ?? File.ReadAllBytes(row.FilePath);
                    using var eng = PdfEngine.OpenBytes(bytes, row.FilePath, row.DisplayName, row.Password);
                    foreach (MergePreviewPage pg in pages)
                    {
                        if (ct.IsCancellationRequested) return;
                        if (pg.SourcePageIndex < 0 || pg.SourcePageIndex >= eng.PageCount) continue;
                        PdfPageSize sz = eng.PageSizes[pg.SourcePageIndex];
                        double scale = 128.0 / Math.Max(1.0, Math.Max(sz.WidthPt, sz.HeightPt));
                        int tw = Math.Max(32, (int)Math.Round(sz.WidthPt * scale));
                        int th = Math.Max(32, (int)Math.Round(sz.HeightPt * scale));
                        pg.Thumbnail = eng.RenderPage(pg.SourcePageIndex, tw, th, 0, 96.0, forPrint: false, lcdText: false);
                    }
                }, ct);
                if (!_isClosed && !ct.IsCancellationRequested)
                    Dispatcher.Invoke(RenderPreviewCards);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { AppLogger.Warn("MergeDialog", $"Preview thumbnail skipped for '{row.DisplayName}'", ex.Message); }
        }
    }

    private void MoveSelectedPreview(int delta)
    {
        int target = _selectedPreviewIdx + delta;
        if (_selectedPreviewIdx < 0 || target < 0 || target >= _previewPages.Count) return;
        MergePreviewPage pg = _previewPages[_selectedPreviewIdx];
        _previewPages.RemoveAt(_selectedPreviewIdx);
        _previewPages.Insert(target, pg);
        _selectedPreviewIdx = target;
        _previewCustomized = true;
        RenderPreviewCards();
    }

    private void RotateSelectedPreview(int deltaDeg)
    {
        if (_selectedPreviewIdx < 0 || _selectedPreviewIdx >= _previewPages.Count) return;
        _previewPages[_selectedPreviewIdx].RotationDelta = (_previewPages[_selectedPreviewIdx].RotationDelta + deltaDeg + 360) % 360;
        _previewCustomized = true;
        RenderPreviewCards();
    }

    private void DeleteSelectedPreview()
    {
        if (_selectedPreviewIdx < 0 || _selectedPreviewIdx >= _previewPages.Count) return;
        _previewPages.RemoveAt(_selectedPreviewIdx);
        if (_selectedPreviewIdx >= _previewPages.Count) _selectedPreviewIdx = _previewPages.Count - 1;
        _previewCustomized = true;
        RenderPreviewCards();
        UpdateMergeSummary();
    }

    private void ConfirmMerge()
    {
        CommitRangeEdit();
        if (_items.Count < 1)
        {
            MessageBox.Show(this, "Add at least one PDF file to merge.", "Merge PDFs", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ResultSources.Clear();
        ResultPagePlan = null;
        try
        {
            var rowToIdx = new Dictionary<MergeRow, int>();
            for (int i = 0; i < _items.Count; i++)
            {
                MergeRow row = _items[i];
                rowToIdx[row] = i;
                byte[] bytes = row.InMemoryBytes ?? File.ReadAllBytes(row.FilePath);
                _ = PdfOperations.ParsePageRanges(row.PageRange, row.PageCount);
                ResultSources.Add(new MergeSource(row.DisplayName, bytes, row.Password, row.PageRange));
            }
            if (_previewCustomized)
            {
                if (_previewPages.Count == 0)
                {
                    MessageBox.Show(this, "At least one page must remain in the preview to merge.", "Merge PDFs", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                ResultPagePlan = _previewPages
                    .Where(p => rowToIdx.ContainsKey(p.SourceRow))
                    .Select(p => new MergePageSpec(rowToIdx[p.SourceRow], p.SourcePageIndex, p.RotationDelta))
                    .ToList();
            }
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Invalid Page Range", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

// ===========================================================================
// 2. Split PDF Dialog (SizeToContent = Height so never clipped at any DPI)
// ===========================================================================
public enum SplitMode { ByRanges, EveryNPages, ByMaxSizeMb }

public sealed class SplitDialog : FluentWindow
{
    private static readonly Color[] ChunkPalette =
    [
        Color.FromRgb(42, 132, 255),
        Color.FromRgb(30, 142, 78),
        Color.FromRgb(230, 126, 34),
        Color.FromRgb(142, 68, 173),
        Color.FromRgb(229, 57, 53),
        Color.FromRgb(0, 151, 167)
    ];

    private readonly RadioButton _rbRanges;
    private readonly RadioButton _rbEveryN;
    private readonly RadioButton _rbMaxSize;
    private readonly TextBox _rangesBox;
    private readonly TextBox _everyNBox;
    private readonly TextBox _maxMbBox;
    private readonly Grid _timelineBar;
    private readonly WrapPanel _chunksWrap;
    private readonly TextBlock _previewSummaryText;
    private readonly int _totalPages;
    private readonly long _fileBytes;
    private readonly PdfEngine? _engine;
    private CancellationTokenSource? _previewCts;
    private bool _isClosed;
    private Task _activePreviewTask = Task.CompletedTask;

    public SplitMode SelectedMode { get; private set; }
    public string RangeExpression { get; private set; } = string.Empty;
    public int PagesPerChunk { get; private set; } = 1;
    public double MaxSizeMb { get; private set; } = 2.0;

    public SplitDialog(string fileName, int totalPages, long fileBytes, PdfEngine? engine = null)
    {
        _totalPages = totalPages;
        _fileBytes = fileBytes;
        _engine = engine;
        Grid body = DialogChrome.CreateShell(this, "Split PDF", 580);

        var stack = new StackPanel();
        var modeStack = new StackPanel();

        _rbRanges = new RadioButton { Content = "Split by page ranges (one PDF per range)", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        _rangesBox = new TextBox { Text = totalPages > 1 ? $"1-{totalPages / 2}, {totalPages / 2 + 1}-{totalPages}" : "1", Margin = new Thickness(24, 0, 0, 10) };
        _rangesBox.GotKeyboardFocus += (_, _) => _rbRanges.IsChecked = true;

        _rbEveryN = new RadioButton { Content = "Split every N pages", Margin = new Thickness(0, 0, 0, 6) };
        _everyNBox = new TextBox { Text = Math.Max(1, Math.Min(25, Math.Max(1, totalPages / 3))).ToString(), Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(24, 0, 0, 10) };
        _everyNBox.GotKeyboardFocus += (_, _) => _rbEveryN.IsChecked = true;

        _rbMaxSize = new RadioButton { Content = "Split by target max file size (MB)", Margin = new Thickness(0, 0, 0, 6) };
        _maxMbBox = new TextBox { Text = "2.0", Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(24, 0, 0, 2) };
        _maxMbBox.GotKeyboardFocus += (_, _) => _rbMaxSize.IsChecked = true;

        modeStack.Children.Add(_rbRanges);
        modeStack.Children.Add(_rangesBox);
        modeStack.Children.Add(_rbEveryN);
        modeStack.Children.Add(_everyNBox);
        modeStack.Children.Add(_rbMaxSize);
        modeStack.Children.Add(_maxMbBox);

        stack.Children.Add(DialogChrome.SectionCard(
            "Split Method",
            $"{fileName} — {totalPages} pages ({fileBytes / (1024.0 * 1024.0):0.00} MB)",
            modeStack));

        // Live Visual Chunk Markers & Proportional Cut Timeline
        var previewStack = new StackPanel();
        _previewSummaryText = new TextBlock
        {
            Text = "Calculating split preview...",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6),
            TextWrapping = TextWrapping.Wrap
        };
        previewStack.Children.Add(_previewSummaryText);

        var timelineHost = new Border
        {
            Height = 12,
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 0, 8)
        };
        timelineHost.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        _timelineBar = new Grid();
        timelineHost.Child = _timelineBar;
        previewStack.Children.Add(timelineHost);

        var chipsScroll = new ScrollViewer
        {
            MaxHeight = 96,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        _chunksWrap = new WrapPanel();
        chipsScroll.Content = _chunksWrap;
        previewStack.Children.Add(chipsScroll);

        stack.Children.Add(DialogChrome.SectionCard("Output Preview", null, previewStack, margin: new Thickness(0, 0, 0, 2)));

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 6, 16, 6) };
        var okBtn = new Button { Content = "Choose Output Folder & Split...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        okBtn.Click += (_, _) => Confirm();
        stack.Children.Add(DialogChrome.CreateActionBar(null, [cancelBtn, okBtn]));

        body.Children.Add(stack);

        _rbRanges.Checked += (_, _) => TriggerPreviewRefresh();
        _rbEveryN.Checked += (_, _) => TriggerPreviewRefresh();
        _rbMaxSize.Checked += (_, _) => TriggerPreviewRefresh();
        _rangesBox.TextChanged += (_, _) => { if (_rbRanges.IsChecked == true) TriggerPreviewRefresh(); };
        _everyNBox.TextChanged += (_, _) => { if (_rbEveryN.IsChecked == true) TriggerPreviewRefresh(); };
        _maxMbBox.TextChanged += (_, _) => { if (_rbMaxSize.IsChecked == true) TriggerPreviewRefresh(); };
        Loaded += (_, _) => TriggerPreviewRefresh();
        Closed += (_, _) => { _isClosed = true; _previewCts?.Cancel(); _previewCts?.Dispose(); _previewCts = null; };
    }

    private void TriggerPreviewRefresh()
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        CancellationToken ct = _previewCts.Token;

        SplitMode mode = _rbRanges.IsChecked == true ? SplitMode.ByRanges
                       : _rbEveryN.IsChecked == true ? SplitMode.EveryNPages
                       : SplitMode.ByMaxSizeMb;
        string rangeExpr = _rangesBox.Text;
        string everyTxt = _everyNBox.Text.Trim();
        string maxTxt = _maxMbBox.Text.Trim();

        _activePreviewTask = RefreshPreviewAsync(mode, rangeExpr, everyTxt, maxTxt, ct);
    }

    private async Task RefreshPreviewAsync(SplitMode mode, string rangeExpr, string everyTxt, string maxTxt, CancellationToken ct)
    {
        try
        {
            int everyN = 1;
            double maxMb = 2.0;
            if (mode == SplitMode.EveryNPages && (!int.TryParse(everyTxt, out everyN) || everyN < 1))
            {
                RenderPreviewError("Enter a positive whole number for pages per chunk.");
                return;
            }
            if (mode == SplitMode.ByMaxSizeMb && (!double.TryParse(maxTxt, NumberStyles.Float, CultureInfo.InvariantCulture, out maxMb) || maxMb < 0.05))
            {
                RenderPreviewError("Enter a valid target size in MB (at least 0.05).");
                return;
            }

            if (mode == SplitMode.ByMaxSizeMb && _engine is not null)
                _previewSummaryText.Text = "Calculating exact size-based split chunks...";

            List<SplitChunkPreview> chunks = await Task.Run(() =>
                PdfOperations.BuildSplitPreview(_totalPages, _fileBytes, mode, rangeExpr, everyN, maxMb, _engine), ct);

            if (_isClosed || ct.IsCancellationRequested) return;
            RenderChunks(chunks);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            if (!_isClosed && !ct.IsCancellationRequested)
                RenderPreviewError(ex.Message);
        }
    }

    private void RenderPreviewError(string msg)
    {
        _previewSummaryText.Text = $"Preview: {msg}";
        _timelineBar.Children.Clear();
        _timelineBar.ColumnDefinitions.Clear();
        _chunksWrap.Children.Clear();
    }

    private void RenderChunks(List<SplitChunkPreview> chunks)
    {
        _timelineBar.Children.Clear();
        _timelineBar.ColumnDefinitions.Clear();
        _chunksWrap.Children.Clear();

        if (chunks.Count == 0)
        {
            _previewSummaryText.Text = "No output chunks defined yet.";
            return;
        }

        int totalOutPages = chunks.Sum(c => c.PageCount);
        bool exact = chunks[0].IsExactSize;
        _previewSummaryText.Text = $"Output Preview: {chunks.Count} PDF file{(chunks.Count == 1 ? "" : "s")} ({totalOutPages} page{(totalOutPages == 1 ? "" : "s")}) {(exact ? "• exact sizes" : "• estimated sizes")}";

        // Proportional color-coded timeline strip (up to 40 segments cleanly)
        int segCap = Math.Min(chunks.Count, 40);
        for (int i = 0; i < segCap; i++)
        {
            SplitChunkPreview c = chunks[i];
            _timelineBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(1, c.PageCount), GridUnitType.Star) });
            Color col = ChunkPalette[i % ChunkPalette.Length];
            var seg = new Border
            {
                Background = new SolidColorBrush(col),
                Margin = new Thickness(i > 0 ? 1.5 : 0, 0, 0, 0),
                ToolTip = $"Part {c.PartNumber}: {c.Label} ({c.PageCount} pg, {(c.IsExactSize ? "" : "~")}{PdfOperations.FormatSizeShort(c.EstimatedBytes)})"
            };
            Grid.SetColumn(seg, i);
            _timelineBar.Children.Add(seg);
        }

        // Visual chunk marker chips (cap at 12 visible chips + overflow badge so 120x1 splits stay compact)
        int chipCap = Math.Min(chunks.Count, 12);
        for (int i = 0; i < chipCap; i++)
        {
            SplitChunkPreview c = chunks[i];
            Color col = ChunkPalette[i % ChunkPalette.Length];
            var chip = new Border
            {
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(7, 3, 7, 3),
                Margin = new Thickness(0, 0, 6, 5)
            };
            chip.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
            chip.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = new SolidColorBrush(col),
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            string sizePrefix = c.IsExactSize ? "" : "~";
            row.Children.Add(new TextBlock
            {
                Text = $"Part {c.PartNumber}: {c.Label} ({c.PageCount}p, {sizePrefix}{PdfOperations.FormatSizeShort(c.EstimatedBytes)})",
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            });
            chip.Child = row;
            _chunksWrap.Children.Add(chip);
        }

        if (chunks.Count > chipCap)
        {
            var more = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 3, 7, 3),
                Margin = new Thickness(0, 0, 0, 5)
            };
            more.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
            more.Child = new TextBlock { Text = $"+{chunks.Count - chipCap} more files", FontSize = 11.5, Opacity = 0.78 };
            _chunksWrap.Children.Add(more);
        }
    }

    internal async Task WaitForPreviewAsync()
    {
        if (_activePreviewTask.IsCompleted && _chunksWrap.Children.Count == 0)
            TriggerPreviewRefresh();
        try { await _activePreviewTask; } catch (OperationCanceledException) { /* Expected cancellation during teardown */ } catch (Exception) { /* Superseded preview task */ }
    }

    private void Confirm()
    {
        try
        {
            if (_rbRanges.IsChecked == true)
            {
                _ = PdfOperations.ParseRangeGroups(_rangesBox.Text, _totalPages);
                SelectedMode = SplitMode.ByRanges;
                RangeExpression = _rangesBox.Text.Trim();
            }
            else if (_rbEveryN.IsChecked == true)
            {
                if (!int.TryParse(_everyNBox.Text.Trim(), out int n) || n < 1)
                    throw new FormatException("Enter a valid positive integer for pages per chunk.");
                SelectedMode = SplitMode.EveryNPages;
                PagesPerChunk = n;
            }
            else
            {
                if (!double.TryParse(_maxMbBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb) || mb < 0.05)
                    throw new FormatException("Enter a valid size in MB (at least 0.05 MB).");
                SelectedMode = SplitMode.ByMaxSizeMb;
                MaxSizeMb = mb;
            }
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Split Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

// ===========================================================================
// 3. Compress PDF Dialog
// ===========================================================================
public enum CompressPreset { Lossless, Balanced150Dpi, Smallest110Dpi, TargetSizeMb }

public sealed class CompressDialog : FluentWindow
{
    private readonly RadioButton _rbLossless;
    private readonly RadioButton _rbBalanced;
    private readonly RadioButton _rbSmallest;
    private readonly RadioButton _rbTarget;
    private readonly TextBox _targetMbBox;
    private readonly WrapPanel _targetRow;
    private readonly PdfEngine? _engine;
    private int _previewPageIndex;
    private bool _loupeMode;
    private CompressionPreview? _lastPreview;
    private TextBlock? _previewPageLabel;
    private TextBlock? _origCaption;
    private TextBlock? _compCaption;
    private readonly Image? _origImg;
    private readonly Image? _compImg;
    private readonly ToggleButton? _fullModeBtn;
    private readonly ToggleButton? _loupeModeBtn;
    private readonly TextBlock? _previewStatusText;
    private CancellationTokenSource? _previewCts;
    private bool _isClosed;
    private Task _activePreviewTask = Task.CompletedTask;

    public CompressPreset SelectedPreset { get; private set; } = CompressPreset.Balanced150Dpi;
    public double TargetSizeMb { get; private set; } = 5.0;

    public CompressDialog(string fileName, long fileBytes, PdfEngine? engine = null, int previewPageIndex = 0)
    {
        _engine = engine;
        _previewPageIndex = previewPageIndex;

        Grid body = DialogChrome.CreateShell(this, "Compress PDF", engine is not null ? 740 : 540);
        var stack = new StackPanel();

        var modeStack = new StackPanel();
        _rbLossless = new RadioButton
        {
            Content = "Lossless — Structural compaction only (zero quality loss, never inflates size)",
            Margin = new Thickness(0, 0, 0, 4)
        };
        _rbBalanced = new RadioButton
        {
            Content = "Recommended — High visual quality with crisp vector text & smart image optimization",
            IsChecked = true,
            Margin = new Thickness(0, 0, 0, 4)
        };
        _rbSmallest = new RadioButton
        {
            Content = "Extreme — Maximum safe reduction for email & strict portals",
            Margin = new Thickness(0, 0, 0, 4)
        };
        _rbTarget = new RadioButton
        {
            Content = "Fit under target size — Auto-solve highest quality that fits in 1 PDF",
            Margin = new Thickness(0, 0, 0, 3)
        };

        double suggestedMb = fileBytes > 5L * 1024 * 1024 ? 5.0 : fileBytes > 2L * 1024 * 1024 ? 2.0 : 1.0;
        _targetRow = new WrapPanel { Margin = new Thickness(24, 2, 0, 2), IsEnabled = false };
        _targetRow.Children.Add(new TextBlock { Text = "Max Size (MB):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 12 });
        _targetMbBox = new TextBox { Text = suggestedMb.ToString("0.#", CultureInfo.InvariantCulture), Width = 62, Margin = new Thickness(0, 0, 8, 0) };
        _targetRow.Children.Add(_targetMbBox);
        foreach (string pVal in new[] { "1", "2", "5", "10", "20" })
        {
            string capStr = pVal;
            var pill = new Button { Content = $"{capStr} MB", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 0, 5, 0), FontSize = 11.2 };
            pill.Click += (_, _) =>
            {
                _rbTarget.IsChecked = true;
                _targetMbBox.Text = capStr;
                TriggerPreviewRefresh();
            };
            _targetRow.Children.Add(pill);
        }

        modeStack.Children.Add(_rbLossless);
        modeStack.Children.Add(_rbBalanced);
        modeStack.Children.Add(_rbSmallest);
        modeStack.Children.Add(_rbTarget);
        modeStack.Children.Add(_targetRow);

        void SyncTargetEnabled() => _targetRow.IsEnabled = _rbTarget.IsChecked == true;
        _rbLossless.Checked += (_, _) => SyncTargetEnabled();
        _rbBalanced.Checked += (_, _) => SyncTargetEnabled();
        _rbSmallest.Checked += (_, _) => SyncTargetEnabled();
        _rbTarget.Checked += (_, _) => SyncTargetEnabled();

        stack.Children.Add(DialogChrome.SectionCard(
            "Compression Mode",
            $"{fileName} — Current size: {fileBytes / (1024.0 * 1024.0):0.00} MB ({fileBytes / 1024.0:0.0} KB)",
            modeStack));

        if (_engine is not null)
        {
            _previewPageIndex = Math.Clamp(previewPageIndex, 0, Math.Max(0, _engine.PageCount - 1));
            var prevContainer = new StackPanel();
            var headerRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            _previewPageLabel = new TextBlock
            {
                Text = $"Live Preview (Page {_previewPageIndex + 1} / {_engine.PageCount}):",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(_previewPageLabel, Dock.Left);

            var rightCtrl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Style? segStyle = TryFindResource("ProPrintCardToggle") as Style;
            _fullModeBtn = new ToggleButton { Content = "Full Page", IsChecked = true, Padding = new Thickness(9, 3, 9, 3), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 3, 0) };
            _loupeModeBtn = new ToggleButton { Content = "Zoom Detail", IsChecked = false, Padding = new Thickness(9, 3, 9, 3), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0), ToolTip = "Magnified detail crop to inspect JPEG sharpness vs original" };
            if (segStyle is not null) { _fullModeBtn.Style = segStyle; _loupeModeBtn.Style = segStyle; }
            _fullModeBtn.Click += (_, _) => SetPreviewViewMode(loupe: false);
            _loupeModeBtn.Click += (_, _) => SetPreviewViewMode(loupe: true);
            rightCtrl.Children.Add(_fullModeBtn);
            rightCtrl.Children.Add(_loupeModeBtn);

            if (_engine.PageCount > 1)
            {
                var prevPg = new Button { Content = "Prev", Padding = new Thickness(8, 3, 8, 3), FontSize = 11.5, Margin = new Thickness(0, 0, 4, 0) };
                var nextPg = new Button { Content = "Next", Padding = new Thickness(8, 3, 8, 3), FontSize = 11.5 };
                prevPg.Click += (_, _) => StepPreviewPage(-1);
                nextPg.Click += (_, _) => StepPreviewPage(1);
                rightCtrl.Children.Add(prevPg);
                rightCtrl.Children.Add(nextPg);
            }
            DockPanel.SetDock(rightCtrl, Dock.Right);
            headerRow.Children.Add(rightCtrl);
            headerRow.Children.Add(_previewPageLabel);
            prevContainer.Children.Add(headerRow);

            var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _origImg = new Image { Height = 152, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(_origImg, BitmapScalingMode.HighQuality);
            _compImg = new Image { Height = 152, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(_compImg, BitmapScalingMode.HighQuality);

            Border MakePreviewCard(string caption, Image img, out TextBlock capTb)
            {
                var card = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(8)
                };
                card.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
                card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
                var sp = new StackPanel();
                capTb = new TextBlock { Text = caption, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Opacity = 0.84, Margin = new Thickness(0, 0, 0, 5), TextTrimming = TextTrimming.CharacterEllipsis };
                sp.Children.Add(capTb);
                var imgHost = new Border { Background = new SolidColorBrush(Color.FromRgb(235, 237, 242)), CornerRadius = new CornerRadius(4), Padding = new Thickness(4), ClipToBounds = true, Child = img };
                sp.Children.Add(imgHost);
                card.Child = sp;
                return card;
            }

            Border leftCard = MakePreviewCard("Original", _origImg, out _origCaption);
            Border rightCard = MakePreviewCard("Compressed Preview", _compImg, out _compCaption);
            Grid.SetColumn(leftCard, 0);
            Grid.SetColumn(rightCard, 2);
            grid.Children.Add(leftCard);
            grid.Children.Add(rightCard);
            prevContainer.Children.Add(grid);

            _previewStatusText = new TextBlock
            {
                Text = "Generating live preview...",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            _previewStatusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
            prevContainer.Children.Add(_previewStatusText);

            stack.Children.Add(DialogChrome.SectionCard(null, null, prevContainer, margin: new Thickness(0, 0, 0, 2)));

            _rbLossless.Checked += (_, _) => TriggerPreviewRefresh();
            _rbBalanced.Checked += (_, _) => TriggerPreviewRefresh();
            _rbSmallest.Checked += (_, _) => TriggerPreviewRefresh();
            _rbTarget.Checked += (_, _) => TriggerPreviewRefresh();
            _targetMbBox.TextChanged += (_, _) => { if (_rbTarget.IsChecked == true) TriggerPreviewRefresh(); };
            Loaded += (_, _) => TriggerPreviewRefresh();
            Closed += (_, _) => { _isClosed = true; _previewCts?.Cancel(); _previewCts?.Dispose(); _previewCts = null; };
        }

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 6, 16, 6) };
        var okBtn = new Button { Content = "Compress", IsDefault = true, Padding = new Thickness(18, 6, 18, 6), FontWeight = FontWeights.SemiBold };
        okBtn.Click += (_, _) =>
        {
            SelectedPreset = GetCurrentPreset();
            if (SelectedPreset == CompressPreset.TargetSizeMb)
            {
                if (!double.TryParse(_targetMbBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb) || mb < 0.1 || mb > 2000)
                {
                    MessageBox.Show(this, "Enter a valid target size in MB (for example: 2, 5, or 10).", "Target Size", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                TargetSizeMb = mb;
            }
            DialogResult = true;
        };
        stack.Children.Add(DialogChrome.CreateActionBar(null, [cancelBtn, okBtn]));

        body.Children.Add(stack);
    }

    private void SetPreviewViewMode(bool loupe)
    {
        _loupeMode = loupe;
        if (_fullModeBtn is not null) _fullModeBtn.IsChecked = !loupe;
        if (_loupeModeBtn is not null) _loupeModeBtn.IsChecked = loupe;
        ApplyCurrentPreviewImages();
    }

    private void ApplyCurrentPreviewImages()
    {
        if (_lastPreview is null) return;
        BitmapScalingMode scale = _loupeMode ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality;
        if (_origImg is not null)
        {
            RenderOptions.SetBitmapScalingMode(_origImg, scale);
            _origImg.Source = _loupeMode ? _lastPreview.OriginalLoupe : _lastPreview.OriginalFull;
        }
        if (_compImg is not null)
        {
            RenderOptions.SetBitmapScalingMode(_compImg, scale);
            _compImg.Source = _loupeMode ? _lastPreview.CompressedLoupe : _lastPreview.CompressedFull;
        }
        if (_origCaption is not null) _origCaption.Text = _lastPreview.OriginalCaption;
        if (_compCaption is not null) _compCaption.Text = _lastPreview.CompressedCaption;
    }

    private CompressPreset GetCurrentPreset()
        => _rbTarget.IsChecked == true ? CompressPreset.TargetSizeMb
         : _rbSmallest.IsChecked == true ? CompressPreset.Smallest110Dpi
         : _rbBalanced.IsChecked == true ? CompressPreset.Balanced150Dpi
         : CompressPreset.Lossless;

    private double ParseTargetMb()
        => double.TryParse(_targetMbBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mb) && mb >= 0.1
            ? mb
            : 5.0;

    private void StepPreviewPage(int delta)
    {
        if (_engine is null || _engine.PageCount <= 1) return;
        _previewPageIndex = (_previewPageIndex + delta + _engine.PageCount) % _engine.PageCount;
        if (_previewPageLabel is not null)
            _previewPageLabel.Text = $"Live Preview (Page {_previewPageIndex + 1} / {_engine.PageCount}):";
        TriggerPreviewRefresh();
    }

    private void TriggerPreviewRefresh()
    {
        if (_engine is null) return;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        CancellationToken ct = _previewCts.Token;
        CompressPreset preset = GetCurrentPreset();
        if (_previewStatusText is not null) _previewStatusText.Text = "Updating live preview...";

        _activePreviewTask = RefreshPreviewCoreAsync(preset, ct);
    }

    private async Task RefreshPreviewCoreAsync(CompressPreset preset, CancellationToken ct)
    {
        if (_engine is null) return;
        double targetMb = ParseTargetMb();
        try
        {
            CompressionPreview preview = await Task.Run(() => PdfOperations.EstimateCompressionPreview(_engine, _previewPageIndex, preset, targetMb), ct);
            if (_isClosed || ct.IsCancellationRequested) return;
            _lastPreview = preview;
            ApplyCurrentPreviewImages();
            if (_previewStatusText is not null) _previewStatusText.Text = preview.Summary;
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            if (!_isClosed && !ct.IsCancellationRequested && _previewStatusText is not null)
                _previewStatusText.Text = $"Preview unavailable: {ex.Message}";
        }
    }

    internal async Task WaitForPreviewAsync()
    {
        if (_activePreviewTask.IsCompleted && _origImg?.Source is null)
            TriggerPreviewRefresh();
        try { await _activePreviewTask; } catch (OperationCanceledException) { /* Expected cancellation during teardown */ } catch (Exception) { /* Superseded preview task */ }
    }
}

// ===========================================================================
// 4. Protect / Unlock PDF Security Dialog (AES-256)
// ===========================================================================
public sealed class SecurityDialog : FluentWindow
{
    private readonly PasswordBox _userPwd;
    private readonly PasswordBox _confirmUserPwd;
    private readonly PasswordBox _ownerPwd;
    private readonly CheckBox _chkPrint;
    private readonly CheckBox _chkCopy;
    private readonly CheckBox _chkModify;

    public bool UnlockRequested { get; private set; }
    public string UserPassword => _userPwd.Password;
    public string OwnerPassword => _ownerPwd.Password;
    public bool AllowPrint => _chkPrint.IsChecked == true;
    public bool AllowCopy => _chkCopy.IsChecked == true;
    public bool AllowModify => _chkModify.IsChecked == true;

    public SecurityDialog(string fileName, bool isEncrypted)
    {
        Grid body = DialogChrome.CreateShell(this, "Protect / Unlock PDF", 540);
        var stack = new StackPanel();

        if (isEncrypted)
        {
            var unlockBtn = new Button
            {
                Content = "Remove Password & Save Unprotected Copy",
                Padding = new Thickness(14, 7, 14, 7),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            unlockBtn.Click += (_, _) => { UnlockRequested = true; DialogResult = true; };
            stack.Children.Add(DialogChrome.SectionCard(
                "Unlock Document",
                $"{fileName} — Currently password-protected / restricted",
                unlockBtn,
                headerRight: DialogChrome.CreateInfoPill("Encrypted", accent: true)));
        }

        var pwdGrid = DialogChrome.CreateFormGrid(168);
        _userPwd = new PasswordBox();
        _confirmUserPwd = new PasswordBox();
        _ownerPwd = new PasswordBox();
        DialogChrome.AddFormRow(pwdGrid, "Open (User) Password:", _userPwd, bottomMargin: 8);
        DialogChrome.AddFormRow(pwdGrid, "Confirm Open Password:", _confirmUserPwd, bottomMargin: 8);
        DialogChrome.AddFormRow(pwdGrid, "Owner Password (optional):", _ownerPwd, bottomMargin: 0);

        stack.Children.Add(DialogChrome.SectionCard(
            "AES-256 Password Protection",
            isEncrypted ? "Set new passwords to re-encrypt this PDF" : $"{fileName} — Currently unprotected",
            pwdGrid));

        var permStack = new StackPanel();
        _chkPrint = new CheckBox { Content = "Allow Printing", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        _chkCopy = new CheckBox { Content = "Allow Copying Text / Images", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        _chkModify = new CheckBox { Content = "Allow Modifying & Annotating", IsChecked = false };
        permStack.Children.Add(_chkPrint);
        permStack.Children.Add(_chkCopy);
        permStack.Children.Add(_chkModify);
        stack.Children.Add(DialogChrome.SectionCard("Document Permissions", null, permStack, margin: new Thickness(0, 0, 0, 2)));

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 6, 16, 6) };
        var protectBtn = new Button { Content = "Encrypt (AES-256)", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        protectBtn.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(_userPwd.Password) && string.IsNullOrEmpty(_ownerPwd.Password))
            {
                MessageBox.Show(this, "Enter at least one password to encrypt this PDF.", "Protect PDF", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!string.IsNullOrEmpty(_userPwd.Password) && !string.Equals(_userPwd.Password, _confirmUserPwd.Password, StringComparison.Ordinal))
            {
                MessageBox.Show(this, "Open (User) passwords do not match. Re-enter both fields so you do not lock yourself out of this PDF.", "Password Mismatch", MessageBoxButton.OK, MessageBoxImage.Warning);
                _confirmUserPwd.Focus();
                _confirmUserPwd.SelectAll();
                return;
            }
            UnlockRequested = false;
            DialogResult = true;
        };
        stack.Children.Add(DialogChrome.CreateActionBar(null, [cancelBtn, protectBtn]));

        body.Children.Add(stack);
        Loaded += (_, _) => _userPwd.Focus();
    }
}

// ===========================================================================
// 5. Sticky Note Input & Viewer + Stamp Picker + Extract Pages + Audit Log
// ===========================================================================
public sealed class NoteInputDialog : FluentWindow
{
    private readonly TextBox _box;
    public string NoteText => _box.Text.Trim();

    public NoteInputDialog(string title = "Add Sticky Note", string label = "Comment:", string initialText = "", string okText = "Add Note")
    {
        Grid body = DialogChrome.CreateShell(this, title, 430, 260, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var lbl = DialogChrome.SectionLabel(label);
        Grid.SetRow(lbl, 0);
        body.Children.Add(lbl);

        _box = new TextBox
        {
            Text = initialText,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(_box, 1);
        body.Children.Add(_box);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var add = new Button { Content = okText, IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        add.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_box.Text)) return;
            DialogResult = true;
        };
        _box.PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == System.Windows.Input.Key.Enter && (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == System.Windows.Input.ModifierKeys.Control)
            {
                ke.Handled = true;
                if (!string.IsNullOrWhiteSpace(_box.Text)) DialogResult = true;
            }
        };
        footer.Children.Add(cancel);
        footer.Children.Add(add);
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);

        Loaded += (_, _) =>
        {
            _box.Focus();
            _box.SelectAll();
        };
    }
}

public sealed class NoteViewerDialog : FluentWindow
{
    private readonly TextBox _content;
    public bool DeleteRequested { get; private set; }
    public bool SaveRequested { get; private set; }
    public string UpdatedText => _content.Text.Trim();

    public NoteViewerDialog(StickyNoteInfo note)
    {
        Grid body = DialogChrome.CreateShell(this, $"Note — Page {note.PageIndex + 1}", 440, 260, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var meta = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(note.Author) ? "Sticky Note" : $"Author: {note.Author}",
            Opacity = 0.72,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(meta, 0);
        body.Children.Add(meta);

        _content = new TextBox
        {
            Text = note.Contents,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(_content, 1);
        body.Children.Add(_content);

        var footer = new DockPanel { LastChildFill = false };
        var del = new Button { Content = "Delete Note", Padding = new Thickness(12, 6, 12, 6) };
        del.Click += (_, _) => { DeleteRequested = true; DialogResult = true; };
        DockPanel.SetDock(del, Dock.Left);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var close = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var save = new Button { Content = "Save", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_content.Text)) return;
            SaveRequested = true;
            DialogResult = true;
        };
        _content.PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == System.Windows.Input.Key.Enter && (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == System.Windows.Input.ModifierKeys.Control)
            {
                ke.Handled = true;
                if (!string.IsNullOrWhiteSpace(_content.Text)) { SaveRequested = true; DialogResult = true; }
            }
        };
        rightBtns.Children.Add(close);
        rightBtns.Children.Add(save);
        DockPanel.SetDock(rightBtns, Dock.Right);

        footer.Children.Add(del);
        footer.Children.Add(rightBtns);
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);
    }
}

public sealed class StampPickerDialog : FluentWindow
{
    private static readonly (string Label, Color Color)[] Presets =
    [
        ("APPROVED", Color.FromRgb(22, 140, 68)),
        ("VERIFIED", Color.FromRgb(18, 118, 198)),
        ("REVIEWED", Color.FromRgb(118, 72, 196)),
        ("CONFIDENTIAL", Color.FromRgb(204, 42, 42)),
        ("DRAFT", Color.FromRgb(210, 122, 16)),
        ("FINAL", Color.FromRgb(28, 124, 110))
    ];

    private readonly TextBox _customBox;
    private readonly CheckBox _dateCheck;
    private readonly Border _previewOuter;
    private readonly Border _previewInner;
    private readonly TextBlock _previewLabel;
    private readonly TextBlock _previewDate;
    private Color _chosenColor = Color.FromRgb(22, 140, 68);

    public StampConfig ResultStamp => new(_customBox.Text.Trim(), _chosenColor, _dateCheck.IsChecked == true);

    public StampPickerDialog(StampConfig current)
    {
        _chosenColor = current.Color;
        Grid body = DialogChrome.CreateShell(this, "Choose Stamp", 470);
        var stack = new StackPanel();

        var stage = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 0, 0, 12)
        };
        _previewLabel = new TextBlock { FontSize = 18, FontWeight = FontWeights.ExtraBold, HorizontalAlignment = HorizontalAlignment.Center };
        _previewDate = new TextBlock { FontSize = 10.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
        var stampStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        stampStack.Children.Add(_previewLabel);
        stampStack.Children.Add(_previewDate);
        _previewInner = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(14, 5, 14, 5), Child = stampStack };
        _previewOuter = new Border { BorderThickness = new Thickness(2.2), CornerRadius = new CornerRadius(5), Padding = new Thickness(2.5), HorizontalAlignment = HorizontalAlignment.Center, Child = _previewInner };
        stage.Child = _previewOuter;
        stack.Children.Add(stage);

        stack.Children.Add(DialogChrome.SectionLabel("Presets:"));
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };

        _customBox = new TextBox { Text = current.Text, Margin = new Thickness(0, 0, 0, 10) };

        foreach ((string label, Color color) in Presets)
        {
            Color c = color;
            string l = label;
            var btn = new Button
            {
                Content = l,
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 6),
                BorderBrush = new SolidColorBrush(c),
                BorderThickness = new Thickness(1.5),
                FontWeight = FontWeights.Bold
            };
            btn.Click += (_, _) =>
            {
                _customBox.Text = l;
                _chosenColor = c;
                RefreshStampPreview();
            };
            wrap.Children.Add(btn);
        }
        stack.Children.Add(wrap);

        stack.Children.Add(DialogChrome.SectionLabel("Stamp Text:"));
        _customBox.TextChanged += (_, _) => RefreshStampPreview();
        stack.Children.Add(_customBox);

        _dateCheck = new CheckBox { Content = "Include today's date", IsChecked = current.IncludeDate, Margin = new Thickness(0, 0, 0, 14) };
        _dateCheck.Click += (_, _) => RefreshStampPreview();
        stack.Children.Add(_dateCheck);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button { Content = "Use Stamp", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_customBox.Text)) return;
            DialogResult = true;
        };
        footer.Children.Add(cancel);
        footer.Children.Add(ok);
        stack.Children.Add(footer);

        body.Children.Add(stack);
        RefreshStampPreview();
    }

    private void RefreshStampPreview()
    {
        var brush = new SolidColorBrush(_chosenColor);
        _previewOuter.BorderBrush = brush;
        _previewInner.BorderBrush = brush;
        _previewOuter.Background = new SolidColorBrush(Color.FromArgb(18, _chosenColor.R, _chosenColor.G, _chosenColor.B));
        string txt = string.IsNullOrWhiteSpace(_customBox.Text) ? "STAMP" : _customBox.Text.Trim().ToUpperInvariant();
        _previewLabel.Text = txt;
        _previewLabel.Foreground = brush;
        _previewDate.Foreground = brush;
        _previewDate.Text = WindowsDateTime.FormatDate(DateTime.Now);
        _previewDate.Visibility = _dateCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }
}

public sealed class ExtractPagesDialog : FluentWindow
{
    private readonly TextBox _rangeBox;
    private readonly TextBlock _previewText;
    private readonly int _totalPages;
    public List<int> SelectedPageIndices { get; private set; } = [];

    public ExtractPagesDialog(int totalPages, int currentPage)
    {
        _totalPages = totalPages;
        Grid body = DialogChrome.CreateShell(this, "Extract Pages", 460);
        var stack = new StackPanel();
        stack.Children.Add(DialogChrome.SectionLabel($"Pages to extract (1-{totalPages}, e.g. 1-3, 5):"));
        _rangeBox = new TextBox { Text = currentPage.ToString(), Margin = new Thickness(0, 0, 0, 8) };
        stack.Children.Add(_rangeBox);

        // One-click range presets for fast extraction
        var presets = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        void AddPreset(string caption, Func<string> expr)
        {
            var b = new Button { Content = caption, Padding = new Thickness(8, 3, 8, 3), FontSize = 11.5, Margin = new Thickness(0, 0, 6, 4) };
            b.Click += (_, _) => _rangeBox.Text = expr();
            presets.Children.Add(b);
        }
        AddPreset($"Current ({currentPage})", () => currentPage.ToString());
        if (totalPages >= 2)
        {
            AddPreset($"First Half (1-{totalPages / 2})", () => $"1-{totalPages / 2}");
            AddPreset($"Second Half ({totalPages / 2 + 1}-{totalPages})", () => $"{totalPages / 2 + 1}-{totalPages}");
            AddPreset("Odd Pages", () => string.Join(", ", Enumerable.Range(1, totalPages).Where(p => p % 2 == 1)));
            AddPreset("Even Pages", () => string.Join(", ", Enumerable.Range(1, totalPages).Where(p => p % 2 == 0)));
        }
        stack.Children.Add(presets);

        _previewText = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.80,
            Margin = new Thickness(0, 0, 0, 14),
            TextWrapping = TextWrapping.Wrap
        };
        stack.Children.Add(_previewText);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button { Content = "Extract", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        ok.Click += (_, _) =>
        {
            try
            {
                SelectedPageIndices = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
                DialogResult = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Extract Pages", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        footer.Children.Add(cancel);
        footer.Children.Add(ok);
        stack.Children.Add(footer);

        body.Children.Add(stack);
        _rangeBox.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();
        Loaded += (_, _) => { _rangeBox.Focus(); _rangeBox.SelectAll(); };
    }

    private void UpdatePreview()
    {
        try
        {
            var pages = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
            string sample = string.Join(", ", pages.Take(8).Select(p => (p + 1).ToString()));
            if (pages.Count > 8) sample += $", ... (+{pages.Count - 8} more)";
            _previewText.Text = $"Will extract {pages.Count} page{(pages.Count == 1 ? "" : "s")}: p. {sample}";
        }
        catch (Exception ex)
        {
            _previewText.Text = $"Check range: {ex.Message}";
        }
    }
}

// ===========================================================================
// 6. Diagnostic & Action Audit Log Viewer Dialog
// ===========================================================================
public sealed class AuditLogDialog : FluentWindow
{
    private readonly TextBox _logBox;
    private readonly CheckBox _errorsOnlyCheck;
    private readonly TextBlock _statusText;

    public AuditLogDialog()
    {
        Grid body = DialogChrome.CreateShell(this, "KoraKagaz — Action & Diagnostic Audit Log", 780, 520, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        _errorsOnlyCheck = new CheckBox { Content = "Warnings & Errors only", VerticalAlignment = VerticalAlignment.Center };
        _errorsOnlyCheck.Checked += (_, _) => RefreshLog();
        _errorsOnlyCheck.Unchecked += (_, _) => RefreshLog();
        DockPanel.SetDock(_errorsOnlyCheck, Dock.Left);

        _statusText = new TextBlock
        {
            Opacity = 0.72,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(16, 0, 0, 0)
        };
        topBar.Children.Add(_errorsOnlyCheck);
        topBar.Children.Add(_statusText);
        Grid.SetRow(topBar, 0);
        body.Children.Add(topBar);

        _logBox = new TextBox
        {
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(_logBox, 1);
        body.Children.Add(_logBox);

        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var copyBtn = new Button
        {
            Content = "Copy Audit Report to Clipboard",
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
            FontWeight = FontWeights.SemiBold
        };
        copyBtn.Click += (_, _) =>
        {
            _statusText.Text = PdfViewControl.TrySetClipboardText(AppLogger.BuildAuditReport(250))
                ? "Copied full audit report to clipboard!"
                : "Clipboard is busy — please try copying again.";
        };

        var folderBtn = new Button { Content = "Open Log Folder", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        folderBtn.Click += (_, _) => AppLogger.OpenLogFolder();

        var clearBtn = new Button { Content = "Clear View", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        clearBtn.Click += (_, _) => { AppLogger.ClearMemory(); RefreshLog(); };

        var closeBtn = new Button { Content = "Close", IsDefault = true, IsCancel = true, Padding = new Thickness(16, 6, 16, 6) };

        footer.Children.Add(copyBtn);
        footer.Children.Add(folderBtn);
        footer.Children.Add(clearBtn);
        footer.Children.Add(closeBtn);
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);

        RefreshLog();
    }

    private void RefreshLog()
    {
        var entries = AppLogger.GetSnapshot();
        if (_errorsOnlyCheck.IsChecked == true)
            entries = entries.Where(e => e.Level is AuditLevel.Warn or AuditLevel.Error).ToList();

        _logBox.Text = entries.Count == 0
            ? "(No matching log entries)"
            : string.Join(Environment.NewLine, entries.Select(e => e.FormattedLine));
        _logBox.ScrollToEnd();
        _statusText.Text = $"{entries.Count} event(s)  •  {Path.GetFileName(AppLogger.CurrentLogFile)}";
    }
}

// ===========================================================================
// 7. Save Document Choice Dialog (Overwrite Original vs Custom Location)
// ===========================================================================
public enum SaveChoiceResult { Cancel, Overwrite, CustomLocation }

public sealed class SaveChoiceDialog : FluentWindow
{
    public SaveChoiceResult Choice { get; private set; } = SaveChoiceResult.Cancel;

    public SaveChoiceDialog(string fileName, string currentPath, bool hasDigitalSignatures = false)
    {
        Grid body = DialogChrome.CreateShell(this, "Save PDF", 520);
        var stack = new StackPanel();

        stack.Children.Add(new TextBlock
        {
            Text = $"Choose where to save \"{fileName}\":",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap
        });

        var pathCard = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 12)
        };
        pathCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        pathCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

        var pathStack = new StackPanel();
        pathStack.Children.Add(new TextBlock
        {
            Text = "Current file location:",
            FontSize = 11.5,
            Opacity = 0.72,
            Margin = new Thickness(0, 0, 0, 2)
        });
        pathStack.Children.Add(new TextBlock
        {
            Text = currentPath,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });
        pathCard.Child = pathStack;
        stack.Children.Add(pathCard);

        if (hasDigitalSignatures)
        {
            var sigNote = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromRgb(217, 130, 43)),
                Background = new SolidColorBrush(Color.FromArgb(26, 217, 130, 43)),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 12)
            };
            sigNote.Child = new TextBlock
            {
                Text = "This PDF has digital signature(s). Overwriting will invalidate existing signatures — choose 'Save to Custom Location...' to keep the signed original intact.",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap
            };
            stack.Children.Add(sigNote);
        }

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
        var cancelBtn = new Button
        {
            Content = "Cancel",
            IsCancel = true,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0)
        };
        var overwriteBtn = new Button
        {
            Content = "Overwrite Original",
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0)
        };
        overwriteBtn.Click += (_, _) =>
        {
            Choice = SaveChoiceResult.Overwrite;
            DialogResult = true;
        };
        var customBtn = new Button
        {
            Content = "Save to Custom Location...",
            IsDefault = true,
            Padding = new Thickness(16, 6, 16, 6),
            FontWeight = FontWeights.SemiBold
        };
        customBtn.Click += (_, _) =>
        {
            Choice = SaveChoiceResult.CustomLocation;
            DialogResult = true;
        };

        footer.Children.Add(cancelBtn);
        footer.Children.Add(overwriteBtn);
        footer.Children.Add(customBtn);
        stack.Children.Add(footer);

        body.Children.Add(stack);
    }
}
