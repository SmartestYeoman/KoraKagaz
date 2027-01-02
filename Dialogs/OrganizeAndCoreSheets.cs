using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Grid = System.Windows.Controls.Grid;
using ListBox = System.Windows.Controls.ListBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using PasswordBox = System.Windows.Controls.PasswordBox;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

// ===========================================================================
// Merge PDFs Studio (Master-Detail File Queue + Page-Range Editor)
// ===========================================================================
public sealed class MergeDialog : FluentWindow
{
    public sealed class MergeRow
    {
        public required string DisplayName { get; init; }
        public required string FilePath { get; init; }
        public required byte[] Bytes { get; init; }
        public string? Password { get; init; }
        public int PageCount { get; init; }
        public string PageRange { get; set; } = "All";
        public string PageBadge => $"{PageCount} pg";
        public string RangeBadge => $"Pages: {PageRange}";
        public string Summary => $"{PageCount} page{(PageCount == 1 ? "" : "s")}";
    }

    private sealed class MergePreviewPage
    {
        public required MergeRow SourceRow { get; init; }
        public required int SourcePageIndex { get; init; }
        public int RotationDelta { get; set; }
        public BitmapSource? Thumbnail { get; set; }
    }

    private readonly ObservableCollection<MergeRow> _rows = [];
    private readonly List<MergePreviewPage> _previewPages = [];
    private readonly IReadOnlyList<(string Name, string Path, byte[] Bytes, string? Password, int Pages)> _openTabs;
    private readonly ListBox _listBox;
    private readonly TextBox _rangeBox;
    private readonly TextBlock _selectedNameText;
    private readonly TextBlock _totalValText;
    private readonly TextBlock _totalSubText;
    private readonly Button _mergeBtn;
    private readonly ToggleButton _previewToggleBtn;
    private readonly Grid _filesViewHost;
    private readonly DockPanel _previewViewHost;
    private readonly WrapPanel _previewCardsPanel;
    private readonly TextBlock _previewStatusText;
    private int _selectedPreviewIdx = -1;
    private bool _previewDirty = true;
    private bool _previewCustomized;
    private bool _isClosed;
    private CancellationTokenSource? _thumbCts;

    private readonly DialogChrome.StudioShell _shell;
    public List<MergeSource> ResultSources { get; } = [];
    public List<MergePageSpec>? ResultPagePlan { get; private set; }
    internal Func<MergeDialog, DialogChrome.InDialogTaskContext, Task<bool>>? ExecuteInDialogAsync { get; set; }

    public MergeDialog(IReadOnlyList<(string Name, string Path, byte[] Bytes, string? Password, int Pages)> openTabs)
    {
        _openTabs = openTabs;
        var shell = DialogChrome.CreateStudioShell(this, "Merge PDFs", 980, 620, resizable: true, minWidth: 780, minHeight: 500, iconKey: "merge");
        _shell = shell;
        var panes = DialogChrome.CreateMasterDetail(rightWidth: 310);
        shell.Workspace.Children.Add(panes.Root);

        // Left: Top toolbar + Switchable File Queue / Visual Page Arranger
        var leftDock = new DockPanel();
        var topBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var addBtn = DialogChrome.SmallButton("+ Add PDFs...", (_, _) => AddFiles());
        addBtn.Margin = new Thickness(0, 0, 6, 2);
        topBar.Children.Add(addBtn);

        if (_openTabs.Count > 0)
        {
            var addOpenBtn = DialogChrome.SmallButton($"Add Open Tabs ({_openTabs.Count})", (_, _) => AddOpenTabs()).OnlyWhen(() => _openTabs.Any(t => !InList(t)));
            addOpenBtn.Margin = new Thickness(0, 0, 6, 2);
            topBar.Children.Add(addOpenBtn);
        }

        var upBtn = DialogChrome.SmallButton("Move Up", (_, _) => MoveSelected(-1)).OnlyWhen(() => _listBox?.SelectedIndex > 0);
        var dnBtn = DialogChrome.SmallButton("Move Down", (_, _) => MoveSelected(1)).OnlyWhen(() => _listBox?.SelectedIndex >= 0 && _listBox.SelectedIndex < _rows.Count - 1);
        var rmBtn = DialogChrome.SmallButton("Remove", (_, _) => RemoveSelected()).OnlyWhen(() => _listBox?.SelectedIndex >= 0);
        upBtn.Margin = new Thickness(0, 0, 4, 2); dnBtn.Margin = new Thickness(0, 0, 4, 2); rmBtn.Margin = new Thickness(0, 0, 10, 2);
        topBar.Children.Add(upBtn); topBar.Children.Add(dnBtn); topBar.Children.Add(rmBtn);

        _previewToggleBtn = new ToggleButton
        {
            Content = "Preview & Arrange Pages",
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 0, 0, 2),
            ToolTip = "See all pages; move, turn or leave some out before merging"
        };
        if (Application.Current?.TryFindResource("AtelierPillToggle") is Style ptStyle) _previewToggleBtn.Style = ptStyle;
        _previewToggleBtn.Checked += (_, _) => ShowPreviewMode(true);
        _previewToggleBtn.Unchecked += (_, _) => ShowPreviewMode(false);
        topBar.Children.Add(_previewToggleBtn);

