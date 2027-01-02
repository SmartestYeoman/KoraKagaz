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
using ComboBox = System.Windows.Controls.ComboBox;
using Grid = System.Windows.Controls.Grid;
using Image = System.Windows.Controls.Image;
using ListBox = System.Windows.Controls.ListBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

// ===========================================================================
// Screen 4: Annexure / Pack Compiler (1040x640 Master-Detail — Blueprint 1:1)
// ===========================================================================
public sealed class AnnexureCompilerDialog : FluentWindow
{
    private readonly ObservableCollection<AnnexureSourceEntry> _entries = [];
    private readonly ListBox _listBox;
    private readonly Button _reviewDupsBtn;
    private readonly ToggleButton _segSingle;
    private readonly ToggleButton _segSeparate;
    private readonly ToggleButton _segZip;
    private readonly TextBox _maxMbBox;
    private readonly ComboBox _dpiFloorCombo;
    private readonly ToggleButton _swDedupe;
    private readonly ToggleButton _swBookmarks;
    private readonly CheckBox _chkAutoNumber;
    private readonly CheckBox _chkMasterIndex;
    private readonly RadioButton _rbBalanced;
    private readonly RadioButton _rbLossless;
    private readonly CheckBox _chkDividers;
    private readonly CheckBox _chkBates;
    private readonly TextBox _batesPrefixBox;
    private readonly TextBlock _planValueText;
    private readonly TextBlock _planSubText;
    private readonly Border _planBarFill;
    private readonly Border _planChipHost;
    private readonly DialogChrome.StudioShell _shell;
    private readonly TextBlock _footStatusText;
    private readonly Button _compileBtn;
    private readonly CancellationTokenSource _dlgCts = new();
    private AnnexureOutputMode _outputMode = AnnexureOutputMode.ConsolidatedPack;
    private bool _isClosed;

    public List<string> CompiledOutputFiles { get; } = [];

