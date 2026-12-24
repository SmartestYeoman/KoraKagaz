using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Image = System.Windows.Controls.Image;
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using ToggleButton = System.Windows.Controls.Primitives.ToggleButton;

namespace KoraKagaz;

public sealed class PdfCompareDialog : FluentWindow
{
    private readonly PdfEngine _left;
    private PdfEngine? _right;
    private bool _ownsRight;
    private readonly List<PdfEngine> _ownedBrowsedEngines = [];
    private readonly List<PdfEngine> _openEngines;

    private readonly ComboBox _rightDocCombo;
    private readonly ToggleButton _modeDiffBtn, _modeSideBtn;
    private readonly TextBlock _summaryBadge, _pageStatusText;
    private readonly Button _prevPageBtn, _nextPageBtn, _nextDiffBtn;
    private readonly Grid _sideBySideGrid;
    private readonly Image _diffOverlayImg, _leftSideImg, _rightSideImg;
    private readonly StackPanel _textDiffPanel;

    private PdfDiffSummary? _summary;
    private int _currentPage;
    private CancellationTokenSource? _cts;
    private bool _isClosed;
    private int _renderVersion;
    private Task _activeTask = Task.CompletedTask;

    public PdfCompareDialog(PdfEngine primaryEngine, IReadOnlyList<PdfEngine> otherOpenEngines, PdfEngine? initialCompareEngine = null)
    {
        _left = primaryEngine;
        _openEngines = otherOpenEngines.Where(e => !ReferenceEquals(e, primaryEngine)).ToList();
        if (initialCompareEngine is not null && !_openEngines.Contains(initialCompareEngine))
            _openEngines.Insert(0, initialCompareEngine);

        Style? segStyle = TryFindResource("ProPrintCardToggle") as Style;

        Grid body = DialogChrome.CreateShell(this, $"Compare PDFs — {primaryEngine.FileName}", 980, 660, resizable: true);
        HorizontalWheelHook.Attach(this);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var topRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _modeDiffBtn = new ToggleButton { Content = "Highlighted Diff", IsChecked = true, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 4, 0), FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        _modeSideBtn = new ToggleButton { Content = "Side-by-Side", IsChecked = false, Padding = new Thickness(10, 5, 10, 5), FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        if (segStyle is not null) { _modeDiffBtn.Style = segStyle; _modeSideBtn.Style = segStyle; }
        topRight.Children.Add(_modeDiffBtn);
        topRight.Children.Add(_modeSideBtn);
        DockPanel.SetDock(topRight, Dock.Right);

        var topLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        topLeft.Children.Add(new TextBlock { Text = "Compare with:", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        _rightDocCombo = new ComboBox { Width = 260, Margin = new Thickness(0, 0, 8, 0) };
        foreach (PdfEngine e in _openEngines) _rightDocCombo.Items.Add(e.FileName);
        var browseBtn = new Button { Content = "Browse PDF...", Padding = new Thickness(10, 5, 10, 5), FontSize = 11.5, Margin = new Thickness(0, 0, 10, 0) };
        _summaryBadge = new TextBlock { Text = "Select a second PDF to compare", FontSize = 11.5, Opacity = 0.82, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        topLeft.Children.Add(_rightDocCombo);
        topLeft.Children.Add(browseBtn);
        topLeft.Children.Add(_summaryBadge);

        topDock.Children.Add(topRight);
        topDock.Children.Add(topLeft);
        Grid.SetRow(topDock, 0);
        body.Children.Add(topDock);

        var mainGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });

        var visualCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(8), ClipToBounds = true };
        visualCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        visualCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

        var visualHost = new Grid();
        _diffOverlayImg = new Image { Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
        RenderOptions.SetBitmapScalingMode(_diffOverlayImg, BitmapScalingMode.HighQuality);

        _sideBySideGrid = new Grid { Visibility = Visibility.Collapsed };
        _sideBySideGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _sideBySideGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        _sideBySideGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _leftSideImg = new Image { Stretch = Stretch.Uniform };
        _rightSideImg = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(_leftSideImg, BitmapScalingMode.HighQuality);
        RenderOptions.SetBitmapScalingMode(_rightSideImg, BitmapScalingMode.HighQuality);
        Grid.SetColumn(_leftSideImg, 0);
        Grid.SetColumn(_rightSideImg, 2);
        _sideBySideGrid.Children.Add(_leftSideImg);
        _sideBySideGrid.Children.Add(_rightSideImg);

        visualHost.Children.Add(_diffOverlayImg);
        visualHost.Children.Add(_sideBySideGrid);
        visualCard.Child = visualHost;
        Grid.SetColumn(visualCard, 0);
        mainGrid.Children.Add(visualCard);

        var rightCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(10) };
        rightCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        rightCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        var rightDock = new DockPanel();

        var legend = new TextBlock
        {
            Text = "Legend:  Red = Removed  •  Green = Added  •  Amber = Changed",
            FontSize = 10.5,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        DockPanel.SetDock(legend, Dock.Top);
        rightDock.Children.Add(legend);

        var textScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _textDiffPanel = new StackPanel();
        textScroll.Content = _textDiffPanel;
        rightDock.Children.Add(textScroll);
        rightCard.Child = rightDock;
        Grid.SetColumn(rightCard, 2);
        mainGrid.Children.Add(rightCard);

        Grid.SetRow(mainGrid, 1);
        body.Children.Add(mainGrid);

        var footer = new DockPanel { LastChildFill = false };
        var navLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _prevPageBtn = new Button { Content = "Prev Page", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0) };
        _pageStatusText = new TextBlock { Text = "Page 1 / 1", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
        _nextPageBtn = new Button { Content = "Next Page", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 10, 0) };
        _nextDiffBtn = new Button { Content = "Next Changed Page", Padding = new Thickness(12, 5, 12, 5), FontWeight = FontWeights.SemiBold };
        navLeft.Children.Add(_prevPageBtn);
        navLeft.Children.Add(_pageStatusText);
        navLeft.Children.Add(_nextPageBtn);
        navLeft.Children.Add(_nextDiffBtn);
        DockPanel.SetDock(navLeft, Dock.Left);

        var closeBtn = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(18, 6, 18, 6) };
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(navLeft);
        footer.Children.Add(closeBtn);
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);

        _modeDiffBtn.Click += (_, _) => SetViewMode(true);
        _modeSideBtn.Click += (_, _) => SetViewMode(false);
        _prevPageBtn.Click += (_, _) => StepPage(-1);
        _nextPageBtn.Click += (_, _) => StepPage(1);
        _nextDiffBtn.Click += (_, _) => JumpToNextChangedPage();
        browseBtn.Click += (_, _) => BrowseSecondPdf();
        _rightDocCombo.SelectionChanged += (_, _) =>
        {
            if (_rightDocCombo.SelectedIndex >= 0 && _rightDocCombo.SelectedIndex < _openEngines.Count)
                SetRightEngine(_openEngines[_rightDocCombo.SelectedIndex], owns: false);
        };