        var topBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 9, 14, 7), Child = topBar };
        topBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        DockPanel.SetDock(topBd, Dock.Top);
        leftDock.Children.Add(topBd);

        var centerHost = new Grid();

        // View 1: File Queue
        _filesViewHost = new Grid();
        _listBox = new ListBox
        {
            ItemsSource = _rows,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(14, 10, 14, 10),
            Tag = "Drop PDFs here · Drag rows to change the order",
            ItemTemplate = BuildRowTemplate()
        };
        _listBox.SelectionChanged += (_, _) => SyncSelectedPanel();
        _listBox.KeyDown += (_, e) => { if (e.Key == Key.Delete) { e.Handled = true; RemoveSelected(); } };
        ListBoxDragReorderBehavior.Attach(_listBox, _rows, onReordered: () => { _previewDirty = true; _previewCustomized = false; UpdateSummary(); }, onExternalFilesDropped: AddPaths);
        _filesViewHost.Children.Add(_listBox);
        centerHost.Children.Add(_filesViewHost);

        // View 2: Visual Page Thumbnail Grid (Move Left/Right, Rotate 90°, Delete Page)
        _previewViewHost = new DockPanel { Visibility = Visibility.Collapsed };
        var pTools = new WrapPanel { Margin = new Thickness(14, 8, 14, 6), VerticalAlignment = VerticalAlignment.Center };
        var mvL = DialogChrome.SmallButton("← Move Left", (_, _) => MoveSelectedPreview(-1)).OnlyWhen(() => _selectedPreviewIdx > 0); mvL.Margin = new Thickness(0, 0, 4, 2);
        var mvR = DialogChrome.SmallButton("Move Right →", (_, _) => MoveSelectedPreview(1)).OnlyWhen(() => _selectedPreviewIdx >= 0 && _selectedPreviewIdx < _previewPages.Count - 1); mvR.Margin = new Thickness(0, 0, 6, 2);
        var rotBtn = DialogChrome.SmallButton("Rotate 90°", (_, _) => RotateSelectedPreview()); rotBtn.Margin = new Thickness(0, 0, 6, 2);
        var delPgBtn = DialogChrome.SmallButton("Delete Page", (_, _) => DeleteSelectedPreview()); delPgBtn.Margin = new Thickness(0, 0, 10, 2);
        _previewStatusText = new TextBlock { Text = "Click a page to move, turn or delete it", FontSize = 11.2, VerticalAlignment = VerticalAlignment.Center };
        _previewStatusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        pTools.Children.Add(mvL); pTools.Children.Add(mvR); pTools.Children.Add(rotBtn); pTools.Children.Add(delPgBtn); pTools.Children.Add(_previewStatusText);
        DockPanel.SetDock(pTools, Dock.Top);
        _previewViewHost.Children.Add(pTools);

        _previewCardsPanel = new WrapPanel { Margin = new Thickness(14, 4, 14, 12) };
        var pScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _previewCardsPanel };
        _previewViewHost.Children.Add(pScroll);
        centerHost.Children.Add(_previewViewHost);

        leftDock.Children.Add(centerHost);
        panes.LeftPane.Child = leftDock;

        // Right: Selected Range + Live Summary Rail
        var rightGrid = new Grid();
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Pages of This File", 0, 6));
        _selectedNameText = new TextBlock { Text = "Choose a file in the list", FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 8) };
        _selectedNameText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        sp.Children.Add(_selectedNameText);

        sp.Children.Add(DialogChrome.FieldLabel("Pages to include (e.g. All, 1-3, 5)"));
        _rangeBox = new TextBox { Text = "All", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12, IsEnabled = false };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) _rangeBox.FontFamily = mf;
        _rangeBox.TextChanged += (_, _) =>
        {
            if (_listBox.SelectedItem is MergeRow r)
            {
                r.PageRange = string.IsNullOrWhiteSpace(_rangeBox.Text) ? "All" : _rangeBox.Text.Trim();
                _previewDirty = true;
                _previewCustomized = false;
                _listBox.Items.Refresh();
                UpdateSummary();
            }
        };
        sp.Children.Add(_rangeBox);
        DialogChrome.SayIfNoPages(_rangeBox, () => (_listBox.SelectedItem as MergeRow)?.PageCount ?? 0);

        sp.Children.Add(DialogChrome.HairlineDivider(14, 12));
        var tip = new TextBlock
        {
            Text = "Text, links and bookmarks stay as they are. With 'Preview & Arrange Pages' you can also move, turn or leave out single pages.",
            FontSize = 11.2,
            TextWrapping = TextWrapping.Wrap
        };
        tip.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        sp.Children.Add(tip);
        Grid.SetRow(sp, 0);
        rightGrid.Children.Add(sp);

        var metric = DialogChrome.MetricStrip("Result", "0 files · 0 pages", out _totalValText, out _totalSubText, out _, initialDetail: "Add at least 1 PDF to merge.");
        metric.Margin = new Thickness(0, 12, 0, 0);
        Grid.SetRow(metric, 1);
        rightGrid.Children.Add(metric);
        panes.RightPane.Child = rightGrid;

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        _mergeBtn = DialogChrome.PrimaryButton("Merge PDFs...", async (_, _) => await ConfirmMergeAsync());
        shell.SetFooter(null, [cancelBtn, _mergeBtn]);

        foreach (var t in openTabs)
            _rows.Add(new MergeRow { DisplayName = t.Name, FilePath = t.Path, Bytes = t.Bytes, Password = t.Password, PageCount = t.Pages });
        if (_rows.Count > 0) _listBox.SelectedIndex = 0;
        UpdateSummary();

        Closed += (_, _) => { _isClosed = true; _thumbCts?.Cancel(); _thumbCts?.Dispose(); };
    }

    private bool InList((string Name, string Path, byte[] Bytes, string? Password, int Pages) t)
        => _rows.Any(r => (!string.IsNullOrEmpty(t.Path) && string.Equals(r.FilePath, t.Path, StringComparison.OrdinalIgnoreCase)) || ReferenceEquals(r.Bytes, t.Bytes));

    private void AddOpenTabs()
    {
        foreach (var t in _openTabs)
        {
            if (!InList(t))
                _rows.Add(new MergeRow { DisplayName = t.Name, FilePath = t.Path, Bytes = t.Bytes, Password = t.Password, PageCount = t.Pages });
        }
        _previewDirty = true; _previewCustomized = false;
        if (_listBox.SelectedIndex < 0 && _rows.Count > 0) _listBox.SelectedIndex = 0;
        UpdateSummary();
    }

    private void ShowPreviewMode(bool show)
    {
        _filesViewHost.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        _previewViewHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            if (_previewDirty) RebuildPreviewGrid();
            else RenderPreviewCards();
        }
    }

    private void RebuildPreviewGrid()
    {
        _previewPages.Clear();
        foreach (MergeRow row in _rows)
        {
            foreach (int pi in PagesOf(row))
                _previewPages.Add(new MergePreviewPage { SourceRow = row, SourcePageIndex = pi });
        }
        _previewDirty = false;
        _selectedPreviewIdx = _previewPages.Count > 0 ? 0 : -1;
        RenderPreviewCards();
        _ = LoadPreviewThumbnailsAsync();
    }

    private void RenderPreviewCards()
    {
        _previewCardsPanel.Children.Clear();
        for (int i = 0; i < _previewPages.Count; i++)
        {
            int idx = i;
            MergePreviewPage pg = _previewPages[i];
            bool sel = idx == _selectedPreviewIdx;

            var sp = new StackPanel { Width = 104 };
            var img = new System.Windows.Controls.Image { Source = pg.Thumbnail, Stretch = Stretch.Uniform, RenderTransformOrigin = new Point(0.5, 0.5) };
            if (pg.RotationDelta != 0) img.LayoutTransform = new RotateTransform(pg.RotationDelta);
            var imgFrame = new Border { Height = 128, Background = Brushes.White, CornerRadius = new CornerRadius(3), Padding = new Thickness(3), Child = img };
            sp.Children.Add(imgFrame);

            var lbl = new TextBlock { Text = $"{i + 1}. P{pg.SourcePageIndex + 1} · {pg.SourceRow.DisplayName}", FontSize = 10.2, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, sel ? "KoraKagazAccentTextBrush" : "KoraKagazInk2Brush");
            sp.Children.Add(lbl);

            var card = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(sel ? 1.8 : 1),
                Padding = new Thickness(6),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = Cursors.Hand,
                Child = sp
            };
            card.SetResourceReference(Border.BackgroundProperty, sel ? "KoraKagazAccentSoftBrush" : "KoraKagazSurfaceElevBrush");
            card.SetResourceReference(Border.BorderBrushProperty, sel ? "KoraKagazAccentBrush" : "KoraKagazBorderBrush");
            card.MouseLeftButtonDown += (_, _) => { _selectedPreviewIdx = idx; RenderPreviewCards(); };
            _previewCardsPanel.Children.Add(card);
        }
        _previewStatusText.Text = _previewPages.Count == 0
            ? "No pages yet"
            : $"{Words.N(_previewPages.Count, "page")} arranged{(_previewCustomized ? " (custom page order)" : "")}";
    }

    private async Task LoadPreviewThumbnailsAsync()
    {
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = new CancellationTokenSource();
        CancellationToken ct = _thumbCts.Token;

        var snapshot = _previewPages.ToList();
        var grouped = snapshot.GroupBy(p => p.SourceRow).ToList();
        try
        {
            await Task.Run(() =>
            {
                foreach (var grp in grouped)
                {
                    if (ct.IsCancellationRequested) return;
                    using var eng = PdfEngine.OpenBytes(grp.Key.Bytes, grp.Key.FilePath, grp.Key.DisplayName, grp.Key.Password);
                    foreach (MergePreviewPage pg in grp)
                    {
                        if (ct.IsCancellationRequested) return;
                        if (pg.Thumbnail is null && pg.SourcePageIndex >= 0 && pg.SourcePageIndex < eng.PageCount)
                        {
                            try { pg.Thumbnail = eng.RenderThumbnail(pg.SourcePageIndex, 160); }
                            catch (Exception ex) { AppLogger.Warn("Merge", $"Thumbnail render skipped for page {pg.SourcePageIndex + 1}", ex.Message); }
                        }
                    }
                }
            }, ct);
            if (!_isClosed && !ct.IsCancellationRequested) RenderPreviewCards();
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex) { AppLogger.Warn("Merge", "Preview thumbnail batch aborted", ex.Message); }
    }

    private void MoveSelectedPreview(int delta)
    {
        if (_selectedPreviewIdx < 0 || _selectedPreviewIdx + delta < 0 || _selectedPreviewIdx + delta >= _previewPages.Count) return;
        int n = _selectedPreviewIdx + delta;
        (_previewPages[_selectedPreviewIdx], _previewPages[n]) = (_previewPages[n], _previewPages[_selectedPreviewIdx]);
        _selectedPreviewIdx = n;
        _previewCustomized = true;
        RenderPreviewCards();
        UpdateSummary();
    }

    private void RotateSelectedPreview()
    {
        if (_selectedPreviewIdx < 0 || _selectedPreviewIdx >= _previewPages.Count) return;
        _previewPages[_selectedPreviewIdx].RotationDelta = (_previewPages[_selectedPreviewIdx].RotationDelta + 90) % 360;
        _previewCustomized = true;
        RenderPreviewCards();
    }

    private void DeleteSelectedPreview()
    {
        if (_selectedPreviewIdx < 0 || _selectedPreviewIdx >= _previewPages.Count) return;
        _previewPages.RemoveAt(_selectedPreviewIdx);
        _selectedPreviewIdx = Math.Min(_selectedPreviewIdx, _previewPages.Count - 1);
        _previewCustomized = true;
        RenderPreviewCards();
        UpdateSummary();
    }

    private async Task ConfirmMergeAsync()
    {
        if (_shell.IsTaskRunning) return;
        ResultSources.Clear();
        foreach (MergeRow r in _rows)
            ResultSources.Add(new MergeSource(r.DisplayName, r.Bytes, r.Password, r.PageRange));

        if (_previewCustomized && _previewPages.Count > 0)
        {
            var rowIdxMap = new Dictionary<MergeRow, int>();
            for (int i = 0; i < _rows.Count; i++) rowIdxMap[_rows[i]] = i;
            ResultPagePlan = _previewPages
                .Where(p => rowIdxMap.ContainsKey(p.SourceRow))
                .Select(p => new MergePageSpec(rowIdxMap[p.SourceRow], p.SourcePageIndex, p.RotationDelta))
                .ToList();
        }
        else
        {
            ResultPagePlan = null;
        }
        if (ExecuteInDialogAsync is not null)
        {
            bool done = await _shell.Track(ExecuteInDialogAsync(this, new DialogChrome.InDialogTaskContext(this, _shell)));
            if (done && IsLoaded) DialogResult = true;
        }
        else
        {
            DialogResult = true;
        }
    }

    private static DataTemplate BuildRowTemplate()
    {
        var dt = new DataTemplate(typeof(MergeRow));
        var dock = new FrameworkElementFactory(typeof(DockPanel));
        var badge = new FrameworkElementFactory(typeof(TextBlock));
        badge.SetBinding(TextBlock.TextProperty, new Binding(nameof(MergeRow.RangeBadge)));
        badge.SetValue(TextBlock.FontSizeProperty, 10.8);
        badge.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        badge.SetValue(UIElement.OpacityProperty, 0.72);
        badge.SetValue(DockPanel.DockProperty, Dock.Right);
        dock.AppendChild(badge);

        var sp = new FrameworkElementFactory(typeof(StackPanel));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(MergeRow.DisplayName)));
        name.SetValue(TextBlock.FontSizeProperty, 12.2);
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var meta = new FrameworkElementFactory(typeof(TextBlock));
        meta.SetBinding(TextBlock.TextProperty, new Binding(nameof(MergeRow.Summary)));
        meta.SetValue(TextBlock.FontSizeProperty, 10.8);
        meta.SetValue(UIElement.OpacityProperty, 0.70);
        sp.AppendChild(name); sp.AppendChild(meta);
        dock.AppendChild(sp);
        dt.VisualTree = dock;
        return dt;
    }

    private void AddFiles()
    {
        var dlg = new OpenFileDialog { Title = "Add PDFs to Merge", Filter = "PDF Documents (*.pdf)|*.pdf", Multiselect = true };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (Outside.Choose(dlg, this) == true && dlg.FileNames.Length > 0)
        {
            DialogPathMemory.RememberOpenPath(dlg.FileNames[0]);
            AddPaths(dlg.FileNames);
        }
    }

    internal void AddPaths(string[] paths)
    {
        foreach (string p in paths.Where(x => File.Exists(x) && x.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(p);
                string fileName = Path.GetFileName(p);
                string? pwd = null;
                while (true)
                {
                    try
                    {
                        using var eng = PdfEngine.OpenBytes(bytes, p, fileName, pwd);
                        _rows.Add(new MergeRow { DisplayName = fileName, FilePath = p, Bytes = bytes, Password = pwd, PageCount = eng.PageCount });
                        break;
                    }
                    catch (PdfPasswordRequiredException)
                    {
                        var pwdDlg = new PasswordDialog(fileName) { Owner = this };
                        if (pwdDlg.ShowDialog() != true) break;
                        pwd = pwdDlg.EnteredPassword;
                    }
                }
            }
            catch (Exception ex) { MessageBox.Show(this, $"Could not load {Path.GetFileName(p)}: {ex.Plain()}", "Add PDF", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        if (_listBox.SelectedIndex < 0 && _rows.Count > 0) _listBox.SelectedIndex = 0;
        _previewDirty = true; _previewCustomized = false;
        UpdateSummary();
    }

    private void MoveSelected(int d)
    {
        int i = _listBox.SelectedIndex;
        if (i < 0 || i + d < 0 || i + d >= _rows.Count) return;
        _rows.Move(i, i + d);
        _listBox.SelectedIndex = i + d;
        _previewDirty = true; _previewCustomized = false;
        UpdateSummary();
    }

    private void RemoveSelected()
    {
        int i = _listBox.SelectedIndex;
        if (i < 0) return;
        _rows.RemoveAt(i);
        if (_rows.Count > 0) _listBox.SelectedIndex = Math.Min(i, _rows.Count - 1);
        _previewDirty = true; _previewCustomized = false;
        SyncSelectedPanel();
        UpdateSummary();
    }

    private void SyncSelectedPanel()
    {
        if (_listBox.SelectedItem is MergeRow r)
        {
            _selectedNameText.Text = $"{r.DisplayName} ({r.PageCount} pages)";
            _rangeBox.IsEnabled = true;
            _rangeBox.Text = r.PageRange;
        }
        else
        {
            _selectedNameText.Text = "Choose a file in the list";
            _rangeBox.IsEnabled = false;
            _rangeBox.Text = "All";
        }
    }

    // None while the pages typed for a file make no sense
    private static List<int> PagesOf(MergeRow row) => PdfOperations.TryParsePageRanges(row.PageRange, row.PageCount, out _) ?? [];

    private void UpdateSummary()
    {
        int totalPg = _previewCustomized ? _previewPages.Count : _rows.Sum(r => PagesOf(r).Count);
        bool allValid = _rows.All(r => PagesOf(r).Count > 0);
        long totalBytes = _rows.Sum(r => r.Bytes.LongLength);
        _totalValText.Text = $"{_rows.Count} file{(_rows.Count == 1 ? "" : "s")} · {totalPg} pages";
        _totalSubText.Text = totalBytes >= 1024 * 1024 ? $"~{totalBytes / (1024.0 * 1024.0):0.00} MB" : $"~{totalBytes / 1024.0:0.0} KB";
        _mergeBtn.IsEnabled = totalPg > 0 && (allValid || _previewCustomized);
    }
}

// ===========================================================================
// Split PDF Studio (Visual Chunk Plan Split Inspector)
// ===========================================================================
public enum SplitMode { ByRanges, EveryNPages, ByMaxSizeMb }

public sealed class SplitDialog : FluentWindow
{
    private static readonly Color[] ChunkPalette =
    [
        Color.FromRgb(0xB8, 0x23, 0x30),
        Color.FromRgb(0x1E, 0x56, 0xA0),
        Color.FromRgb(0x1E, 0x7E, 0x4E),
        Color.FromRgb(0xA8, 0x64, 0x14),
        Color.FromRgb(0x6D, 0x3F, 0x8F),
        Color.FromRgb(0x0E, 0x74, 0x90)
    ];

    private readonly int _totalPages;
    private readonly long _fileBytes;
    private readonly PdfEngine? _engine;
    private readonly RadioButton _rbRanges = new() { GroupName = "SplitModeV3", IsChecked = true };
    private readonly RadioButton _rbEveryN = new() { GroupName = "SplitModeV3" };
    private readonly RadioButton _rbMaxMb = new() { GroupName = "SplitModeV3" };
    private readonly TextBox _rangeBox;
    private readonly TextBox _everyNBox;
    private readonly TextBox _maxMbBox;
    private readonly TextBlock _previewSummaryText;
    private readonly Grid _timelineBar;
    private readonly StackPanel _chunksPanel;
    private CancellationTokenSource? _previewCts;
    private Task _activePreviewTask = Task.CompletedTask;
    private bool _isClosed;

    public SplitMode SelectedMode { get; private set; } = SplitMode.ByRanges;
    public string RangeExpression { get; private set; } = string.Empty;
    public int PagesPerChunk { get; private set; } = 1;
    public double MaxSizeMb { get; private set; } = 2.0;
    internal Func<SplitDialog, DialogChrome.InDialogTaskContext, Task<bool>>? ExecuteInDialogAsync { get; set; }

    public SplitDialog(string fileName, int totalPages, long fileBytes, PdfEngine? engine = null)
    {
        _totalPages = Math.Max(1, totalPages);
        _fileBytes = Math.Max(1, fileBytes);
        _engine = engine;

        var shell = DialogChrome.CreateStudioShell(this, "Split PDF", 840, 520, resizable: true, minWidth: 680, minHeight: 440, iconKey: "split");
        var panes = DialogChrome.CreateSplitInspector(leftWidth: 360);
        shell.Workspace.Children.Add(panes.Root);

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("How to split", 0, 8));

        int mid = Math.Max(1, _totalPages / 2);
        string defaultRanges = _totalPages > 1 ? $"1-{mid}; {mid + 1}-{_totalPages}" : "1";
        _rangeBox = new TextBox { Text = defaultRanges, Height = 28, FontSize = 11.8, Padding = new Thickness(8, 3, 8, 3) };
        _everyNBox = new TextBox { Text = Math.Min(5, _totalPages).ToString(CultureInfo.InvariantCulture), Height = 28, Width = 80, HorizontalAlignment = HorizontalAlignment.Left, FontSize = 11.8, Padding = new Thickness(8, 3, 8, 3) };
        _maxMbBox = new TextBox { Text = "2.0", Height = 28, Width = 80, HorizontalAlignment = HorizontalAlignment.Left, FontSize = 11.8, Padding = new Thickness(8, 3, 8, 3) };

        sp.Children.Add(DialogChrome.OptionTile(_rbRanges, "By page ranges", "A semicolon starts a new file, for example 1-3; 4-8", extraContent: _rangeBox));
        sp.Children.Add(DialogChrome.OptionTile(_rbEveryN, "Every few pages", "Each file gets the same number of pages", extraContent: _everyNBox));
        sp.Children.Add(DialogChrome.OptionTile(_rbMaxMb, "By file size (MB)", "No file gets larger than this", extraContent: _maxMbBox, bottomMargin: 0));
        panes.LeftPane.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = sp };

        // Right: Live Visual Output Parts Plan (Exact sizes + proportional timeline bar)
        var rightDock = new DockPanel { Margin = new Thickness(14, 12, 14, 12) };
        var eb = DialogChrome.Eyebrow($"Files that will be made from {_totalPages} pages", 0, 4);
        DockPanel.SetDock(eb, Dock.Top);
        rightDock.Children.Add(eb);

        _previewSummaryText = new TextBlock { Text = "Working out the files...", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        _previewSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        DockPanel.SetDock(_previewSummaryText, Dock.Top);
        rightDock.Children.Add(_previewSummaryText);

        _timelineBar = new Grid { Height = 10 };
        var timelineHost = new Border
        {
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 0, 10),
            Child = _timelineBar
        };
        timelineHost.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        DockPanel.SetDock(timelineHost, Dock.Top);
        rightDock.Children.Add(timelineHost);

        _chunksPanel = new StackPanel();
        rightDock.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _chunksPanel });
        panes.RightPane.Child = rightDock;

        _rbRanges.Checked += (_, _) => TriggerPreviewRefresh();
        _rbEveryN.Checked += (_, _) => TriggerPreviewRefresh();
        _rbMaxMb.Checked += (_, _) => TriggerPreviewRefresh();
        _rangeBox.TextChanged += (_, _) => { if (_rbRanges.IsChecked == true) TriggerPreviewRefresh(); };
        _everyNBox.NumberOnly(1, 100000, whole: true, counts: () => _rbEveryN.IsChecked == true);
        _maxMbBox.NumberOnly(0.05, 100000, counts: () => _rbMaxMb.IsChecked == true);
        _everyNBox.TextChanged += (_, _) => { if (_rbEveryN.IsChecked == true) TriggerPreviewRefresh(); };
        _maxMbBox.TextChanged += (_, _) => { if (_rbMaxMb.IsChecked == true) TriggerPreviewRefresh(); };
        Loaded += (_, _) => TriggerPreviewRefresh();
        Closed += (_, _) => { _isClosed = true; _previewCts?.Cancel(); _previewCts?.Dispose(); _previewCts = null; };

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { if (shell.IsTaskRunning) Close(); else DialogResult = false; }, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Split PDF...", async (_, _) =>
        {
            if (shell.IsTaskRunning) return;
            try
            {
                SelectedMode = _rbEveryN.IsChecked == true ? SplitMode.EveryNPages : _rbMaxMb.IsChecked == true ? SplitMode.ByMaxSizeMb : SplitMode.ByRanges;
                if (SelectedMode == SplitMode.ByRanges)
                {
                    _ = PdfOperations.ParseRangeGroups(_rangeBox.Text, _totalPages);
                    RangeExpression = _rangeBox.Text.Trim();
                }
                else if (SelectedMode == SplitMode.EveryNPages)
                {
                    if (!Entries.TryWhole(_everyNBox.Text, out int n) || n < 1)
                        throw new FormatException("Enter a whole number of 1 or more.");
                    PagesPerChunk = n;
                }
                else
                {
                    if (!Entries.TryNumber(_maxMbBox.Text, out double mb) || mb < 0.05)
                        throw new FormatException("Enter a max file size of at least 0.05 MB.");
                    MaxSizeMb = mb;
                }
                if (ExecuteInDialogAsync is not null)
                {
                    bool done = await shell.Track(ExecuteInDialogAsync(this, new DialogChrome.InDialogTaskContext(this, shell)));
                    if (done && IsLoaded) DialogResult = true;
                }
                else
                {
                    DialogResult = true;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Plain(), "Split Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        });
        shell.SetFooter(null, [cancelBtn, okBtn]);
    }

    internal async Task WaitForPreviewAsync()
    {
        if (_activePreviewTask.IsCompleted && _chunksPanel.Children.Count == 0)
            TriggerPreviewRefresh();
        try { await _activePreviewTask; }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex) { AppLogger.Warn("Split", "Preview task wait interrupted", ex.Message); }
    }

#if INCLUDE_QA_TOOLS
    internal void SelectMaxSizeModeForAudit(double maxMb)
    {
        _maxMbBox.Text = maxMb.ToString("0.###", CultureInfo.InvariantCulture);
        _rbMaxMb.IsChecked = true;
        TriggerPreviewRefresh();
    }
    internal int PreviewChunkCountForAudit => _chunksPanel.Children.Count;
    internal int TimelineSegmentCountForAudit => _timelineBar.Children.Count;
    internal string PreviewSummaryForAudit => _previewSummaryText.Text;
#endif

    private void TriggerPreviewRefresh()
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        CancellationToken ct = _previewCts.Token;

        SplitMode mode = _rbEveryN.IsChecked == true ? SplitMode.EveryNPages
                       : _rbMaxMb.IsChecked == true ? SplitMode.ByMaxSizeMb
                       : SplitMode.ByRanges;
        string rangeExpr = _rangeBox.Text;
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
            if (mode == SplitMode.EveryNPages && (!Entries.TryWhole(everyTxt, out everyN) || everyN < 1))
            {
                RenderPreviewError("Enter a whole number of 1 or more.");
                return;
            }
            if (mode == SplitMode.ByMaxSizeMb && (!Entries.TryNumber(maxTxt, out maxMb) || maxMb < 0.05))
            {
                RenderPreviewError("Enter a valid target size in MB (at least 0.05).");
                return;
            }

            if (mode == SplitMode.ByMaxSizeMb && _engine is not null)
                _previewSummaryText.Text = "Measuring the exact sizes...";

            List<SplitChunkPreview> chunks = await Task.Run(() =>
                PdfOperations.BuildSplitPreview(_totalPages, _fileBytes, mode, rangeExpr, everyN, maxMb, _engine), ct);

            if (_isClosed || ct.IsCancellationRequested) return;
            RenderChunks(chunks);
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        catch (Exception ex)
        {
            if (!_isClosed && !ct.IsCancellationRequested)
                RenderPreviewError(ex.Plain());
        }
    }

    private void RenderPreviewError(string msg)
    {
        _previewSummaryText.Text = $"Preview: {msg}";
        _timelineBar.Children.Clear();
        _timelineBar.ColumnDefinitions.Clear();
        _chunksPanel.Children.Clear();
    }

    private void RenderChunks(List<SplitChunkPreview> chunks)
    {
        _timelineBar.Children.Clear();
        _timelineBar.ColumnDefinitions.Clear();
        _chunksPanel.Children.Clear();

        if (chunks.Count == 0)
        {
            _previewSummaryText.Text = "No files yet.";
            return;
        }

        int totalOutPages = chunks.Sum(c => c.PageCount);
        bool exact = chunks[0].IsExactSize;
        _previewSummaryText.Text = $"{chunks.Count} output PDF{(chunks.Count == 1 ? "" : "s")} ({totalOutPages} page{(totalOutPages == 1 ? "" : "s")}) · {(exact ? "exact byte sizes" : "estimated sizes")}";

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
                ToolTip = $"Part {c.PartNumber}: {c.Label} ({c.PageCount} pages, {(c.IsExactSize ? "" : "~")}{PdfOperations.FormatSizeShort(c.EstimatedBytes)})"
            };
            Grid.SetColumn(seg, i);
            _timelineBar.Children.Add(seg);
        }

        int cardCap = Math.Min(chunks.Count, 40);
        for (int i = 0; i < cardCap; i++)
        {
            SplitChunkPreview c = chunks[i];
            Color col = ChunkPalette[i % ChunkPalette.Length];
            var dock = new DockPanel();
            string sizePrefix = c.IsExactSize ? "" : "~";
            var right = DialogChrome.Chip($"{c.PageCount} page{(c.PageCount == 1 ? "" : "s")} · {sizePrefix}{PdfOperations.FormatSizeShort(c.EstimatedBytes)}", "muted", mono: true);
            DockPanel.SetDock(right, Dock.Right);
            dock.Children.Add(right);

            var leftRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            leftRow.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(col), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            var lbl = new TextBlock { Text = $"Part {c.PartNumber} · {(c.Label.StartsWith('p') ? "pages " + c.Label[1..] : c.Label)}", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            leftRow.Children.Add(lbl);
            dock.Children.Add(leftRow);

            var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 6), Child = dock };
            card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            _chunksPanel.Children.Add(card);
        }

        if (chunks.Count > cardCap)
            _chunksPanel.Children.Add(DialogChrome.DiagnosticStrip($"+{chunks.Count - cardCap} more files will be made.", "muted", topMargin: 2));
    }
}