    public AnnexureCompilerDialog(IReadOnlyList<string>? initialPaths = null)
    {
        var shell = DialogChrome.CreateStudioShell(
            this,
            "Build a Pack",
            width: 1040,
            height: 640,
            resizable: true,
            minWidth: 860,
            minHeight: 540,
            iconKey: "annexure");
        _shell = shell;

        var panes = DialogChrome.CreateMasterDetail(rightWidth: 365);
        shell.Workspace.Children.Add(panes.Root);

        // LEFT PANE: Full-Height Source Queue (--chrome)
        var leftDock = new DockPanel();
        var topBar = new DockPanel();
        _reviewDupsBtn = DialogChrome.SmallButton("Review Duplicates (0)", (_, _) => OpenDuplicateReview());
        _reviewDupsBtn.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(_reviewDupsBtn, Dock.Right);
        topBar.Children.Add(_reviewDupsBtn);

        var leftBtns = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var addPdfBtn = DialogChrome.SmallButton("+ Add PDFs", async (_, _) => await AddFilesAsync());
        var addFldBtn = DialogChrome.SmallButton("+ Add Folder or ZIP", async (_, _) => await AddFolderOrZipAsync());
        var upBtn = DialogChrome.SmallButton("Up", (_, _) => MoveSelected(-1)).OnlyWhen(() => _listBox?.SelectedIndex > 0);
        var downBtn = DialogChrome.SmallButton("Down", (_, _) => MoveSelected(1)).OnlyWhen(() => _listBox?.SelectedIndex >= 0 && _listBox.SelectedIndex < _entries.Count - 1);
        var remBtn = DialogChrome.SmallButton("Remove", (_, _) => RemoveSelected()).OnlyWhen(() => _listBox?.SelectedIndex >= 0);
        addPdfBtn.Margin = new Thickness(0, 0, 5, 0);
        addFldBtn.Margin = new Thickness(0, 0, 8, 0);
        upBtn.Margin = new Thickness(0, 0, 4, 0);
        downBtn.Margin = new Thickness(0, 0, 4, 0);
        leftBtns.Children.Add(addPdfBtn);
        leftBtns.Children.Add(addFldBtn);
        leftBtns.Children.Add(upBtn);
        leftBtns.Children.Add(downBtn);
        leftBtns.Children.Add(remBtn);
        topBar.Children.Add(leftBtns);

        var topBarHost = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 9, 14, 9), Child = topBar };
        topBarHost.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        DockPanel.SetDock(topBarHost, Dock.Top);
        leftDock.Children.Add(topBarHost);

        _listBox = new ListBox
        {
            ItemsSource = _entries,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(14, 10, 14, 10),
            Tag = "Drop PDFs, pictures, folders or ZIP files here · Drag rows to change the order",
            ItemTemplate = BuildEntryTemplate()
        };
        ListBoxDragReorderBehavior.Attach(_listBox, _entries, onReordered: () =>
        {
            AnnexureCompilerService.RecomputeDuplicates(_entries);
            _listBox.Items.Refresh();
            RefreshPlan();
        }, onExternalFilesDropped: files => _ = LoadPathsAsync(files));
        _listBox.KeyDown += (_, e) => { if (e.Key == Key.Delete) { e.Handled = true; RemoveSelected(); } };
        leftDock.Children.Add(_listBox);
        panes.LeftPane.Child = leftDock;

        // RIGHT PANE: Configuration & Pinned Live Output Plan (--surface)
        var rightGrid = new Grid();
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var cfgStack = new StackPanel();
        cfgStack.Children.Add(DialogChrome.Eyebrow("What you get", 0, 6));

        Style? segStyle = Application.Current?.TryFindResource("AtelierSegBtn") as Style;
        _segSingle = new ToggleButton { Content = "One PDF", IsChecked = true };
        _segSeparate = new ToggleButton { Content = "Several PDFs" };
        _segZip = new ToggleButton { Content = "ZIP file" };
        if (segStyle is not null) { _segSingle.Style = segStyle; _segSeparate.Style = segStyle; _segZip.Style = segStyle; }
        _segSingle.Click += (_, _) => SetOutputMode(AnnexureOutputMode.ConsolidatedPack);
        _segSeparate.Click += (_, _) => SetOutputMode(AnnexureOutputMode.SeparateCleanedFiles);
        _segZip.Click += (_, _) => SetOutputMode(AnnexureOutputMode.PortalCapZipBundles);

        var modeGrid = new UniformGrid { Rows = 1, Columns = 3 };
        modeGrid.Children.Add(_segSingle); modeGrid.Children.Add(_segSeparate); modeGrid.Children.Add(_segZip);
        var modeSeg = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(2), Margin = new Thickness(0, 0, 0, 13), Child = modeGrid };
        modeSeg.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        modeSeg.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        cfgStack.Children.Add(modeSeg);

        cfgStack.Children.Add(DialogChrome.Eyebrow("Largest file size", 0, 6));
        var capInputRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 7) };
        _maxMbBox = new TextBox { Text = "5.0", Width = 80, Height = 28, Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) _maxMbBox.FontFamily = mf;
        _maxMbBox.NumberOnly(0.5, 2000, counts: () => _maxMbBox.IsVisible);
        _maxMbBox.TextChanged += (_, _) => RefreshPlan();
        var capUnit = new TextBlock { Text = "MB for each file", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        capUnit.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        capInputRow.Children.Add(_maxMbBox);
        capInputRow.Children.Add(capUnit);
        cfgStack.Children.Add(capInputRow);

        cfgStack.Children.Add(DialogChrome.PresetPillGrid(
        [
            ("2 MB", () => { _maxMbBox.Text = "2.0"; RefreshPlan(); }, false),
            ("5 MB", () => { _maxMbBox.Text = "5.0"; RefreshPlan(); }, true),
            ("10 MB", () => { _maxMbBox.Text = "10.0"; RefreshPlan(); }, false),
            ("20 MB", () => { _maxMbBox.Text = "20.0"; RefreshPlan(); }, false)
        ]));

        cfgStack.Children.Add(DialogChrome.HairlineDivider(12, 10));

        cfgStack.Children.Add(DialogChrome.FieldLabel("Picture quality", 4));
        _dpiFloorCombo = new ComboBox { Height = 28, FontSize = 11.8, Margin = new Thickness(0, 0, 0, 8) };
        _dpiFloorCombo.Items.Add("Normal, 150 dpi (recommended)");
        _dpiFloorCombo.Items.Add("Smaller files, 115 dpi");
        _dpiFloorCombo.Items.Add("Sharper, 180 dpi");
        _dpiFloorCombo.SelectedIndex = 0;
        _dpiFloorCombo.SelectionChanged += (_, _) => RefreshPlan();
        cfgStack.Children.Add(_dpiFloorCombo);

        cfgStack.Children.Add(DialogChrome.ToggleSwitchRow("Leave out pages that are there twice", false, _ => RefreshPlan(), out _swDedupe));
        cfgStack.Children.Add(DialogChrome.ToggleSwitchRow("Bookmarks for every file", true, _ => RefreshPlan(), out _swBookmarks));

        _chkAutoNumber = new CheckBox { Content = "Auto-number separate files (01_...)", IsChecked = true, FontSize = 11.5, Margin = new Thickness(0, 4, 0, 4), Visibility = Visibility.Collapsed };
        _chkMasterIndex = new CheckBox { Content = "Index page listing all files", IsChecked = true, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4), Visibility = Visibility.Collapsed };
        _chkMasterIndex.Click += (_, _) => RefreshPlan();
        cfgStack.Children.Add(_chkAutoNumber);
        cfgStack.Children.Add(_chkMasterIndex);

        var advStack = new StackPanel { Margin = new Thickness(0, 6, 0, 4) };
        _rbBalanced = new RadioButton { GroupName = "AnxPackMode", Content = "Make pictures smaller, then split if needed", IsChecked = true, FontSize = 11.4, Margin = new Thickness(0, 0, 0, 4) };
        _rbLossless = new RadioButton { GroupName = "AnxPackMode", Content = "Change no page, only split if needed", FontSize = 11.4, Margin = new Thickness(0, 0, 0, 8) };
        _rbBalanced.Checked += (_, _) => RefreshPlan();
        _rbLossless.Checked += (_, _) => RefreshPlan();
        advStack.Children.Add(_rbBalanced);
        advStack.Children.Add(_rbLossless);

        _chkDividers = new CheckBox { Content = "A title page before every file", IsChecked = false, FontSize = 11.4, Margin = new Thickness(0, 0, 0, 6) };
        _chkDividers.Click += (_, _) => RefreshPlan();
        advStack.Children.Add(_chkDividers);

        var batesRow = new StackPanel { Orientation = Orientation.Horizontal };
        _chkBates = new CheckBox { Content = "Page number starts with:", IsChecked = false, FontSize = 11.4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        _batesPrefixBox = new TextBox { Text = "ANNEX-", Width = 90, Height = 26, FontSize = 11.4 };
        batesRow.Children.Add(_chkBates); batesRow.Children.Add(_batesPrefixBox);
        advStack.Children.Add(batesRow);

        cfgStack.Children.Add(new Expander
        {
            Header = "More options",
            FontSize = 11.5,
            Margin = new Thickness(0, 6, 0, 6),
            IsExpanded = false,
            Content = advStack
        });

        var cfgScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = cfgStack };
        Grid.SetRow(cfgScroll, 0);
        rightGrid.Children.Add(cfgScroll);

        // Pinned Live Output Plan MetricStrip
        _planChipHost = new Border { Child = DialogChrome.Chip("Waiting", "muted") };
        var metricCard = DialogChrome.MetricStrip(
            "What will be made",
            "0.00 MB of 5.0 MB",
            out _planValueText,
            out _planSubText,
            out _planBarFill,
            rightChip: _planChipHost,
            initialDetail: "Add files to see what comes out.",
            showProgressBar: true);
        metricCard.Margin = new Thickness(0, 10, 0, 0);
        Grid.SetRow(metricCard, 1);
        rightGrid.Children.Add(metricCard);
        panes.RightPane.Child = rightGrid;

        // Footer
        _footStatusText = new TextBlock { Text = "No files yet", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf2) _footStatusText.FontFamily = mf2;
        _footStatusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");

        var closeBtn = DialogChrome.SecondaryButton("Close", (_, _) => DialogResult = false, isCancel: true);
        _compileBtn = DialogChrome.PrimaryButton("Build Pack...", async (_, _) => await RunCompileAsync());
        _compileBtn.IsEnabled = false;
        shell.SetFooter([_footStatusText], [closeBtn, _compileBtn]);

        Closed += (_, _) => { _isClosed = true; if (_shell.Background is null) { _dlgCts.Cancel(); _dlgCts.Dispose(); } };
        if (initialPaths is { Count: > 0 })
        {
            List<string> valid = initialPaths.Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p))).ToList();
            if (valid.Count > 0) Loaded += (_, _) => AsyncSafe.FireAndForget(() => LoadPathsAsync(valid), "Annexure", "Load initial annexure paths");
        }
    }

    private void SetOutputMode(AnnexureOutputMode mode)
    {
        _outputMode = mode;
        _segSingle.IsChecked = mode == AnnexureOutputMode.ConsolidatedPack;
        _segSeparate.IsChecked = mode == AnnexureOutputMode.SeparateCleanedFiles;
        _segZip.IsChecked = mode == AnnexureOutputMode.PortalCapZipBundles;
        bool sep = mode != AnnexureOutputMode.ConsolidatedPack;
        _chkAutoNumber.Visibility = sep ? Visibility.Visible : Visibility.Collapsed;
        _chkMasterIndex.Visibility = sep ? Visibility.Visible : Visibility.Collapsed;
        RefreshPlan();
    }

    private DataTemplate BuildEntryTemplate()
    {
        var dt = new DataTemplate(typeof(AnnexureSourceEntry));
        var dock = new FrameworkElementFactory(typeof(DockPanel));

        var badge = new FrameworkElementFactory(typeof(TextBlock));
        badge.SetBinding(TextBlock.TextProperty, new Binding(nameof(AnnexureSourceEntry.StatusBadge)));
        badge.SetValue(TextBlock.FontSizeProperty, 10.5);
        badge.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        badge.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        badge.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 0, 0));
        badge.SetValue(DockPanel.DockProperty, Dock.Right);
        dock.AppendChild(badge);

        var grip = new FrameworkElementFactory(typeof(TextBlock));
        grip.SetValue(TextBlock.TextProperty, "⋮⋮");
        grip.SetValue(TextBlock.FontSizeProperty, 12.0);
        grip.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        grip.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        grip.SetValue(UIElement.OpacityProperty, 0.45);
        grip.SetValue(DockPanel.DockProperty, Dock.Left);
        dock.AppendChild(grip);

        var sp = new FrameworkElementFactory(typeof(StackPanel));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(AnnexureSourceEntry.DisplayName)));
        name.SetValue(TextBlock.FontSizeProperty, 12.0);
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var meta = new FrameworkElementFactory(typeof(TextBlock));
        meta.SetBinding(TextBlock.TextProperty, new Binding(nameof(AnnexureSourceEntry.MetaLine)));
        meta.SetValue(TextBlock.FontSizeProperty, 10.8);
        meta.SetValue(UIElement.OpacityProperty, 0.72);
        sp.AppendChild(name);
        sp.AppendChild(meta);
        dock.AppendChild(sp);

        dt.VisualTree = dock;
        return dt;
    }

    private async Task AddFilesAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose PDFs, Pictures or ZIP Files",
            Filter = "Supported Files (*.pdf;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.bmp;*.zip)|*.pdf;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.bmp;*.zip|All Files (*.*)|*.*",
            Multiselect = true
        };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (Outside.Choose(dlg, this) == true && dlg.FileNames.Length > 0)
        {
            DialogPathMemory.RememberOpenPath(dlg.FileNames[0]);
            await LoadPathsAsync(dlg.FileNames);
        }
    }

    private async Task AddFolderOrZipAsync()
    {
        var fd = new OpenFolderDialog { Title = "Choose a Folder" };
        if (!string.IsNullOrEmpty(DialogPathMemory.LastOpenDirectory)) fd.InitialDirectory = DialogPathMemory.LastOpenDirectory;
        if (Outside.Choose(fd, this) == true && !string.IsNullOrWhiteSpace(fd.FolderName))
        {
            DialogPathMemory.RememberOpenPath(fd.FolderName);
            await LoadPathsAsync([fd.FolderName]);
        }
    }

    private async Task LoadPathsAsync(IReadOnlyList<string> paths)
    {
        _footStatusText.Text = "Reading pages and looking for duplicates...";
        _compileBtn.IsEnabled = false;
        try
        {
            var prog = new Progress<string>(m => { if (!_isClosed) _footStatusText.Text = m; });
            using LeftOut.Listener missing = LeftOut.Listen();
            List<AnnexureSourceEntry> loaded = await AnnexureCompilerService.LoadAndScanSourcesAsync(paths, detectDuplicates: true, prog, _dlgCts.Token);
            if (_isClosed) return;
            foreach (AnnexureSourceEntry e in loaded) _entries.Add(e);
            AnnexureCompilerService.RecomputeDuplicates(_entries);
            _listBox.Items.Refresh();
            RefreshPlan();
            if (missing.Said is { Length: > 0 } left)
                MessageBox.Show(this, $"{Words.N(left.Length, "file")} {(left.Length == 1 ? "was" : "were")} not added. {(left.Length == 1 ? "It" : "They")} will be missing in the result:\n\n{string.Join("\n", left.Take(15))}{(left.Length > 15 ? $"\nand {left.Length - 15} more" : "")}", "Files Not Added", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Plain(), "Files Not Added", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void MoveSelected(int delta)
    {
        int i = _listBox.SelectedIndex;
        if (i < 0) return;
        int j = i + delta;
        if (j < 0 || j >= _entries.Count) return;
        _entries.Move(i, j);
        _listBox.SelectedIndex = j;
        AnnexureCompilerService.RecomputeDuplicates(_entries);
        _listBox.Items.Refresh();
        RefreshPlan();
    }

    private void RemoveSelected()
    {
        int i = _listBox.SelectedIndex;
        if (i < 0 || i >= _entries.Count) return;
        _entries.RemoveAt(i);
        AnnexureCompilerService.RecomputeDuplicates(_entries);
        _listBox.Items.Refresh();
        RefreshPlan();
    }

    private void OpenDuplicateReview()
    {
        var dlg = new DuplicateReviewDialog(_entries) { Owner = this };
        dlg.ShowDialog();
        _listBox.Items.Refresh();
        RefreshPlan();
    }

    private AnnexureCompileOptions ReadOptions()
    {
        double mb = Entries.TryNumber(_maxMbBox.Text, out double v) && v >= 0.5 ? v : 5.0;
        int dpi = _dpiFloorCombo.SelectedIndex switch { 1 => 115, 2 => 180, _ => 150 };
        return new AnnexureCompileOptions(
            MaxPartSizeMb: mb,
            PackMode: _rbLossless.IsChecked == true ? AnnexurePackMode.LosslessOnly : AnnexurePackMode.QualityBalanced,
            MinReadableDpi: dpi,
            RemoveDuplicates: _swDedupe.IsChecked == true,
            AddBookmarks: _swBookmarks.IsChecked == true,
            InsertDividerPages: _chkDividers.IsChecked == true,
            AddBatesNumbers: _chkBates.IsChecked == true,
            BatesPrefix: string.IsNullOrWhiteSpace(_batesPrefixBox.Text) ? "ANNEX-" : _batesPrefixBox.Text.Trim(),
            OutputMode: _outputMode,
            AutoNumberSeparateFiles: _chkAutoNumber.IsChecked == true,
            GenerateMasterIndexPdf: _chkMasterIndex.IsChecked == true);
    }

    private void RefreshPlan()
    {
        int flagged = _entries.Sum(e => e.FlaggedDuplicateCount), alike = flagged - _entries.Sum(e => e.DuplicatePageCount);
        _reviewDupsBtn.Content = $"Review Duplicates ({flagged})";
        _reviewDupsBtn.Visibility = flagged > 0 ? Visibility.Visible : Visibility.Collapsed;
        _compileBtn.IsEnabled = _entries.Count > 0;
        _footStatusText.Text = _entries.Count == 0 ? "No files yet" : $"{_entries.Count} file{(_entries.Count == 1 ? "" : "s")}";

        if (_entries.Count == 0)
        {
            _planValueText.Text = "0.00 MB of 5.0 MB";
            _planSubText.Text = "Add files to see what comes out.";
            _planChipHost.Child = DialogChrome.Chip("Waiting", "muted");
            _planBarFill.Width = 0;
            return;
        }

        AnnexureCompileOptions opts = ReadOptions();
        AnnexurePlanComparison plan = AnnexureCompilerService.EstimateComparison(_entries, opts);
        long estBytes = opts.PackMode == AnnexurePackMode.LosslessOnly ? plan.EstimatedLosslessBytes : plan.EstimatedBalancedBytes;
        int parts = opts.PackMode == AnnexurePackMode.LosslessOnly ? plan.LosslessPartCount : plan.BalancedPartCount;
        double estMb = estBytes / (1024.0 * 1024.0);
        bool fits = parts <= 1 && estMb <= opts.MaxPartSizeMb;

        _planValueText.Text = $"{estMb:0.00} MB of {opts.MaxPartSizeMb:0.0} MB";
        _planChipHost.Child = DialogChrome.Chip(fits ? "Fits" : $"{parts} parts", fits ? "success" : "warn");
        _planBarFill.SetResourceReference(Border.BackgroundProperty, fits ? "KoraKagazSuccessBrush" : "KoraKagazWarnBrush");
        double pct = Math.Clamp(estMb / Math.Max(0.5, opts.MaxPartSizeMb), 0.06, 1.0);
        MotionEffects.AnimateWidth(_planBarFill, Math.Round(305.0 * pct), 180);
        _planSubText.Text = $"{plan.OutputPages} pages · {(opts.PackMode == AnnexurePackMode.LosslessOnly ? "unchanged pages" : $"pictures at about {plan.BalancedTargetDpi} dpi")}{(opts.RemoveDuplicates && alike > 0 ? $" · {Words.N(alike, "page")} only alike, kept" : "")}";
    }

    private async Task RunCompileAsync()
    {
        if (_entries.Count == 0) return;
        AnnexureCompileOptions opts = ReadOptions();
        string outFolder;
        string baseName = "Pack";
        if (opts.OutputMode == AnnexureOutputMode.ConsolidatedPack)
        {
            var sfd = new SaveFileDialog { Title = "Save the Pack", Filter = "PDF Document (*.pdf)|*.pdf", FileName = "Pack.pdf" };
            DialogPathMemory.ApplySaveDirectory(sfd);
            if (Outside.Choose(sfd, this) != true) return;
            DialogPathMemory.RememberSavePath(sfd.FileName);
            outFolder = Path.GetDirectoryName(sfd.FileName) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            baseName = Path.GetFileNameWithoutExtension(sfd.FileName);
        }
        else
        {
            var fd = new OpenFolderDialog { Title = "Choose a Folder for the Pack" };
            DialogPathMemory.ApplyOutputFolder(fd);
            if (Outside.Choose(fd, this) != true) return;
            DialogPathMemory.RememberOutputFolder(fd.FolderName);
            outFolder = fd.FolderName;
        }

        _compileBtn.IsEnabled = false;
        _footStatusText.Text = "Building the pack...";
        if (await _shell.Track(CompileAsync(opts, outFolder, baseName)) && IsLoaded) DialogResult = true;
    }

    private async Task<bool> CompileAsync(AnnexureCompileOptions opts, string outFolder, string baseName)
    {
        try
        {
            AnnexureCompileResult res = await _shell.RunInDialogAsync("Building the Pack...", async (report, ct) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(_dlgCts.Token, ct);
                var prog = new Progress<string>(m => { _footStatusText.Text = m; report(m, null); });
                return await AnnexureCompilerService.CompileAnnexuresAsync(_entries.ToList(), opts, outFolder, baseName, prog, linked.Token);
            }, "Reading the files...");
            CompiledOutputFiles.Clear();
            CompiledOutputFiles.AddRange(res.OutputFiles);
            return true;
        }
        catch (OperationCanceledException) { _footStatusText.Text = "Cancelled"; }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Plain(), "Pack Not Built", MessageBoxButton.OK, MessageBoxImage.Error);
            _footStatusText.Text = "Failed";
        }
        finally
        {
            if (!_isClosed) _compileBtn.IsEnabled = _entries.Count > 0;
        }
        return false;
    }
}