        Closed += (_, _) =>
        {
            _isClosed = true;
            _cts?.Cancel(); _cts?.Dispose(); _cts = null;
            foreach (PdfEngine owned in _ownedBrowsedEngines)
            {
                try { owned.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
            }
            _ownedBrowsedEngines.Clear();
            if (_ownsRight && _right is not null)
            {
                try { _right.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
            }
        };

        if (_openEngines.Count > 0)
            _rightDocCombo.SelectedIndex = 0;
    }

    private void SetViewMode(bool diffOverlay)
    {
        _modeDiffBtn.IsChecked = diffOverlay;
        _modeSideBtn.IsChecked = !diffOverlay;
        _diffOverlayImg.Visibility = diffOverlay ? Visibility.Visible : Visibility.Collapsed;
        _sideBySideGrid.Visibility = diffOverlay ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BrowseSecondPdf()
    {
        var dlg = new OpenFileDialog { Filter = "PDF Documents (*.pdf)|*.pdf" };
        if (dlg.ShowDialog(this) != true) return;
        string? pwd = null;
        while (true)
        {
            try
            {
                PdfEngine eng = PdfEngine.OpenFile(dlg.FileName, pwd);
                _ownedBrowsedEngines.Add(eng);
                _openEngines.Add(eng);
                _rightDocCombo.Items.Add(eng.FileName);
                _rightDocCombo.SelectedIndex = _openEngines.Count - 1;
                _ownsRight = false;
                return;
            }
            catch (PdfPasswordRequiredException)
            {
                var pd = new PasswordDialog(System.IO.Path.GetFileName(dlg.FileName)) { Owner = this };
                if (pd.ShowDialog() != true) return;
                pwd = pd.EnteredPassword;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not open PDF: {ex.Message}", "Compare PDFs", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }
    }

    private void SetRightEngine(PdfEngine eng, bool owns)
    {
        if (_ownsRight && _right is not null && !ReferenceEquals(_right, eng))
            _right.Dispose();
        _right = eng;
        _ownsRight = owns;
        _currentPage = 0;
        _activeTask = RunCompareAsync();
    }

    private void StepPage(int delta)
    {
        if (_summary is null || _summary.TotalPagesCompared <= 1) return;
        _currentPage = Math.Clamp(_currentPage + delta, 0, _summary.TotalPagesCompared - 1);
        _activeTask = RenderCurrentPageDiffAsync();
    }

    private void JumpToNextChangedPage()
    {
        if (_summary is null || _summary.ChangedPageIndices.Count == 0) return;
        int next = _summary.ChangedPageIndices.FirstOrDefault(p => p > _currentPage);
        if (next <= _currentPage) next = _summary.ChangedPageIndices[0];
        _currentPage = next;
        _activeTask = RenderCurrentPageDiffAsync();
    }

    private async Task RunCompareAsync()
    {
        if (_right is null) return;
        _cts?.Cancel(); _cts?.Dispose(); _cts = null;
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        PdfEngine rEng = _right;

        _summaryBadge.Text = "Analyzing differences...";
        try
        {
            _summary = await Task.Run(() => PdfDiffService.ComputeQuickSummary(_left, rEng), ct);
            if (_isClosed || ct.IsCancellationRequested) return;
            _summaryBadge.Text = _summary.PagesWithChanges == 0
                ? $"Identical ({_summary.TotalPagesCompared} page(s))"
                : $"{_summary.PagesWithChanges}/{_summary.TotalPagesCompared} changed (+{_summary.TotalAddedLines} / -{_summary.TotalRemovedLines} lines)";
            _nextDiffBtn.IsEnabled = _summary.ChangedPageIndices.Count > 0;
            if (_summary.ChangedPageIndices.Count > 0) _currentPage = _summary.ChangedPageIndices[0];
            await RenderCurrentPageDiffAsync();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppLogger.Warn("Compare", "PDF comparison analysis failed", ex.Message);
            if (!_isClosed) _summaryBadge.Text = $"Compare failed: {ex.Message}";
        }
    }

    private async Task RenderCurrentPageDiffAsync()
    {
        if (_right is null || _summary is null) return;
        int myVer = ++_renderVersion;
        int pg = _currentPage;
        PdfEngine rEng = _right;
        PdfDiffPageAlignment? al = _summary.Alignments is { Count: > 0 } && pg < _summary.Alignments.Count ? _summary.Alignments[pg] : null;
        string tag = al is null ? "" : al.Kind switch
        {
            PdfDiffPageKind.Inserted => $" [Inserted p.{al.RightPageIndex + 1}]",
            PdfDiffPageKind.Deleted => $" [Deleted p.{al.LeftPageIndex + 1}]",
            _ when al.LeftPageIndex != al.RightPageIndex => $" [L p.{al.LeftPageIndex + 1} ↔ R p.{al.RightPageIndex + 1}]",
            _ => ""
        };
        _pageStatusText.Text = $"Page {pg + 1} / {_summary.TotalPagesCompared}{tag}";
        _prevPageBtn.IsEnabled = pg > 0;
        _nextPageBtn.IsEnabled = pg < _summary.TotalPagesCompared - 1;

        PdfPageDiffResult res;
        try
        {
            CancellationToken ct = _cts?.Token ?? CancellationToken.None;
            res = al is not null
                ? await Task.Run(() => PdfDiffService.ComparePagePair(_left, rEng, al.LeftPageIndex, al.RightPageIndex, pg, 920), ct)
                : await Task.Run(() => PdfDiffService.ComparePage(_left, rEng, pg, 920), ct);
        }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) { return; }
        catch (Exception ex)
        {
            AppLogger.Warn("Compare", $"Page {pg + 1} diff render failed", ex.Message);
            if (!_isClosed && myVer == _renderVersion)
            {
                _textDiffPanel.Children.Clear();
                _textDiffPanel.Children.Add(new TextBlock { Text = $"Could not render page diff: {ex.Message}", FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
            }
            return;
        }
        if (_isClosed || myVer != _renderVersion || !ReferenceEquals(_right, rEng)) return;
        _diffOverlayImg.Source = res.DiffOverlayImage;
        _leftSideImg.Source = res.LeftImage;
        _rightSideImg.Source = res.RightImage;

        _textDiffPanel.Children.Clear();
        _textDiffPanel.Children.Add(new TextBlock
        {
            Text = res.HasDifferences
                ? $"Page {pg + 1}: {res.ChangedPixelPercent:0.00}% pixels changed"
                : $"Page {pg + 1}: Identical",
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8)
        });

        foreach (string r in res.RemovedLines.Take(24))
            _textDiffPanel.Children.Add(MakeDeltaChip("- " + r, Color.FromArgb(40, 239, 68, 68), Color.FromRgb(248, 113, 113)));
        foreach (string a in res.AddedLines.Take(24))
            _textDiffPanel.Children.Add(MakeDeltaChip("+ " + a, Color.FromArgb(40, 34, 197, 94), Color.FromRgb(74, 222, 128)));

        if (res.RemovedLines.Count == 0 && res.AddedLines.Count == 0)
            _textDiffPanel.Children.Add(new TextBlock { Text = res.HasDifferences ? "Visual / layout difference only (text identical)." : "No text or visual differences on this page.", FontSize = 11.5, Opacity = 0.72, TextWrapping = TextWrapping.Wrap });
    }

    private static Border MakeDeltaChip(string text, Color bg, Color border)
        => new()
        {
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(2, 0, 0, 0),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 4, 7, 4),
            Margin = new Thickness(0, 0, 0, 4),
            Child = new TextBlock { Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap }
        };

    internal async Task WaitForCompareAsync()
    {
        try { await _activeTask; } catch (OperationCanceledException) { /* Expected cancellation during teardown */ } catch (Exception) { /* Superseded preview task */ }
    }
}

public sealed record PaletteEntry(string Category, string Title, string Keywords, string? Shortcut, Action Execute);

public sealed class CommandPaletteDialog : FluentWindow
{
    private readonly List<PaletteEntry> _allEntries;
    private readonly Action<int>? _jumpToPage;
    private readonly int _totalPages;
    private readonly TextBox _searchBox;
    private readonly ListBox _resultsList;
    private List<PaletteEntry> _filtered = [];

    public PaletteEntry? SelectedEntry { get; private set; }
    public int? JumpPageNumber { get; private set; }

    public CommandPaletteDialog(IReadOnlyList<PaletteEntry> entries, int totalPages = 0, Action<int>? jumpToPage = null)
    {
        _allEntries = entries.ToList();
        _totalPages = totalPages;
        _jumpToPage = jumpToPage;

        Grid body = DialogChrome.CreateShell(this, "Command Palette (Ctrl+K)", 560, 440, resizable: false);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _searchBox = new TextBox
        {
            FontSize = 13.5,
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(_searchBox, 0);
        body.Children.Add(_searchBox);

        _resultsList = new ListBox
        {
            Margin = new Thickness(0, 0, 0, 2),
            Tag = "No matching commands — try typing another keyword or :pageNumber",
            ItemTemplate = BuildPaletteItemTemplate()
        };
        Grid.SetRow(_resultsList, 1);
        body.Children.Add(_resultsList);

        var hint = new TextBlock
        {
            Text = totalPages > 0 ? $"Type a tool, tab, bookmark, or :1-{totalPages} to jump  •  Enter to run" : "Type any command  •  Enter to run  •  Esc to close",
            FontSize = 11.4,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        var runBtn = new Button { Content = "Run", IsDefault = true, Padding = new Thickness(16, 5, 16, 5), FontWeight = FontWeights.SemiBold };
        Border footer = DialogChrome.CreateActionBar([hint], [runBtn], topMargin: 8);
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);

        _searchBox.TextChanged += (_, _) => RebuildList(_searchBox.Text);
        _searchBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Down && _resultsList.Items.Count > 0)
            {
                _resultsList.SelectedIndex = Math.Min(_resultsList.Items.Count - 1, _resultsList.SelectedIndex + 1);
                _resultsList.ScrollIntoView(_resultsList.SelectedItem);
                e.Handled = true;
            }
            else if (e.Key == Key.Up && _resultsList.Items.Count > 0)
            {
                _resultsList.SelectedIndex = Math.Max(0, _resultsList.SelectedIndex - 1);
                _resultsList.ScrollIntoView(_resultsList.SelectedItem);
                e.Handled = true;
            }
        };
        _resultsList.MouseDoubleClick += (_, _) => ExecuteSelection();
        runBtn.Click += (_, _) => ExecuteSelection();
        Loaded += (_, _) => _searchBox.Focus();

        RebuildList(string.Empty);
    }

    private void RebuildList(string query)
    {
        string q = (query ?? string.Empty).Trim();
        _resultsList.Items.Clear();

        if (q.StartsWith(':') && int.TryParse(q[1..], out int pg) && _totalPages > 0)
        {
            int clamped = Math.Clamp(pg, 1, _totalPages);
            _filtered = [new PaletteEntry("Go to Page", $"Jump to Page {clamped} of {_totalPages}", "", "Enter", () => _jumpToPage?.Invoke(clamped))];
        }
        else if (string.IsNullOrEmpty(q))
        {
            _filtered = _allEntries.Take(18).ToList();
        }
        else
        {
            _filtered = _allEntries
                .Where(e => e.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            e.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            e.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                .Take(18)
                .ToList();
        }

        foreach (PaletteEntry item in _filtered)
            _resultsList.Items.Add(item);
        if (_resultsList.Items.Count > 0) _resultsList.SelectedIndex = 0;
    }

    private static DataTemplate BuildPaletteItemTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        var c0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c0.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c1.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        var c2 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c2.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        grid.AppendChild(c0);
        grid.AppendChild(c1);
        grid.AppendChild(c2);

        var catPill = new FrameworkElementFactory(typeof(Border));
        catPill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        catPill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        catPill.SetValue(Border.PaddingProperty, new Thickness(6, 1.5, 6, 1.5));
        catPill.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        catPill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        catPill.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        catPill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        catPill.SetValue(Grid.ColumnProperty, 0);

        var catTxt = new FrameworkElementFactory(typeof(TextBlock));
        catTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(PaletteEntry.Category)));
        catTxt.SetValue(TextBlock.FontSizeProperty, 10.4);
        catTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        catTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazBetaFgBrush");
        catPill.AppendChild(catTxt);
        grid.AppendChild(catPill);

        var titleTxt = new FrameworkElementFactory(typeof(TextBlock));
        titleTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(PaletteEntry.Title)));
        titleTxt.SetValue(TextBlock.FontSizeProperty, 12.2);
        titleTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        titleTxt.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        titleTxt.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        titleTxt.SetValue(Grid.ColumnProperty, 1);
        grid.AppendChild(titleTxt);

        var keyCap = new FrameworkElementFactory(typeof(Border));
        keyCap.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        keyCap.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        keyCap.SetValue(Border.PaddingProperty, new Thickness(6, 1.5, 6, 1.5));
        keyCap.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        keyCap.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        keyCap.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        keyCap.SetValue(Grid.ColumnProperty, 2);
        var keyStyle = new Style(typeof(Border));
        var nullTrig = new DataTrigger { Binding = new System.Windows.Data.Binding(nameof(PaletteEntry.Shortcut)), Value = null };
        nullTrig.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed));
        var emptyTrig = new DataTrigger { Binding = new System.Windows.Data.Binding(nameof(PaletteEntry.Shortcut)), Value = "" };
        emptyTrig.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed));
        keyStyle.Triggers.Add(nullTrig);
        keyStyle.Triggers.Add(emptyTrig);
        keyCap.SetValue(FrameworkElement.StyleProperty, keyStyle);

        var scTxt = new FrameworkElementFactory(typeof(TextBlock));
        scTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(PaletteEntry.Shortcut)));
        scTxt.SetValue(TextBlock.FontSizeProperty, 10.4);
        scTxt.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas, Segoe UI"));
        scTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        keyCap.AppendChild(scTxt);
        grid.AppendChild(keyCap);

        return new DataTemplate { VisualTree = grid };
    }

    private void ExecuteSelection()
    {
        string q = _searchBox.Text.Trim();
        if (q.StartsWith(':') && int.TryParse(q[1..], out int pg) && _totalPages > 0)
        {
            JumpPageNumber = Math.Clamp(pg, 1, _totalPages);
            DialogResult = true;
            return;
        }
        if (_resultsList.SelectedIndex >= 0 && _resultsList.SelectedIndex < _filtered.Count)
        {
            SelectedEntry = _filtered[_resultsList.SelectedIndex];
            DialogResult = true;
        }
    }
}