// ===========================================================================
// Extract Pages, Save Choice, Security, Sanitize, Notes & Stamps (Focused Sheets)
// ===========================================================================
public sealed class ExtractPagesDialog : FluentWindow
{
    private readonly int _totalPages;
    private readonly TextBox _rangeBox;
    public List<int> SelectedPageIndices { get; private set; } = [];

    public ExtractPagesDialog(int totalPages, int currentPage)
    {
        _totalPages = Math.Max(1, totalPages);
        var shell = DialogChrome.CreateStudioShell(this, "Extract Pages", 460, null, resizable: false, iconKey: "export");

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Quick choice", 0, 6));
        int cur = Math.Clamp(currentPage, 1, _totalPages);
        int mid = Math.Max(1, _totalPages / 2);
        string oddList = string.Join(", ", Enumerable.Range(1, _totalPages).Where(p => p % 2 == 1));
        string evenList = string.Join(", ", Enumerable.Range(1, _totalPages).Where(p => p % 2 == 0));

        _rangeBox = new TextBox { Text = cur.ToString(CultureInfo.InvariantCulture), Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
        DialogChrome.SayIfNoPages(_rangeBox, () => _totalPages);
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) _rangeBox.FontFamily = mf;

        var presetWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        void AddPreset(string label, string expr)
        {
            var b = DialogChrome.SmallButton(label, (_, _) => _rangeBox.Text = expr);
            b.Margin = new Thickness(0, 0, 5, 5);
            presetWrap.Children.Add(b);
        }
        AddPreset($"Current (p.{cur})", cur.ToString(CultureInfo.InvariantCulture));
        AddPreset("First Half", $"1-{mid}");
        AddPreset("Second Half", _totalPages > mid ? $"{mid + 1}-{_totalPages}" : _totalPages.ToString(CultureInfo.InvariantCulture));
        AddPreset("Odd Pages", string.IsNullOrEmpty(oddList) ? "1" : oddList);
        AddPreset("Even Pages", string.IsNullOrEmpty(evenList) ? "1" : evenList);
        sp.Children.Add(presetWrap);

        sp.Children.Add(DialogChrome.FieldLabel($"Pages or ranges to extract (1–{_totalPages}, e.g. 1-3, 5):"));
        sp.Children.Add(_rangeBox);
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Extract...", (_, _) =>
        {
            List<int> parsed = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
            if (parsed.Count == 0)
            {
                MessageBox.Show(this, $"Enter valid page numbers between 1 and {_totalPages}.", "Extract Pages", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SelectedPageIndices = parsed;
            DialogResult = true;
        });
        shell.SetFooter(null, [cancelBtn, okBtn]);
        Loaded += (_, _) => { _rangeBox.Focus(); _rangeBox.SelectAll(); };
    }
}

public enum SaveChoiceResult { Cancel, Overwrite, CustomLocation }

public sealed class SaveChoiceDialog : FluentWindow
{
    public SaveChoiceResult Choice { get; private set; } = SaveChoiceResult.Cancel;