// ===========================================================================
// Duplicate Page Visual Review Dialog (920x620 Master-Detail)
// ===========================================================================
public sealed class DuplicateReviewDialog : FluentWindow
{
    private sealed class DupRow
    {
        public required AnnexureSourceEntry Entry { get; init; }
        public required AnnexurePageFingerprint Page { get; init; }
        public string Title => $"p.{Page.PageIndex + 1} · {Entry.DisplayName}";
        public string Detail => $"{(Page.WillRemove ? "Remove" : "Keep")} · {(int)Math.Round(Page.SimilarityScore * 100)}% match of {Page.DuplicateOfLabel}";
    }

    private readonly List<DupRow> _rows = [];
    internal int PagesShown => _rows.Count;
    private readonly ListBox _list;
    private readonly Image _origImg = new() { Stretch = Stretch.Uniform };
    private readonly Image _dupImg = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _origCap;
    private readonly TextBlock _dupCap;
    private readonly CheckBox _chkKeep;
    private readonly TextBlock _summary;

    public DuplicateReviewDialog(IEnumerable<AnnexureSourceEntry> entries)
    {
        foreach (AnnexureSourceEntry e in entries)
            foreach (AnnexurePageFingerprint p in e.Pages.Where(x => x.IsDuplicate))
                _rows.Add(new DupRow { Entry = e, Page = p });

        var shell = DialogChrome.CreateStudioShell(this, "Pages That Are There Twice", 920, 620, resizable: true, minWidth: 760, minHeight: 500);
        var panes = DialogChrome.CreateSplitInspector(leftWidth: 300);
        shell.Workspace.Children.Add(panes.Root);

        // Left: Flagged Pairs List + Remove All / Keep All Bulk Override Bar
        var leftDock = new DockPanel();
        var lTop = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var bulkBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var remAllBtn = DialogChrome.SmallButton("Remove All", (_, _) => SetAllKeep(false)).OnlyWhen(() => _rows.Any(r => !r.Page.WillRemove)); remAllBtn.Margin = new Thickness(0, 0, 4, 0);
        var keepAllBtn = DialogChrome.SmallButton("Keep All", (_, _) => SetAllKeep(true)).OnlyWhen(() => _rows.Any(r => r.Page.WillRemove));
        bulkBtns.Children.Add(remAllBtn); bulkBtns.Children.Add(keepAllBtn);
        DockPanel.SetDock(bulkBtns, Dock.Right);
        lTop.Children.Add(bulkBtns);
        lTop.Children.Add(DialogChrome.Eyebrow($"Found ({_rows.Count})", 4, 0));
        DockPanel.SetDock(lTop, Dock.Top);
        leftDock.Children.Add(lTop);

        _list = new ListBox { ItemsSource = _rows, DisplayMemberPath = nameof(DupRow.Title) };
        _list.SelectionChanged += (_, _) => ShowSelected();
        leftDock.Children.Add(_list);
        panes.LeftPane.Child = leftDock;

        // Right: Side-by-Side Page Comparison + Match Reason
        var rightDock = new DockPanel { Margin = new Thickness(14, 12, 14, 12) };
        var topRightDock = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        _chkKeep = new CheckBox { Content = "Keep this page too", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        _chkKeep.Click += (_, _) =>
        {
            if (_list.SelectedItem is DupRow r)
            {
                r.Page.KeepOverride = _chkKeep.IsChecked == true;
                UpdateSummary();
            }
        };
        topRightDock.Children.Add(_chkKeep);
        DockPanel.SetDock(topRightDock, Dock.Top);
        rightDock.Children.Add(topRightDock);

        var cmpGrid = new Grid();
        cmpGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cmpGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        cmpGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Border Pane(string cap, Image img, out TextBlock capTb)
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            capTb = new TextBlock { Text = cap, FontSize = 11, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Padding = new Thickness(10, 6, 10, 6) };
            capTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            var capBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = capTb };
            capBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            Grid.SetRow(capBd, 0); g.Children.Add(capBd);

            var well = new Border { Padding = new Thickness(10), CornerRadius = new CornerRadius(0, 0, 7, 7), Child = img };
            well.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
            Grid.SetRow(well, 1); g.Children.Add(well);

            var outer = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), ClipToBounds = true, Child = g };
            outer.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
            outer.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            return outer;
        }

        var leftCard = Pane("This one stays", _origImg, out _origCap);
        var rightCard = Pane("The same page again", _dupImg, out _dupCap);
        Grid.SetColumn(leftCard, 0); Grid.SetColumn(rightCard, 2);
        cmpGrid.Children.Add(leftCard); cmpGrid.Children.Add(rightCard);
        rightDock.Children.Add(cmpGrid);
        panes.RightPane.Child = rightDock;

        _summary = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        _summary.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var doneBtn = DialogChrome.PrimaryButton("Done", (_, _) => DialogResult = true);
        shell.SetFooter([_summary], [doneBtn]);

        UpdateSummary();
        if (_rows.Count > 0) _list.SelectedIndex = 0;
    }

    private void SetAllKeep(bool keep)
    {
        foreach (DupRow r in _rows) r.Page.KeepOverride = keep;
        if (_list.SelectedItem is DupRow sel) _chkKeep.IsChecked = sel.Page.KeepOverride;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int rem = _rows.Count(r => r.Page.WillRemove);
        string reason = _list.SelectedItem is DupRow sel && !string.IsNullOrWhiteSpace(sel.Page.DuplicateReason)
            ? $"  ·  {sel.Page.DuplicateReason}"
            : "";
        _summary.Text = $"{rem} of {_rows.Count} pages will be left out{reason}";
    }

    private void ShowSelected()
    {
        if (_list.SelectedItem is not DupRow r) return;
        _chkKeep.IsChecked = r.Page.KeepOverride;
        _dupCap.Text = $"{r.Entry.DisplayName} · Page {r.Page.PageIndex + 1} ({(int)Math.Round(r.Page.SimilarityScore * 100)}%)";
        _origCap.Text = r.Page.DuplicateOfLabel ?? "This one stays";
        UpdateSummary();

        _dupImg.Source = RenderPageThumb(r.Entry.PdfBytes, r.Page.PageIndex);
        _origImg.Source = r.Page.DuplicateOfEntry is not null && r.Page.DuplicateOfPageIndex >= 0
            ? RenderPageThumb(r.Page.DuplicateOfEntry.PdfBytes, r.Page.DuplicateOfPageIndex)
            : null;
    }

    private static BitmapSource? RenderPageThumb(byte[] pdfBytes, int pageIdx)
    {
        try
        {
            using var eng = PdfEngine.OpenBytes(pdfBytes, "preview.pdf", "preview.pdf", null);
            return eng.RenderThumbnail(Math.Clamp(pageIdx, 0, Math.Max(0, eng.PageCount - 1)), 420);
        }
        catch (Exception ex) { AppLogger.Warn("Annexure", "Preview thumbnail could not be rendered", ex.Message); return null; }
    }
}