public sealed class PdfInspectorDialog : FluentWindow
{
    public bool ExtractImagesRequested { get; private set; }

    public PdfInspectorDialog(PdfDocumentInspection info)
    {
        Grid body = DialogChrome.CreateShell(this, $"Document Inspector — {info.FileName}", 580);
        var stack = new StackPanel();

        var gridCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 12)
        };
        gridCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        gridCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

        var rows = new StackPanel();
        void AddRow(string label, string value)
        {
            var dp = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var l = new TextBlock { Text = label, Width = 175, FontSize = 12, Opacity = 0.72 };
            DockPanel.SetDock(l, Dock.Left);
            dp.Children.Add(l);
            dp.Children.Add(new TextBlock { Text = value, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            rows.Children.Add(dp);
        }

        string sizeStr = info.FileBytes >= 1024 * 1024
            ? $"{info.FileBytes / (1024.0 * 1024.0):0.00} MB ({info.FileBytes:N0} bytes)"
            : $"{info.FileBytes / 1024.0:0.0} KB ({info.FileBytes:N0} bytes)";

        AddRow("File Size:", sizeStr);
        AddRow("Pages & Orientation:", $"{info.PageCount} total  ({info.PortraitPages} Portrait, {info.LandscapePages} Landscape)");
        AddRow("Page Dimensions:", info.PageSizeSummary);
        AddRow("Text vs Scanned:", $"{info.DigitalPages} digital vector  •  {info.ScannedImageOnlyPages} scanned / image-only");
        AddRow("Embedded Images:", $"{info.EmbeddedImageCount} image object(s)");
        AddRow("Interactive Forms:", $"{info.FormFieldCount} AcroForm field(s)");
        AddRow("Annotations / Marks:", $"{info.AnnotationCount} annotation(s)  •  {info.BookmarkCount} bookmark(s)");
        AddRow("Security & DSC:", $"{(info.IsEncrypted ? "Password Encrypted" : "Unencrypted")}  •  {info.SignatureCount} digital signature(s)");
        if (!string.IsNullOrWhiteSpace(info.Metadata.Creator) || !string.IsNullOrWhiteSpace(info.Metadata.Producer))
            AddRow("Creator / Producer:", $"{info.Metadata.Creator} / {info.Metadata.Producer}".Trim(' ', '/'));
        if (!string.IsNullOrWhiteSpace(info.Metadata.Author))
            AddRow("Author:", info.Metadata.Author);

        gridCard.Child = rows;
        stack.Children.Add(gridCard);

        var footer = new DockPanel { LastChildFill = false };
        var extractBtn = new Button
        {
            Content = $"Extract All Images ({info.EmbeddedImageCount})...",
            IsEnabled = info.EmbeddedImageCount > 0,
            Padding = new Thickness(12, 6, 12, 6)
        };
        extractBtn.Click += (_, _) => { ExtractImagesRequested = true; DialogResult = true; };
        DockPanel.SetDock(extractBtn, Dock.Left);

        var closeBtn = new Button { Content = "Close", IsDefault = true, IsCancel = true, Padding = new Thickness(18, 6, 18, 6) };
        DockPanel.SetDock(closeBtn, Dock.Right);

        footer.Children.Add(extractBtn);
        footer.Children.Add(closeBtn);
        stack.Children.Add(footer);
        body.Children.Add(stack);
    }
}