    public SaveChoiceDialog(string fileName, string currentPath, bool hasDigitalSignatures = false)
    {
        var shell = DialogChrome.CreateStudioShell(this, "Save Changes", 500, null, resizable: false, iconKey: "save");
        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Where to save", 0, 6));
        var msg = new TextBlock { Text = $"Save changes to \"{fileName}\" in place, or save a copy and leave the original as it is?", FontSize = 12.2, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        msg.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        sp.Children.Add(msg);

        if (hasDigitalSignatures)
            sp.Children.Add(DialogChrome.DiagnosticStrip("This PDF has digital signatures. Save As Copy preserves the original signed document.", "warn", topMargin: 4));
        else if (!string.IsNullOrWhiteSpace(currentPath))
            sp.Children.Add(DialogChrome.DiagnosticStrip(currentPath, "muted", topMargin: 4));

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { Choice = SaveChoiceResult.Cancel; DialogResult = false; }, isCancel: true);
        var copyBtn = DialogChrome.SecondaryButton("Save As Copy...", (_, _) => { Choice = SaveChoiceResult.CustomLocation; DialogResult = true; });
        var ovBtn = DialogChrome.PrimaryButton("Overwrite Original", (_, _) => { Choice = SaveChoiceResult.Overwrite; DialogResult = true; });
        if (hasDigitalSignatures) { ovBtn.IsDefault = false; copyBtn.IsDefault = true; }
        shell.SetFooter([cancelBtn], [copyBtn, ovBtn]);
    }
}

public sealed class SecurityDialog : FluentWindow
{
    private readonly PasswordBox _userPwd = new() { Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
    private readonly PasswordBox _confirmUserPwd = new() { Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
    private readonly PasswordBox _ownerPwd = new() { Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
    private readonly CheckBox _chkPrint = new() { Content = "Allow Printing", IsChecked = true, FontSize = 12, Margin = new Thickness(0, 0, 14, 0) };
    private readonly CheckBox _chkCopy = new() { Content = "Allow Text Copy", IsChecked = true, FontSize = 12, Margin = new Thickness(0, 0, 14, 0) };
    private readonly CheckBox _chkModify = new() { Content = "Allow Modifications", IsChecked = false, FontSize = 12 };

    public bool UnlockRequested { get; private set; }
    public string UserPassword => _userPwd.Password;
    public string OwnerPassword => _ownerPwd.Password;
    public bool AllowPrint => _chkPrint.IsChecked == true;
    public bool AllowCopy => _chkCopy.IsChecked == true;
    public bool AllowModify => _chkModify.IsChecked == true;

    public SecurityDialog(string fileName, bool isEncrypted)
    {
        var shell = DialogChrome.CreateStudioShell(this, isEncrypted ? "Password" : "Password", 500, null, resizable: false, iconKey: "lock");
        var sp = new StackPanel();

        if (isEncrypted)
        {
            sp.Children.Add(DialogChrome.DiagnosticStrip($"\"{fileName}\" has a password. You can remove it or set a new one.", "info", topMargin: 0));
            sp.Children.Add(DialogChrome.HairlineDivider(12, 12));
        }

        sp.Children.Add(DialogChrome.Eyebrow("Passwords", 0, 8));
        sp.Children.Add(DialogChrome.FieldLabel("Password to open the PDF"));
        _userPwd.Margin = new Thickness(0, 0, 0, 8);
        sp.Children.Add(_userPwd);

        sp.Children.Add(DialogChrome.FieldLabel("The same password again"));
        _confirmUserPwd.Margin = new Thickness(0, 0, 0, 8);
        sp.Children.Add(_confirmUserPwd);

        sp.Children.Add(DialogChrome.FieldLabel("Password to change permissions (optional)"));
        _ownerPwd.Margin = new Thickness(0, 0, 0, 12);
        sp.Children.Add(_ownerPwd);

        sp.Children.Add(DialogChrome.Eyebrow("Permissions", 0, 6));
        var permRow = new WrapPanel();
        permRow.Children.Add(_chkPrint); permRow.Children.Add(_chkCopy); permRow.Children.Add(_chkModify);
        sp.Children.Add(permRow);
        sp.Children.Add(DialogChrome.DiagnosticStrip("Only the open password keeps a reader out. Other PDF programs are asked to respect the permissions, but not all do.", "info", topMargin: 10));

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var leftItems = new List<UIElement>();
        if (isEncrypted)
            leftItems.Add(DialogChrome.SecondaryButton("Remove Protection", (_, _) => { UnlockRequested = true; DialogResult = true; }));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Set Password", (_, _) =>
        {
            if (string.IsNullOrEmpty(_userPwd.Password) && string.IsNullOrEmpty(_ownerPwd.Password))
            {
                MessageBox.Show(this, "Enter at least one password to encrypt this PDF.", "Protect PDF", MessageBoxButton.OK, MessageBoxImage.Information);
                _userPwd.Focus();
                return;
            }
            if (!string.IsNullOrEmpty(_userPwd.Password) && !string.Equals(_userPwd.Password, _confirmUserPwd.Password, StringComparison.Ordinal))
            {
                MessageBox.Show(this, "Open passwords do not match. Re-enter both fields so you do not lock yourself out of this PDF.", "Password Mismatch", MessageBoxButton.OK, MessageBoxImage.Warning);
                _confirmUserPwd.Focus();
                _confirmUserPwd.SelectAll();
                return;
            }
            UnlockRequested = false;
            DialogResult = true;
        });
        shell.SetFooter(leftItems.ToArray(), [cancelBtn, okBtn]);
        Loaded += (_, _) => _userPwd.Focus();
    }
}

public sealed class SanitizeDialog : FluentWindow
{
    private readonly ToggleButton _swMeta;
    private readonly ToggleButton _swFiles;
    private readonly ToggleButton _swScripts;
    private readonly ToggleButton _swBookmarks;
    private readonly ToggleButton _swFlatten;

    public bool RemoveAttachments => _swFiles.IsChecked == true;
    public bool RemoveScripts => _swScripts.IsChecked == true;
    public bool StripMetadata => _swMeta.IsChecked == true;
    public bool RemoveBookmarks => _swBookmarks.IsChecked == true;
    public bool FlattenAnnotations => _swFlatten.IsChecked == true;

    public SanitizeDialog(string fileName, PdfMetadataInfo meta, int annotCount, int bookmarkCount, int fileCount = 0, int scriptCount = 0)
    {
        // Below zero: this file could not be looked through
        static string Found(int n, string one, string many) => n < 0 ? "not counted" : n == 0 ? "none found" : n == 1 ? $"1 {one} found" : $"{n} {many} found";
        var shell = DialogChrome.CreateStudioShell(this, "Remove Hidden Data", 520, null, resizable: false, iconKey: "sanitize");
        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("What to remove", 0, 8));
        sp.Children.Add(DialogChrome.ToggleSwitchRow($"Remove hidden details: author, program, dates, thumbnails ({Found(meta.PopulatedFieldCount, "field", "fields")})", true, _ => { }, out _swMeta));
        sp.Children.Add(DialogChrome.ToggleSwitchRow($"Remove attached files ({Found(fileCount, "file", "files")})", true, _ => { }, out _swFiles));
        sp.Children.Add(DialogChrome.ToggleSwitchRow($"Remove scripts and automatic actions ({Found(scriptCount, "action", "actions")})", true, _ => { }, out _swScripts));
        sp.Children.Add(DialogChrome.ToggleSwitchRow($"Make notes and form fields a fixed part of the page ({annotCount})", annotCount > 0, _ => { }, out _swFlatten));
        sp.Children.Add(DialogChrome.ToggleSwitchRow($"Remove bookmarks ({bookmarkCount})", false, _ => { }, out _swBookmarks));
        sp.Children.Add(DialogChrome.DiagnosticStrip($"{fileName} · Turn a switch off to keep that part. Nothing changes on disk until you save (Ctrl+S)", "success", topMargin: 10));
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Remove", (_, _) => DialogResult = true);
        ToggleButton[] all = [_swMeta, _swFiles, _swScripts, _swFlatten, _swBookmarks];
        foreach (ToggleButton one in all)
            one.Checked += (_, _) => okBtn.IsEnabled = true;
        foreach (ToggleButton one in all)
            one.Unchecked += (_, _) => okBtn.IsEnabled = all.Any(s => s.IsChecked == true);
        shell.SetFooter(null, [cancelBtn, okBtn]);
    }
}

public sealed class NoteInputDialog : FluentWindow
{
    private readonly TextBox _box;
    public string NoteText => _box.Text.Trim();

    public NoteInputDialog(string title = "Add Sticky Note", string label = "Comment:", string initialText = "", string okText = "Add Note")
    {
        var shell = DialogChrome.CreateStudioShell(this, title, 460, null, resizable: false, iconKey: "note");
        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.FieldLabel(label, 6));
        _box = new TextBox { Text = initialText, Height = 100, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10, 8, 10, 8), FontSize = 12, ToolTip = "Press Ctrl+Enter to submit" };
        _box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && (e.KeyboardDevice.Modifiers & ModifierKeys.Control) == ModifierKeys.Control) { e.Handled = true; DialogResult = true; } };
        sp.Children.Add(_box);
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton(okText, (_, _) => DialogResult = true);
        shell.SetFooter(null, [cancelBtn, okBtn]);
        Loaded += (_, _) => { _box.Focus(); _box.CaretIndex = _box.Text.Length; };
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
        var shell = DialogChrome.CreateStudioShell(this, $"Sticky Note — Page {note.PageIndex + 1}", 480, null, resizable: false, subtitleChip: string.IsNullOrWhiteSpace(note.Author) ? "Note" : note.Author, iconKey: "note");
        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.FieldLabel("Note Text", 6));
        _content = new TextBox { Text = note.Contents, Height = 120, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10, 8, 10, 8), FontSize = 12, ToolTip = "Press Ctrl+Enter to save changes" };
        _content.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && (e.KeyboardDevice.Modifiers & ModifierKeys.Control) == ModifierKeys.Control) { e.Handled = true; SaveRequested = true; DialogResult = true; } };
        sp.Children.Add(_content);
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var delBtn = DialogChrome.SecondaryButton("Delete Note", (_, _) => { DeleteRequested = true; DialogResult = true; });
        var cancelBtn = DialogChrome.SecondaryButton("Close", (_, _) => DialogResult = false, isCancel: true);
        var saveBtn = DialogChrome.PrimaryButton("Save Changes", (_, _) => { SaveRequested = true; DialogResult = true; });
        shell.SetFooter([delBtn], [cancelBtn, saveBtn]);
    }
}