public sealed class SupportReportDialog : FluentWindow
{
    public SupportReportDialog()
    {
        Grid body = DialogChrome.CreateShell(this, "Report an Issue & Diagnostics", 560);
        var stack = new StackPanel();

        stack.Children.Add(new TextBlock
        {
            Text = "Export a clean diagnostic bundle (app version, Windows info, and recent error logs — never includes your PDF documents) to share with support.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.84,
            Margin = new Thickness(0, 0, 0, 12)
        });

        string sysInfo = $"KoraKagaz v{AppUpdaterService.CurrentVersion} (Built by SmartestYeoman • Contributor: Gemini)\nOS: {Environment.OSVersion}\nRuntime: .NET {Environment.Version} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})\nLog file: {AppLogger.CurrentLogFile}";
        var infoBox = new TextBox
        {
            Text = sysInfo,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Padding = new Thickness(10, 8, 10, 8),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        };
        stack.Children.Add(infoBox);

        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        var exportBtn = new Button { Content = "Export Diagnostic Log (.txt)...", Padding = new Thickness(12, 6, 12, 6), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 6) };
        var copyBtn = new Button { Content = "Copy Support Summary", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 6) };
        var folderBtn = new Button { Content = "Open Logs Folder", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 0, 6) };

        exportBtn.Click += (_, _) =>
        {
            var sfd = new SaveFileDialog
            {
                Title = "Save KoraKagaz Support Log",
                FileName = $"KoraKagaz_Support_{DateTime.Now:yyyyMMdd_HHmm}.txt",
                Filter = "Text Log (*.txt)|*.txt"
            };
            if (sfd.ShowDialog(this) == true)
            {
                try
                {
                    System.IO.File.WriteAllText(sfd.FileName, AppLogger.BuildAuditReport(250), System.Text.Encoding.UTF8);
                    MessageBox.Show(this, $"Support log saved to:\n{sfd.FileName}", "Diagnostic Log Exported", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"Could not export log: {ex.Message}", "Export Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        };
        copyBtn.Click += (_, _) =>
        {
            if (PdfViewControl.TrySetClipboardText(AppLogger.BuildAuditReport(250)))
                copyBtn.Content = "Copied ✓";
        };
        folderBtn.Click += (_, _) => AppLogger.OpenLogFolder();

        actions.Children.Add(exportBtn);
        actions.Children.Add(copyBtn);
        actions.Children.Add(folderBtn);
        stack.Children.Add(actions);

        var closeBtn = new Button { Content = "Close", IsDefault = true, IsCancel = true, Padding = new Thickness(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Right };
        stack.Children.Add(closeBtn);
        body.Children.Add(stack);
    }
}

public sealed class DeveloperDiagnosticsDialog : FluentWindow
{
    public DeveloperDiagnosticsDialog(Action onRunAuditCapture, Action onOpenAuditLog)
    {
        Grid body = DialogChrome.CreateShell(this, "Developer Diagnostics (Internal)", 460);
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = "Hidden internal QA tools (shortcut: Ctrl+Shift+Alt+D).",
            Opacity = 0.78,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var auditBtn = new Button { Content = "Run Full UI Screenshot & Layout Audit", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 8), HorizontalContentAlignment = HorizontalAlignment.Left };
        var logBtn = new Button { Content = "Open Action & Error Audit Log", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 14), HorizontalContentAlignment = HorizontalAlignment.Left };
        auditBtn.Click += (_, _) => { Close(); onRunAuditCapture(); };
        logBtn.Click += (_, _) => { Close(); onOpenAuditLog(); };
        stack.Children.Add(auditBtn);
        stack.Children.Add(logBtn);

        var closeBtn = new Button { Content = "Close", IsDefault = true, IsCancel = true, Padding = new Thickness(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Right };
        stack.Children.Add(closeBtn);
        body.Children.Add(stack);
    }
}


// ===========================================================================
// Fillable Form & Empty DSC Signature Box Designer Dialog
// ===========================================================================
public sealed class FormDesignerDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly List<FormFieldDesignSpec> _queued = [];
    private readonly ListBox _queueList;
    private readonly ComboBox _typeCombo;
    private readonly TextBox _nameBox;
    private readonly TextBox _tipBox;
    private readonly TextBox _optsBox;
    private readonly TextBox _pageBox;
    private readonly ComboBox _posCombo;
    private readonly Button _removeBtn;

    public List<FormFieldDesignSpec> DesignedFields => [.. _queued];

    public FormDesignerDialog(PdfEngine engine, int currentPage1Based)
    {
        _engine = engine;
        int curPg = Math.Clamp(currentPage1Based, 1, Math.Max(1, engine.PageCount));

        Grid body = DialogChrome.CreateShell(this, $"Form & Signature Field Designer — {engine.FileName}", 760, 590, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Field Builder Card with Quick CA Presets in Header
        var form = new StackPanel();
        var presetBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        presetBar.Children.Add(new TextBlock { Text = "Quick CA Presets:", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, FontSize = 11.6, Margin = new Thickness(0, 0, 8, 4) });

        var preset2Sig = new Button { Content = "+ Client & Auditor DSC Boxes", Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5, Margin = new Thickness(0, 0, 6, 4) };
        preset2Sig.Click += (_, _) => AddCaMultiSignPreset(twoDirectors: false);

        var preset3Sig = new Button { Content = "+ 2 Directors & Auditor (Sec. 134)", Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5, Margin = new Thickness(0, 0, 6, 4) };
        preset3Sig.Click += (_, _) => AddCaMultiSignPreset(twoDirectors: true);

        presetBar.Children.Add(preset2Sig);
        presetBar.Children.Add(preset3Sig);
        form.Children.Add(presetBar);

        var row1 = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });

        _typeCombo = new ComboBox { FontSize = 12 };
        _typeCombo.Items.Add("Empty DSC Box (/FT /Sig)");
        _typeCombo.Items.Add("Text Input Field");
        _typeCombo.Items.Add("Multiline Text Area");
        _typeCombo.Items.Add("Checkbox");
        _typeCombo.Items.Add("Dropdown List");
        _typeCombo.Items.Add("Date Input (DD/MM/YYYY)");
        _typeCombo.Items.Add("Radio Button Group");
        _typeCombo.SelectedIndex = 0;

        _nameBox = new TextBox { Text = "Director_Signature", FontSize = 12 };
        _tipBox = new TextBox { Text = "Director / Authorized Signatory", FontSize = 12 };

        static StackPanel FieldStack(string lbl, UIElement ctrl)
        {
            var s = new StackPanel();
            s.Children.Add(new TextBlock { Text = lbl, FontSize = 11.2, Opacity = 0.78, Margin = new Thickness(0, 0, 0, 3) });
            s.Children.Add(ctrl);
            return s;
        }

        var fType = FieldStack("Field Type:", _typeCombo);
        var fName = FieldStack("Field Name (ID):", _nameBox);
        var fTip = FieldStack("Label / Tooltip:", _tipBox);
        Grid.SetColumn(fType, 0); Grid.SetColumn(fName, 2); Grid.SetColumn(fTip, 4);
        row1.Children.Add(fType); row1.Children.Add(fName); row1.Children.Add(fTip);
        form.Children.Add(row1);

        var row2 = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });

        _pageBox = new TextBox { Text = curPg.ToString(), FontSize = 12 };
        _posCombo = new ComboBox { FontSize = 12 };
        _posCombo.Items.Add("Bottom Left");
        _posCombo.Items.Add("Bottom Center");
        _posCombo.Items.Add("Bottom Right");
        _posCombo.Items.Add("Middle Left");
        _posCombo.Items.Add("Middle Right");
        _posCombo.Items.Add("Top Right");
        _posCombo.SelectedIndex = 2;

        _optsBox = new TextBox { Text = "Option 1, Option 2, Option 3", FontSize = 12, IsEnabled = false };

        var fPg = FieldStack($"Page (1-{engine.PageCount}):", _pageBox);
        var fPos = FieldStack("Placement Slot:", _posCombo);
        var fOpts = FieldStack("Dropdown / Radio Options (comma-separated):", _optsBox);
        Grid.SetColumn(fPg, 0); Grid.SetColumn(fPos, 2); Grid.SetColumn(fOpts, 4);
        row2.Children.Add(fPg); row2.Children.Add(fPos); row2.Children.Add(fOpts);
        form.Children.Add(row2);

        _typeCombo.SelectionChanged += (_, _) => _optsBox.IsEnabled = _typeCombo.SelectedIndex is 4 or 6;

        _queueList = new ListBox
        {
            Tag = "Click '+ Queue Field' or a Quick CA Preset above to stage form & DSC fields"
        };
        _queueList.KeyDown += (_, e) => { if (e.Key == Key.Delete && _queueList.SelectedIndex >= 0 && _queueList.SelectedIndex < _queued.Count) { e.Handled = true; _queued.RemoveAt(_queueList.SelectedIndex); RefreshQueue(); } };

        var addRow = new StackPanel { Orientation = Orientation.Horizontal };
        var addFieldBtn = new Button { Content = "+ Queue Field", Padding = new Thickness(12, 5, 12, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0) };
        addFieldBtn.Click += (_, _) => QueueCurrentField();
        _removeBtn = new Button { Content = "Remove Selected", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };
        _removeBtn.Click += (_, _) =>
        {
            int idx = _queueList.SelectedIndex;
            if (idx >= 0 && idx < _queued.Count) { _queued.RemoveAt(idx); RefreshQueue(); }
        };
        _queueList.SelectionChanged += (_, _) => _removeBtn.IsEnabled = _queueList.SelectedIndex >= 0 && _queueList.SelectedIndex < _queued.Count;
        addRow.Children.Add(addFieldBtn);
        addRow.Children.Add(_removeBtn);
        form.Children.Add(addRow);

        Border builderCard = DialogChrome.SectionCard(
            "1. Design Field or Empty DSC Slot",
            "Add interactive AcroForm fields or clickable DSC signature boxes",
            form);
        Grid.SetRow(builderCard, 0);
        body.Children.Add(builderCard);

        Grid.SetRow(_queueList, 1);
        body.Children.Add(_queueList);

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        var applyBtn = new Button { Content = "Embed Fields into PDF", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        applyBtn.Click += (_, _) =>
        {
            if (_queued.Count == 0) QueueCurrentField();
            if (_queued.Count > 0) DialogResult = true;
        };
        Border actionBar = DialogChrome.CreateActionBar(null, [cancelBtn, applyBtn]);
        Grid.SetRow(actionBar, 2);
        body.Children.Add(actionBar);
    }

    private int ParseTargetPageIndex()
    {
        if (!int.TryParse(_pageBox.Text.Trim(), out int p) || p < 1 || p > _engine.PageCount)
            return Math.Clamp(_engine.PageCount - 1, 0, Math.Max(0, _engine.PageCount - 1));
        return p - 1;
    }

    private string MakeUniqueFieldName(string rawName)
    {
        string baseName = string.IsNullOrWhiteSpace(rawName) ? "Field" : rawName.Trim();
        if (!_queued.Any(q => q.FieldName.Equals(baseName, StringComparison.OrdinalIgnoreCase)))
            return baseName;
        int n = 2;
        while (_queued.Any(q => q.FieldName.Equals($"{baseName}_{n}", StringComparison.OrdinalIgnoreCase)))
            n++;
        return $"{baseName}_{n}";
    }

    private void AddCaMultiSignPreset(bool twoDirectors)
    {
        int pIdx = ParseTargetPageIndex();
        PdfPageSize sz = _engine.PageSizes[pIdx];
        double margin = Math.Min(34.0, Math.Max(6.0, Math.Min(sz.WidthPt, sz.HeightPt) * 0.08));
        double h = Math.Min(64.0, Math.Max(20.0, sz.HeightPt - margin * 2.0));

        if (twoDirectors)
        {
            double gap = Math.Min(12.0, Math.Max(4.0, sz.WidthPt * 0.02));
            double boxW = Math.Max(24.0, (sz.WidthPt - margin * 2.0 - gap * 2.0) / 3.0);
            _queued.Add(new FormFieldDesignSpec(FormDesignerFieldType.SignatureBox, MakeUniqueFieldName("Director_1_DSC"), "Director 1 Signature", pIdx, new PdfRect(margin, margin + h, margin + boxW, margin)));
            _queued.Add(new FormFieldDesignSpec(FormDesignerFieldType.SignatureBox, MakeUniqueFieldName("Director_2_DSC"), "Director 2 Signature", pIdx, new PdfRect(margin + boxW + gap, margin + h, margin + boxW * 2 + gap, margin)));
            _queued.Add(new FormFieldDesignSpec(FormDesignerFieldType.SignatureBox, MakeUniqueFieldName("Statutory_Auditor_DSC"), "Chartered Accountant (Auditor)", pIdx, new PdfRect(Math.Max(margin, sz.WidthPt - margin - boxW), margin + h, sz.WidthPt - margin, margin)));
        }
        else
        {
            double gap = Math.Min(24.0, Math.Max(6.0, sz.WidthPt * 0.04));
            double boxW = Math.Max(24.0, Math.Min(220.0, (sz.WidthPt - margin * 2.0 - gap) * 0.5));
            _queued.Add(new FormFieldDesignSpec(FormDesignerFieldType.SignatureBox, MakeUniqueFieldName("Client_Signatory_DSC"), "Client / Director Signature", pIdx, new PdfRect(margin, margin + h, margin + boxW, margin)));
            _queued.Add(new FormFieldDesignSpec(FormDesignerFieldType.SignatureBox, MakeUniqueFieldName("Statutory_Auditor_DSC"), "Chartered Accountant (Auditor)", pIdx, new PdfRect(Math.Max(margin, sz.WidthPt - margin - boxW), margin + h, sz.WidthPt - margin, margin)));
        }
        RefreshQueue();
    }

    internal void QueueCurrentField()
    {
        int pIdx = ParseTargetPageIndex();
        PdfPageSize sz = _engine.PageSizes[pIdx];
        FormDesignerFieldType kind = _typeCombo.SelectedIndex switch
        {
            1 => FormDesignerFieldType.Text,
            2 => FormDesignerFieldType.MultilineText,
            3 => FormDesignerFieldType.CheckBox,
            4 => FormDesignerFieldType.Dropdown,
            5 => FormDesignerFieldType.DateField,
            6 => FormDesignerFieldType.RadioGroup,
            _ => FormDesignerFieldType.SignatureBox
        };

        double rawW = kind switch
        {
            FormDesignerFieldType.CheckBox => 18.0,
            FormDesignerFieldType.SignatureBox => 210.0,
            FormDesignerFieldType.DateField => 130.0,
            _ => 200.0
        };
        double rawH = kind switch
        {
            FormDesignerFieldType.CheckBox => 18.0,
            FormDesignerFieldType.SignatureBox => 64.0,
            FormDesignerFieldType.MultilineText => 62.0,
            _ => 24.0
        };

        double w = Math.Min(rawW, Math.Max(14.0, sz.WidthPt - 12.0));
        double h = Math.Min(rawH, Math.Max(14.0, sz.HeightPt - 12.0));

        // Offset stacked fields slightly so multiple queued fields in the same slot don't overlap
        int sameSlot = _queued.Count(q => q.PageIndex == pIdx);
        double dy = (sameSlot % 4) * (h + 10.0);
        double m = Math.Min(36.0, Math.Max(4.0, Math.Min(sz.WidthPt - w, sz.HeightPt - h) * 0.5));
        double maxBottom = Math.Max(m, sz.HeightPt - m - h);

        double left = _posCombo.SelectedIndex switch
        {
            0 or 3 => m,
            1 => Math.Max(m, (sz.WidthPt - w) * 0.5),
            _ => Math.Max(m, sz.WidthPt - m - w)
        };
        double bottom = _posCombo.SelectedIndex switch
        {
            5 => Math.Clamp(sz.HeightPt - m - h - dy, m, maxBottom),
            3 or 4 => Math.Clamp(sz.HeightPt * 0.5 - dy, m, maxBottom),
            _ => Math.Clamp(m + dy, m, maxBottom)
        };

        string[]? opts = kind is FormDesignerFieldType.Dropdown or FormDesignerFieldType.RadioGroup
            ? _optsBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;
        if (kind == FormDesignerFieldType.RadioGroup && (opts is null || opts.Length < 2))
            opts = ["Option 1", "Option 2"];

        _queued.Add(new FormFieldDesignSpec(
            kind,
            MakeUniqueFieldName(_nameBox.Text),
            _tipBox.Text.Trim(),
            pIdx,
            new PdfRect(left, bottom + h, left + w, bottom),
            DefaultValue: kind == FormDesignerFieldType.DateField ? WindowsDateTime.FormatDate(DateTime.Now) : "",
            DropdownOptions: opts));
        RefreshQueue();
    }

    private void RefreshQueue()
    {
        _queueList.Items.Clear();
        _removeBtn.IsEnabled = false;
        foreach (FormFieldDesignSpec sp in _queued)
            _queueList.Items.Add($"p.{sp.PageIndex + 1}  [{sp.FieldType}]  {sp.FieldName}  —  \"{sp.TooltipOrPlaceholder}\"");
    }
}


// ===========================================================================
// Unified Settings, Performance & Privacy Dialog
// ===========================================================================
public sealed class SettingsDialog : FluentWindow
{

    private readonly ComboBox _ocrLangCombo;
    private readonly ComboBox _cacheBudgetCombo;
    private readonly CheckBox _chkCrashRecovery;
    private readonly CheckBox _chkSaveAsCopy;
    private readonly CheckBox _chkBackupBeforeOverwrite;
    private readonly CheckBox _chkStrictOffline;
    private readonly CheckBox _chkAutoCheckDeps;
    private readonly CheckBox _chkAutoCheckAppUpdates;
    private readonly CheckBox _chkIncludePreReleases;
    private readonly CheckBox _chkOpenEachNewWindow;
    private readonly CheckBox _chkShowSidebarDefault;
    private readonly CheckBox _chkReducedMotion;
    private readonly TextBlock _purgeStatusText;

    public string SelectedOcrLanguageTag => _ocrLangCombo.SelectedIndex switch { 1 => "en", 2 => "hi", _ => "auto-bilingual" };
    public int SelectedPageCacheBudget => _cacheBudgetCombo.SelectedIndex switch { 0 => 8, 2 => 24, 3 => 40, _ => 16 };
    public bool SelectedCrashRecovery => _chkCrashRecovery.IsChecked == true;
    public bool SelectedDefaultSaveAsCopy => _chkSaveAsCopy.IsChecked == true;
    public bool SelectedBackupBeforeOverwrite => _chkBackupBeforeOverwrite.IsChecked == true;
    public bool SelectedStrictOfflineMode => _chkStrictOffline.IsChecked == true;
    public bool SelectedAutoCheckDeps => _chkAutoCheckDeps.IsChecked == true;
    public bool SelectedAutoCheckAppUpdates => _chkAutoCheckAppUpdates.IsChecked == true;
    public bool SelectedIncludePreReleases => _chkIncludePreReleases.IsChecked == true;
    public bool SelectedOpenEachPdfInNewWindow => _chkOpenEachNewWindow.IsChecked == true;
    public bool SelectedShowSidebarByDefault => _chkShowSidebarDefault.IsChecked == true;
    public bool SelectedReducedMotion => _chkReducedMotion.IsChecked == true;