public sealed class StampPickerDialog : FluentWindow
{
    private readonly TextBox _customBox;
    private readonly ToggleButton _dateCheck;
    private readonly ResultPreview _preview;
    private Color _chosenColor;

    public StampConfig ResultStamp => new(_customBox.Text.Trim(), _chosenColor, _dateCheck.IsChecked == true);

    public StampPickerDialog(StampConfig current)
    {
        _chosenColor = current.Color;
        var shell = DialogChrome.CreateStudioShell(this, "Place Text Stamp", 540, null, resizable: false, iconKey: "stamp");

        var sp = new StackPanel();

        sp.Children.Add(DialogChrome.Eyebrow("Preview", 0, 6));
        var picture = new System.Windows.Controls.Image { Stretch = Stretch.Uniform, Height = 104, HorizontalAlignment = HorizontalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        _preview = new ResultPreview(300, 70, picture);
        sp.Children.Add(new Border { Background = Brushes.White, CornerRadius = new CornerRadius(8), ClipToBounds = true, Margin = new Thickness(0, 0, 0, 12), Child = picture });

        sp.Children.Add(DialogChrome.Eyebrow("Quick choice", 0, 6));
        _customBox = new TextBox { Text = string.IsNullOrWhiteSpace(current.Text) ? "APPROVED" : current.Text, Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12, Margin = new Thickness(0, 0, 0, 10) };

        var presets = new (string Label, Color Col)[]
        {
            ("APPROVED", Color.FromRgb(0x1E, 0x7E, 0x4E)),
            ("VERIFIED", Color.FromRgb(0x1E, 0x56, 0xA0)),
            ("CONFIDENTIAL", Color.FromRgb(0xB8, 0x23, 0x30)),
            ("DRAFT", Color.FromRgb(0xA8, 0x64, 0x14)),
            ("REVIEWED", Color.FromRgb(0x6B, 0x65, 0x5D)),
            ("FINAL", Color.FromRgb(0x1C, 0x19, 0x17))
        };
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var p in presets)
        {
            var pr = p;
            var btn = DialogChrome.SmallButton(pr.Label, (_, _) => { _customBox.Text = pr.Label; _chosenColor = pr.Col; RefreshStampPreview(); });
            btn.Margin = new Thickness(0, 0, 6, 6);
            wrap.Children.Add(btn);
        }
        sp.Children.Add(wrap);

        // Color Swatches Row
        var swatchRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var colLbl = DialogChrome.FieldLabel("Colour", 0);
        colLbl.VerticalAlignment = VerticalAlignment.Center; colLbl.Margin = new Thickness(0, 0, 8, 0);
        swatchRow.Children.Add(colLbl);
        foreach ((string name, Color col) in new[]
        {
            ("Red", Color.FromRgb(0xB8, 0x23, 0x30)), ("Green", Color.FromRgb(0x1E, 0x7E, 0x4E)), ("Blue", Color.FromRgb(0x1E, 0x56, 0xA0)),
            ("Orange", Color.FromRgb(0xA8, 0x64, 0x14)), ("Grey", Color.FromRgb(0x6B, 0x65, 0x5D)), ("Black", Color.FromRgb(0x1C, 0x19, 0x17))
        })
        {
            var swBd = new FrameworkElementFactory(typeof(Border));
            swBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            swBd.SetBinding(Border.BackgroundProperty, new Binding(nameof(Button.Background)) { RelativeSource = RelativeSource.TemplatedParent });
            swBd.SetBinding(Border.BorderBrushProperty, new Binding(nameof(Button.BorderBrush)) { RelativeSource = RelativeSource.TemplatedParent });
            swBd.SetBinding(Border.BorderThicknessProperty, new Binding(nameof(Button.BorderThickness)) { RelativeSource = RelativeSource.TemplatedParent });
            var sw = new Button
            {
                Width = 22, Height = 22, Padding = new Thickness(0), Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand,
                Background = new SolidColorBrush(col), BorderThickness = new Thickness(1), BorderBrush = Brushes.Gray, Tag = col, ToolTip = name,
                Template = new ControlTemplate(typeof(Button)) { VisualTree = swBd }
            };
            System.Windows.Automation.AutomationProperties.SetName(sw, name);
            sw.Click += (_, _) => { _chosenColor = col; RefreshStampPreview(); };
            swatchRow.Children.Add(sw);
        }
        sp.Children.Add(swatchRow);

        sp.Children.Add(DialogChrome.FieldLabel("Your own text"));
        sp.Children.Add(_customBox);
        sp.Children.Add(DialogChrome.ToggleSwitchRow("Today's date below", current.IncludeDate, _ => RefreshStampPreview(), out _dateCheck));

        _customBox.TextChanged += (_, _) => RefreshStampPreview();
        RefreshStampPreview();

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Place Stamp", (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_customBox.Text)) return;
            DialogResult = true;
        });
        shell.SetFooter(null, [cancelBtn, okBtn]);
    }

    private void RefreshStampPreview()
    {
        StampConfig stamp = ResultStamp;
        _preview.Show(0, page => PdfOperations.AddStamp(page, null, 0, new Point(150, 35), stamp));
    }
}