    public SettingsDialog(bool defaultSaveAsCopy, bool openEachPdfInNewWindow = false, Func<bool>? confirmBeforeInstall = null, bool backupBeforeOverwrite = false)
    {
        Grid body = DialogChrome.CreateShell(this, "KoraKagaz Settings & Privacy", 660, 670, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var stack = new StackPanel { Margin = new Thickness(0, 0, 6, 4) };

        static StackPanel MakeRow(string lbl, UIElement c)
        {
            var s = new StackPanel();
            s.Children.Add(new TextBlock { Text = lbl, FontSize = 11.4, Opacity = 0.78, Margin = new Thickness(0, 0, 0, 3) });
            s.Children.Add(c);
            return s;
        }

        // Card 1: Offline OCR & Large-File Memory Budget
        var perfGrid = new Grid();
        perfGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        perfGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        perfGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _ocrLangCombo = new ComboBox { FontSize = 12 };
        _ocrLangCombo.Items.Add("Auto Bilingual (Hindi + English)");
        _ocrLangCombo.Items.Add("English Only");
        _ocrLangCombo.Items.Add("Hindi Only (हिन्दी)");
        _ocrLangCombo.SelectedIndex = PdfOcrService.DefaultLanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1
                                    : PdfOcrService.DefaultLanguageTag.StartsWith("hi", StringComparison.OrdinalIgnoreCase) ? 2 : 0;

        _cacheBudgetCombo = new ComboBox { FontSize = 12 };
        _cacheBudgetCombo.Items.Add("Low RAM (8 pages — 1000+ pg)");
        _cacheBudgetCombo.Items.Add("Balanced (16 pages — Recommended)");
        _cacheBudgetCombo.Items.Add("Fast Scroll (24 pages)");
        _cacheBudgetCombo.Items.Add("Max Smoothness (40 pages)");
        int curBudget = PdfViewControl.PageCacheBudget;
        _cacheBudgetCombo.SelectedIndex = curBudget <= 10 ? 0 : curBudget <= 20 ? 1 : curBudget <= 30 ? 2 : 3;

        var pOcr = MakeRow("Default Offline OCR Language:", _ocrLangCombo);
        var pMem = MakeRow("Page Cache Size:", _cacheBudgetCombo);
        Grid.SetColumn(pOcr, 0); Grid.SetColumn(pMem, 2);
        perfGrid.Children.Add(pOcr); perfGrid.Children.Add(pMem);

        var hw = HardwareProfile.Current;
        var perfContainer = new StackPanel();
        perfContainer.Children.Add(perfGrid);
        perfContainer.Children.Add(new TextBlock
        {
            Text = $"Auto-tuned for this PC: {hw.Tier} profile ({hw.TotalRamGb:0.#} GB RAM, {hw.LogicalCores} cores) — PDFs over {hw.StreamThresholdBytes / (1024 * 1024)} MB stream directly from disk.",
            FontSize = 11.2,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        });
        stack.Children.Add(DialogChrome.SectionCard("OCR & Performance", "Local offline OCR language and automatic hardware memory tuning", perfContainer));

        // Card 2: Workspace, Saving & Recovery
        var wsStack = new StackPanel();
        _chkShowSidebarDefault = new CheckBox
        {
            Content = "Show Pages & Bookmarks sidebar by default when opening PDFs",
            IsChecked = PdfViewControl.ShowSidebarByDefault,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 7)
        };
        _chkReducedMotion = new CheckBox
        {
            Content = "Reduce visual animations (instant transitions)",
            IsChecked = MotionEffects.ReducedMotion,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 7)
        };
        _chkOpenEachNewWindow = new CheckBox
        {
            Content = "Open each PDF in a new window by default (unchecked = tabs in one window)",
            IsChecked = openEachPdfInNewWindow,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 7)
        };
        _chkSaveAsCopy = new CheckBox
        {
            Content = "Always prompt Save As Copy on Ctrl+S (never overwrite original by default)",
            IsChecked = defaultSaveAsCopy,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 7)
        };
        _chkBackupBeforeOverwrite = new CheckBox
        {
            Content = "Keep a .bak safety backup before overwriting an existing PDF in place",
            IsChecked = backupBeforeOverwrite,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 7)
        };
        _chkCrashRecovery = new CheckBox
        {
            Content = "Enable DPAPI-encrypted crash auto-recovery for unsaved edits (wiped on exit)",
            IsChecked = SessionRecoveryStore.Enabled,
            FontSize = 12
        };
        wsStack.Children.Add(_chkShowSidebarDefault);
        wsStack.Children.Add(_chkReducedMotion);
        wsStack.Children.Add(_chkOpenEachNewWindow);
        wsStack.Children.Add(_chkSaveAsCopy);
        wsStack.Children.Add(_chkBackupBeforeOverwrite);
        wsStack.Children.Add(_chkCrashRecovery);
        stack.Children.Add(DialogChrome.SectionCard("Workspace, Saving & Crash Recovery", null, wsStack));

        // Card 3: Privacy & Updates (Advanced Maintenance tucked behind Expander)
        var privStack = new StackPanel();
        _chkStrictOffline = new CheckBox
        {
            Content = "Strict offline mode (disable all update & online certificate checks)",
            IsChecked = PdfSignatureService.StrictOfflineRevocation,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 7)
        };
        _chkAutoCheckAppUpdates = new CheckBox
        {
            Content = "Check for KoraKagaz app updates automatically on startup",
            IsChecked = AppUpdaterService.AutoCheckEnabled,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8)
        };
        _chkIncludePreReleases = new CheckBox
        {
            Content = "Include pre-release / preview builds when checking for updates",
            IsChecked = AppUpdaterService.IncludePreReleases,
            FontSize = 11.8,
            Margin = new Thickness(0, 0, 0, 6)
        };
        _chkAutoCheckDeps = new CheckBox
        {
            Content = "Auto-check bundled PDF/OCR engine updates weekly",
            IsChecked = DependencyUpdaterService.AutoCheckEnabled,
            FontSize = 11.8,
            Margin = new Thickness(0, 0, 0, 8)
        };
        privStack.Children.Add(_chkStrictOffline);
        privStack.Children.Add(_chkAutoCheckAppUpdates);

        var primaryActRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var appUpdatesBtn = new Button
        {
            Content = "Check for Updates...",
            Padding = new Thickness(11, 5, 11, 5),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 8, 4),
            ToolTip = "Check for new KoraKagaz releases & changelogs"
        };
        appUpdatesBtn.Click += (_, _) =>
        {
            var updDlg = new AppUpdateDialog(autoCheckOnOpen: true, confirmBeforeInstall: confirmBeforeInstall) { Owner = this };
            updDlg.ShowDialog();
            _chkAutoCheckAppUpdates.IsChecked = AppUpdaterService.AutoCheckEnabled;
            _chkIncludePreReleases.IsChecked = AppUpdaterService.IncludePreReleases;
        };
        primaryActRow.Children.Add(appUpdatesBtn);
        privStack.Children.Add(primaryActRow);

        var advMaintStack = new StackPanel { Margin = new Thickness(0, 6, 0, 2) };
        advMaintStack.Children.Add(_chkIncludePreReleases);
        advMaintStack.Children.Add(_chkAutoCheckDeps);

        var actionsWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        var enginesBtn = new Button
        {
            Content = "Engines & Dependencies...",
            Padding = new Thickness(11, 5, 11, 5),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 8, 4),
            ToolTip = "Inspect bundled PDFium, QPDF & Tesseract versions"
        };
        enginesBtn.Click += (_, _) =>
        {
            var depDlg = new EnginesAndDependenciesDialog { Owner = this };
            depDlg.ShowDialog();
            _chkAutoCheckDeps.IsChecked = DependencyUpdaterService.AutoCheckEnabled;
        };
        var purgeBtn = new Button { Content = "Purge Temp & Recovery Data Now", Padding = new Thickness(11, 5, 11, 5), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) };
        _purgeStatusText = new TextBlock { Text = "", FontSize = 11.3, Opacity = 0.80, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        purgeBtn.Click += (_, _) =>
        {
            int n = SessionRecoveryStore.PurgeAll();
            _purgeStatusText.Text = n > 0 ? $"Purged {n} temporary file(s) cleanly." : "Already clean (0 temporary files).";
            _purgeStatusText.Visibility = Visibility.Visible;
        };
        actionsWrap.Children.Add(enginesBtn);
        actionsWrap.Children.Add(purgeBtn);
        advMaintStack.Children.Add(actionsWrap);
        advMaintStack.Children.Add(_purgeStatusText);

        privStack.Children.Add(new Expander
        {
            Header = "Advanced Maintenance & Engine Diagnostics",
            FontSize = 11.8,
            IsExpanded = false,
            Content = advMaintStack
        });

        stack.Children.Add(DialogChrome.SectionCard(
            "Privacy & Updates",
            "100% Offline • Zero Cloud Uploads • Zero Telemetry",
            privStack,
            margin: new Thickness(0, 0, 0, 2)));

        scroll.Content = stack;
        Grid.SetRow(scroll, 0);
        body.Children.Add(scroll);

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        var saveBtn = new Button { Content = "Save Settings", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        saveBtn.Click += (_, _) => { DialogResult = true; };
        Border actionBar = DialogChrome.CreateActionBar(null, [cancelBtn, saveBtn]);
        Grid.SetRow(actionBar, 1);
        body.Children.Add(actionBar);
    }
}
