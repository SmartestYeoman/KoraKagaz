using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using DataGrid = System.Windows.Controls.DataGrid;
using Grid = System.Windows.Controls.Grid;
using Image = System.Windows.Controls.Image;
using ListBox = System.Windows.Controls.ListBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

// ===========================================================================
// 1. Document Reconciliation Studio (Swap, Date Drift, Fuzzy %, Auto-OCR, Search & Jump)
// ===========================================================================
public sealed class ReconciliationDialog : FluentWindow
{
    private readonly List<PdfEngine> _openEngines = [];
    private readonly Action<PdfEngine, int>? _jumpToPage;
    private readonly ComboBox _srcACombo = new() { Height = 28, FontSize = 11.6, Width = 210 };
    private readonly ComboBox _srcBCombo = new() { Height = 28, FontSize = 11.6, Width = 210 };
    private readonly List<string?> _srcPathsA = [];
    private readonly List<string?> _srcPathsB = [];
    private readonly TextBox _tolBox = new() { Text = "1.00", Width = 58, Height = 26, Padding = new Thickness(6, 2, 6, 2), FontSize = 11.5 };
    private readonly TextBox _dateTolBox = new() { Text = "3", Width = 44, Height = 26, Padding = new Thickness(6, 2, 6, 2), FontSize = 11.5 };
    private readonly TextBox _fuzzyBox = new() { Text = "60", Width = 46, Height = 26, Padding = new Thickness(6, 2, 6, 2), FontSize = 11.5 };
    private readonly CheckBox _chkAutoOcr = new() { Content = "Read scans (OCR)", IsChecked = true, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _searchBox = new() { Width = 200, Height = 26, Padding = new Thickness(8, 2, 8, 2), FontSize = 11.5, ToolTip = "Filter rows by key, description, or amount" };
    private readonly DataGrid _grid;
    private readonly TextBlock _summaryText;
    private readonly Button _runBtn;
    private readonly Button _jumpBtn;
    private readonly Button _exportBtn;
    private readonly List<(string Key, ToggleButton Btn)> _filterBtns = [];
    private string _activeFilterKey = "all";
    private ReconciliationResult? _lastResult;
    private PdfEngine? _doneA, _doneB; // the open files that were compared: the boxes may show others by now

    public ReconciliationDialog(PdfEngine? activeEngine = null, IReadOnlyList<PdfEngine>? otherOpenEngines = null, Action<PdfEngine, int>? jumpToPage = null)
    {
        _jumpToPage = jumpToPage;
        if (activeEngine is not null) _openEngines.Add(activeEngine);
        if (otherOpenEngines is not null) _openEngines.AddRange(otherOpenEngines);

        var shell = DialogChrome.CreateStudioShell(this, "Reconcile", 1120, 660, resizable: true, minWidth: 880, minHeight: 540, iconKey: "reconcile");

        foreach (PdfEngine e in _openEngines)
        {
            _srcACombo.Items.Add($"{e.FileName}  (open)"); _srcPathsA.Add(null);
            _srcBCombo.Items.Add($"{e.FileName}  (open)"); _srcPathsB.Add(null);
        }
        if (_srcACombo.Items.Count > 0) _srcACombo.SelectedIndex = 0;
        if (_srcBCombo.Items.Count > 1) _srcBCombo.SelectedIndex = 1;
        else if (_srcBCombo.Items.Count > 0) _srcBCombo.SelectedIndex = 0;

        var topStack = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };

        // Row 1: Sources A <-> B + Swap + Run
        var srcBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        var bA = DialogChrome.SmallButton("Browse...", (_, _) => { var p = PickSource(); if (p is not null) { _srcACombo.Items.Add(Path.GetFileName(p)); _srcPathsA.Add(p); _srcACombo.SelectedIndex = _srcACombo.Items.Count - 1; } });
        var swapBtn = DialogChrome.SmallButton("⇄", (_, _) => SwapSources()).OnlyWhen(() => _srcACombo.SelectedIndex != _srcBCombo.SelectedIndex || _srcPathsA.Any(p => p is not null) || _srcPathsB.Any(p => p is not null));
        swapBtn.Width = 30; swapBtn.Padding = new Thickness(0); swapBtn.ToolTip = "Swap the two files";
        var bB = DialogChrome.SmallButton("Browse...", (_, _) => { var p = PickSource(); if (p is not null) { _srcBCombo.Items.Add(Path.GetFileName(p)); _srcPathsB.Add(p); _srcBCombo.SelectedIndex = _srcBCombo.Items.Count - 1; } });
        _runBtn = DialogChrome.PrimaryButton("Reconcile", async (_, _) => await RunReconcileAsync(), isDefault: false);
        _runBtn.Height = 28;

        _srcACombo.Margin = new Thickness(0, 0, 4, 4); bA.Margin = new Thickness(0, 0, 6, 4);
        swapBtn.Margin = new Thickness(0, 0, 6, 4);
        _srcBCombo.Margin = new Thickness(0, 0, 4, 4); bB.Margin = new Thickness(0, 0, 12, 4);
        _runBtn.Margin = new Thickness(0, 0, 0, 4);

        srcBar.Children.Add(SrcLabel("File A")); srcBar.Children.Add(_srcACombo); srcBar.Children.Add(bA); srcBar.Children.Add(swapBtn);
        srcBar.Children.Add(SrcLabel("File B")); srcBar.Children.Add(_srcBCombo); srcBar.Children.Add(bB); srcBar.Children.Add(_runBtn);
        topStack.Children.Add(srcBar);

        TextBlock SrcLabel(string t) => new() { Text = t, FontSize = 11.6, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 4) };

        // Row 2: Tolerances (Amount, Date Drift, Fuzzy %, Auto-OCR)
        var optBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        TextBlock Lbl(string t)
        {
            var tb = new TextBlock { Text = t, FontSize = 11.2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 4) };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            return tb;
        }
        _tolBox.NumberOnly(0, 1e12);
        _dateTolBox.NumberOnly(0, 90, whole: true);
        _fuzzyBox.NumberOnly(20, 100);
        _tolBox.Margin = new Thickness(0, 0, 12, 4);
        _dateTolBox.Margin = new Thickness(0, 0, 12, 4);
        _fuzzyBox.Margin = new Thickness(0, 0, 14, 4);
        _chkAutoOcr.Margin = new Thickness(0, 0, 0, 4);

        optBar.Children.Add(Lbl("Amounts may differ by")); optBar.Children.Add(_tolBox);
        optBar.Children.Add(Lbl("Dates may differ by (days)")); optBar.Children.Add(_dateTolBox);
        optBar.Children.Add(Lbl("Text must agree by (%)")); optBar.Children.Add(_fuzzyBox);
        optBar.Children.Add(_chkAutoOcr);
        topStack.Children.Add(optBar);

        // Row 3: Status Filter Pills + Live Text Search Box
        var filterDock = new DockPanel();
        _searchBox.TextChanged += (_, _) => ApplyGridFilter();
        var searchWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        searchWrap.Children.Add(Lbl("Search"));
        searchWrap.Children.Add(_searchBox);
        DockPanel.SetDock(searchWrap, Dock.Right);
        filterDock.Children.Add(searchWrap);

        var filterWrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        Style? ftStyle = Application.Current?.TryFindResource("AtelierPillToggle") as Style;
        foreach (var (k, lbl) in new[]
        {
            ("all", "All"), ("exceptions", "To look at"), ("mismatches", "Different amount"), ("review", "To review"),
            ("only_a", "Only in A"), ("only_b", "Only in B"), ("matched", "Matched")
        })
        {
            string fk = k;
            var tb = new ToggleButton { Content = lbl, IsChecked = fk == "all", Height = 24, Padding = new Thickness(9, 0, 9, 0), Margin = new Thickness(0, 0, 5, 2) };
            if (ftStyle is not null) tb.Style = ftStyle;
            tb.Click += (_, _) => { _activeFilterKey = fk; ApplyGridFilter(); };
            _filterBtns.Add((fk, tb));
            filterWrap.Children.Add(tb);
        }
        filterDock.Children.Add(filterWrap);
        topStack.Children.Add(filterDock);

        _grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, FontSize = 11.6 };
        void AddCol(string header, string prop, double w, bool number = false, bool grows = false)
        {
            var column = new System.Windows.Controls.DataGridTextColumn
            {
                Header = header, Binding = new Binding(prop), MinWidth = w,
                Width = grows ? new System.Windows.Controls.DataGridLength(1, System.Windows.Controls.DataGridLengthUnitType.Star) : new System.Windows.Controls.DataGridLength(w)
            };
            var cell = new Style(typeof(TextBlock));
            cell.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
            cell.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            if (number) cell.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right));
            if (grows) cell.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(prop)));    // a long text is cut off in the table
            column.ElementStyle = cell;
            _grid.Columns.Add(column);
        }
        AddCol("Status", nameof(ReconcileMatchRow.StatusLabel), 115);
        AddCol("Sure", nameof(ReconcileMatchRow.ConfidenceText), 56, number: true);
        AddCol("Reference", nameof(ReconcileMatchRow.MatchedKey), 112);
        AddCol("Date A", nameof(ReconcileMatchRow.DateAText), 98);
        AddCol("Particulars A", nameof(ReconcileMatchRow.DescA), 130, grows: true);
        AddCol("Amount A", nameof(ReconcileMatchRow.AmountAText), 98, number: true);
        AddCol("Date B", nameof(ReconcileMatchRow.DateBText), 98);
        AddCol("Particulars B", nameof(ReconcileMatchRow.DescB), 130, grows: true);
        AddCol("Amount B", nameof(ReconcileMatchRow.AmountBText), 98, number: true);
        AddCol("Difference", nameof(ReconcileMatchRow.VarianceText), 96, number: true);

        _grid.SelectionChanged += (_, _) => UpdateJumpButtonState();
        _grid.MouseDoubleClick += (_, _) => JumpSelectedRowToPdf();

        var bodyDock = new DockPanel();
        DockPanel.SetDock(topStack, Dock.Top);
        bodyDock.Children.Add(topStack);
        bodyDock.Children.Add(_grid);
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(bodyDock));

        _summaryText = new TextBlock { Text = "Choose two files (PDF, Excel or CSV) and click Reconcile", FontSize = 11.4, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 520 };
        _summaryText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        _jumpBtn = DialogChrome.SecondaryButton("Show in the PDF", (_, _) => JumpSelectedRowToPdf());
        _jumpBtn.IsEnabled = false;
        _exportBtn = DialogChrome.SecondaryButton("Save as Excel...", (_, _) => ExportExcel());
        _exportBtn.IsEnabled = false;
        var closeBtn = DialogChrome.PrimaryButton("Close", (_, _) => DialogResult = true);
        shell.SetFooter([_summaryText], [_jumpBtn, _exportBtn, closeBtn]);
    }

    private void SwapSources()
    {
        var itemsA = _srcACombo.Items.Cast<object>().ToList();
        var itemsB = _srcBCombo.Items.Cast<object>().ToList();
        var pathsA = _srcPathsA.ToList();
        var pathsB = _srcPathsB.ToList();
        int idxA = _srcACombo.SelectedIndex;
        int idxB = _srcBCombo.SelectedIndex;

        _srcACombo.Items.Clear(); _srcPathsA.Clear();
        _srcBCombo.Items.Clear(); _srcPathsB.Clear();
        foreach (var it in itemsB) _srcACombo.Items.Add(it);
        _srcPathsA.AddRange(pathsB);
        foreach (var it in itemsA) _srcBCombo.Items.Add(it);
        _srcPathsB.AddRange(pathsA);

        if (idxB >= 0 && idxB < _srcACombo.Items.Count) _srcACombo.SelectedIndex = idxB;
        if (idxA >= 0 && idxA < _srcBCombo.Items.Count) _srcBCombo.SelectedIndex = idxA;
    }

    private void ApplyGridFilter()
    {
        foreach (var fb in _filterBtns) fb.Btn.IsChecked = fb.Key == _activeFilterKey;
        if (_lastResult is null) return;
        IEnumerable<ReconcileMatchRow> rows = _activeFilterKey switch
        {
            "exceptions" => _lastResult.Rows.Where(r => r.IsException),
            "mismatches" => _lastResult.Rows.Where(r => r.Status == ReconcileMatchStatus.ValueMismatch),
            "review" => _lastResult.Rows.Where(r => r.Status == ReconcileMatchStatus.NeedsReview),
            "only_a" => _lastResult.Rows.Where(r => r.Status == ReconcileMatchStatus.OnlyInA),
            "only_b" => _lastResult.Rows.Where(r => r.Status == ReconcileMatchStatus.OnlyInB),
            "matched" => _lastResult.Rows.Where(r => r.Status is ReconcileMatchStatus.ExactMatch or ReconcileMatchStatus.ToleranceMatch),
            _ => _lastResult.Rows
        };
        string q = _searchBox.Text.Trim();
        if (!string.IsNullOrEmpty(q))
        {
            rows = rows.Where(r =>
                r.MatchedKey.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.DescA.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.DescB.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.AmountAText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.AmountBText.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        _grid.ItemsSource = rows.ToList();
        UpdateJumpButtonState();
    }

    private void UpdateJumpButtonState()
    {
        if (_grid.SelectedItem is not ReconcileMatchRow row || _jumpToPage is null) { _jumpBtn.IsEnabled = false; return; }
        _jumpBtn.IsEnabled = (_doneA is not null && row.ItemA?.PdfPageIndex is int) || (_doneB is not null && row.ItemB?.PdfPageIndex is int);
    }

    private void JumpSelectedRowToPdf()
    {
        if (_grid.SelectedItem is not ReconcileMatchRow row || _jumpToPage is null) return;
        if (_doneA is not null && row.ItemA?.PdfPageIndex is int pgA)
            _jumpToPage.Invoke(_doneA, pgA);
        else if (_doneB is not null && row.ItemB?.PdfPageIndex is int pgB)
            _jumpToPage.Invoke(_doneB, pgB);
    }

    private string? PickSource()
    {
        var dlg = new OpenFileDialog { Filter = "PDF / Excel / CSV (*.pdf;*.xlsx;*.csv)|*.pdf;*.xlsx;*.csv|All Files (*.*)|*.*" };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (Outside.Choose(dlg, this) != true) return null;
        DialogPathMemory.RememberOpenPath(dlg.FileName);
        return dlg.FileName;
    }

    private async Task RunReconcileAsync()
    {
        _runBtn.IsEnabled = false;
        _summaryText.Text = "Reading both files and comparing...";
        try
        {
            decimal tol = (decimal)Math.Clamp(Entries.Number(_tolBox.Text, 1), 0, 1e12);
            int dateDays = (int)Math.Clamp(Entries.Number(_dateTolBox.Text, 3), 0, 90);
            double fuzzyPct = Math.Clamp(Entries.Number(_fuzzyBox.Text, 60) / 100, 0.2, 1);
            var opts = new ReconcileOptions(AmountTolerance: tol, DateToleranceDays: dateDays, MinTextSimilarity: fuzzyPct, UseOcrForScanned: _chkAutoOcr.IsChecked == true);

            async Task<(string Label, List<ReconcileRecord> Recs, PdfEngine? Open)> LoadSide(ComboBox cmb, List<string?> paths, List<ReconcileExcludedRow> leftOut)
            {
                int idx = cmb.SelectedIndex;
                if (idx >= 0 && idx < paths.Count && !string.IsNullOrWhiteSpace(paths[idx]) && File.Exists(paths[idx]))
                    return (Path.GetFileName(paths[idx]!), await ReconciliationService.ExtractRecordsFromFileAsync(paths[idx]!, password: null, useOcrForScanned: opts.UseOcrForScanned, excluded: leftOut), null);
                if (idx >= 0 && idx < _openEngines.Count)
                {
                    PdfEngine e = _openEngines[idx];
                    return (e.FileName, await ReconciliationService.ExtractRecordsFromPdfEngineAsync(e, opts.UseOcrForScanned, excluded: leftOut), e);
                }
                return ("Empty", [], null);
            }

            List<ReconcileExcludedRow> leftOutA = [], leftOutB = [];
            var a = await LoadSide(_srcACombo, _srcPathsA, leftOutA);
            var b = await LoadSide(_srcBCombo, _srcPathsB, leftOutB);
            _lastResult = await Task.Run(() => ReconciliationService.Reconcile(a.Label, a.Recs, b.Label, b.Recs, opts) with { ExcludedA = leftOutA, ExcludedB = leftOutB });
            (_doneA, _doneB) = (a.Open, b.Open);
            ApplyGridFilter();
            _exportBtn.IsEnabled = _lastResult.Rows.Count > 0;
            _summaryText.Text = Summary(_lastResult);
            if (leftOutA.Count + leftOutB.Count > 0) _summaryText.Text += $" · Not compared: {leftOutA.Count} + {leftOutB.Count} total/balance rows (listed in the Excel report)";
        }
        catch (Exception ex) { _summaryText.Text = $"Error: {ex.Plain()}"; }
        finally { _runBtn.IsEnabled = true; }
    }

    private static string Summary(ReconciliationResult r) =>
        $"{r.ExactCount + r.ToleranceCount} matched · {r.MismatchCount} with a different amount · {r.NeedsReviewCount} to review · {r.OnlyInACount} only in A · {r.OnlyInBCount} only in B · difference {r.NetVariance:#,##0.00}";

    internal void LoadPreviewResultForAudit(ReconciliationResult result)
    {
        _lastResult = result;
        ApplyGridFilter();
        _exportBtn.IsEnabled = result.Rows.Count > 0;
        _summaryText.Text = Summary(result);
    }

    private void ExportExcel()
    {
        if (_lastResult is null) return;
        var sfd = new SaveFileDialog { Filter = "Excel Workbook (*.xlsx)|*.xlsx", FileName = "Reconciliation_Report.xlsx" };
        DialogPathMemory.ApplySaveDirectory(sfd);
        if (Outside.Choose(sfd, this) != true) return;
        DialogPathMemory.RememberSavePath(sfd.FileName);
        try
        {
            ReconciliationService.ExportToExcel(_lastResult, sfd.FileName);
            if (MessageBox.Show(this, $"Saved reconciliation report to:\n{sfd.FileName}\n\nOpen the Excel report now?", "Export Complete", MessageBoxButton.YesNo, MessageBoxImage.Information) == System.Windows.MessageBoxResult.Yes)
            {
                try { Outside.Start(new System.Diagnostics.ProcessStartInfo(sfd.FileName) { UseShellExecute = true }); }
                catch (Exception openEx) { AppLogger.Warn("Reconcile", "Could not open exported Excel report", openEx.Message); }
            }
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Plain(), "Export Failed", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
}

// ===========================================================================
// 2. Visual & Text PDF Compare Inspector (+ Next Changed Page + Color Legend)
// ===========================================================================
public sealed class PdfCompareDialog : FluentWindow
{
    private readonly PdfEngine _leftEngine;
    private PdfEngine? _rightEngine;
    private bool _ownsRight;
    private readonly List<PdfEngine> _others;
    private int _pageIndex;
    private PdfDiffSummary? _summary;
    private CancellationTokenSource? _compareCts;
    private Task _activeCompareTask = Task.CompletedTask;
    private bool _isClosed;

    private readonly ComboBox _rightCombo = new() { Width = 220, Height = 28, FontSize = 11.6 };
    private readonly Image _leftImg = new() { Stretch = Stretch.Uniform };
    private readonly Image _rightImg = new() { Stretch = Stretch.Uniform };
    private readonly Image _diffImg = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _pageInfo;
    private readonly Button _nextChangedBtn;
    private readonly TextBox _textDiffBox;

    public PdfCompareDialog(PdfEngine primaryEngine, IReadOnlyList<PdfEngine> otherOpenEngines, PdfEngine? initialCompareEngine = null)
    {
        _leftEngine = primaryEngine;
        _others = otherOpenEngines.ToList();
        _rightEngine = initialCompareEngine ?? _others.FirstOrDefault();

        var shell = DialogChrome.CreateStudioShell(this, $"Compare PDFs — {primaryEngine.FileName}", 1080, 650, resizable: true, minWidth: 880, minHeight: 540, iconKey: "diff");

        var bodyDock = new DockPanel();
        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };

        var leftBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (PdfEngine o in _others) _rightCombo.Items.Add(o.FileName);
        if (_rightEngine is not null) _rightCombo.SelectedIndex = Math.Max(0, _others.IndexOf(_rightEngine));
        _rightCombo.SelectionChanged += (_, _) =>
        {
            if (_rightCombo.SelectedIndex >= 0 && _rightCombo.SelectedIndex < _others.Count)
            {
                DisposeOwnedRightEngineWhenIdle();
                _rightEngine = _others[_rightCombo.SelectedIndex];
                RecomputeSummaryAndRefresh();
            }
        };
        var pickBtn = DialogChrome.SmallButton("Browse PDF...", (_, _) => PickCompareFile()); pickBtn.Margin = new Thickness(6, 0, 10, 2);
        var prevBtn = DialogChrome.SmallButton("◀ Prev", (_, _) => { _pageIndex = Math.Max(0, _pageIndex - 1); RefreshDiff(); }).OnlyWhen(() => _pageIndex > 0); prevBtn.Margin = new Thickness(0, 0, 4, 2);
        var nextBtn = DialogChrome.SmallButton("Next ▶", (_, _) => { _pageIndex++; RefreshDiff(); }); nextBtn.Margin = new Thickness(0, 0, 6, 2);
        _nextChangedBtn = DialogChrome.SmallButton("Next Changed Page", (_, _) => JumpToNextChangedPage()); _nextChangedBtn.Margin = new Thickness(0, 0, 10, 2); _nextChangedBtn.IsEnabled = false;

        Style? cmpToggleStyle = Application.Current?.TryFindResource("AtelierPillToggle") as Style;
        var sideBtn = new ToggleButton { Content = "Two Pages", IsChecked = false, Height = 24, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 4, 2) };
        var diffBtn = new ToggleButton { Content = "Differences", IsChecked = true, Height = 24, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 0, 2) };
        if (cmpToggleStyle is not null) { sideBtn.Style = cmpToggleStyle; diffBtn.Style = cmpToggleStyle; }

        _rightCombo.Margin = new Thickness(0, 0, 0, 2);
        leftBar.Children.Add(_rightCombo); leftBar.Children.Add(pickBtn); leftBar.Children.Add(prevBtn); leftBar.Children.Add(nextBtn);
        leftBar.Children.Add(_nextChangedBtn); leftBar.Children.Add(sideBtn); leftBar.Children.Add(diffBtn);
        topDock.Children.Add(leftBar);

        _pageInfo = new TextBlock { Text = "Select a second PDF to compare", FontSize = 11.4, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _pageInfo.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        DockPanel.SetDock(_pageInfo, Dock.Right);
        topDock.Children.Insert(0, _pageInfo);
        DockPanel.SetDock(topDock, Dock.Top);
        bodyDock.Children.Add(topDock);

        // Color Legend Bar
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        void AddLegendDot(string lbl, Color c)
        {
            legend.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(c), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) });
            var t = new TextBlock { Text = lbl, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            legend.Children.Add(t);
        }
        AddLegendDot("Red = Removed", Color.FromRgb(220, 38, 38));
        AddLegendDot("Green = Added", Color.FromRgb(22, 163, 74));
        AddLegendDot("Amber = Changed", Color.FromRgb(217, 119, 6));
        DockPanel.SetDock(legend, Dock.Top);
        bodyDock.Children.Add(legend);

        var splitGrid = new Grid();
        splitGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        splitGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(126) });

        var imgGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        var colGap2 = new ColumnDefinition { Width = new GridLength(10) };
        var colDiff = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
        imgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        imgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        imgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        imgGrid.ColumnDefinitions.Add(colGap2);
        imgGrid.ColumnDefinitions.Add(colDiff);

        Border ImgCard(string cap, Image img)
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var tb = new TextBlock { Text = cap, FontSize = 11, FontWeight = FontWeights.SemiBold, Padding = new Thickness(10, 6, 10, 6) };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            var cb = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = tb };
            cb.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            Grid.SetRow(cb, 0); g.Children.Add(cb);
            var well = new Border { Padding = new Thickness(8), CornerRadius = new CornerRadius(0, 0, 7, 7), Child = img };
            well.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
            Grid.SetRow(well, 1); g.Children.Add(well);
            var outer = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), ClipToBounds = true, Child = g };
            outer.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
            outer.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            return outer;
        }

        var c1 = ImgCard("This PDF", _leftImg); Grid.SetColumn(c1, 0);
        var c2 = ImgCard("The other PDF", _rightImg); Grid.SetColumn(c2, 2);
        var c3 = ImgCard("Differences", _diffImg); Grid.SetColumn(c3, 4);
        sideBtn.Click += (_, _) => { sideBtn.IsChecked = true; diffBtn.IsChecked = false; c3.Visibility = Visibility.Collapsed; colGap2.Width = new GridLength(0); colDiff.Width = new GridLength(0); };
        diffBtn.Click += (_, _) => { sideBtn.IsChecked = false; diffBtn.IsChecked = true; c3.Visibility = Visibility.Visible; colGap2.Width = new GridLength(10); colDiff.Width = new GridLength(1, GridUnitType.Star); };
        imgGrid.Children.Add(c1); imgGrid.Children.Add(c2); imgGrid.Children.Add(c3);
        Grid.SetRow(imgGrid, 0); splitGrid.Children.Add(imgGrid);

        _textDiffBox = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10, 8, 10, 8), FontSize = 11.4 };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) _textDiffBox.FontFamily = mf;
        Grid.SetRow(_textDiffBox, 1); splitGrid.Children.Add(_textDiffBox);

        bodyDock.Children.Add(splitGrid);
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(bodyDock));

        var closeBtn = DialogChrome.PrimaryButton("Close", (_, _) => DialogResult = true);
        shell.SetFooter(null, [closeBtn]);

        Loaded += (_, _) => RecomputeSummaryAndRefresh();
        Closed += (_, _) =>
        {
            _isClosed = true;
            DisposeOwnedRightEngineWhenIdle();
        };
    }

    private void DisposeOwnedRightEngineWhenIdle()
    {
        _compareCts?.Cancel();
        _compareCts?.Dispose();
        _compareCts = null;

        if (!_ownsRight) return;
        PdfEngine? toDispose = _rightEngine;
        _ownsRight = false;
        if (toDispose is null) return;

        Task inflight = _activeCompareTask;
        if (inflight.IsCompleted)
        {
            toDispose.Dispose();
        }
        else
        {
            _activeCompareTask = inflight.ContinueWith(_ =>
            {
                try { toDispose.Dispose(); }
                catch (Exception ex) { AppLogger.Warn("Compare", "Deferred comparison engine dispose warning", ex.Message); }
            }, TaskScheduler.Default);
        }
    }

    private void RecomputeSummaryAndRefresh()
    {
        _compareCts?.Cancel();
        _compareCts?.Dispose();
        _compareCts = new CancellationTokenSource();
        CancellationToken ct = _compareCts.Token;
        _summary = null;
        _nextChangedBtn.IsEnabled = false;
        _activeCompareTask = RecomputeAndRenderAsync(recomputeSummary: true, ct);
    }

    private void JumpToNextChangedPage()
    {
        if (_summary is null || _summary.ChangedPageIndices.Count == 0) return;
        int next = _summary.ChangedPageIndices.FirstOrDefault(p => p > _pageIndex, _summary.ChangedPageIndices[0]);
        _pageIndex = next;
        RefreshDiff();
    }

    private void PickCompareFile()
    {
        var dlg = new OpenFileDialog { Title = "Select Comparison PDF", Filter = "PDF Documents (*.pdf)|*.pdf" };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (Outside.Choose(dlg, this) != true) return;
        DialogPathMemory.RememberOpenPath(dlg.FileName);

        string filePath = dlg.FileName;
        string fileName = Path.GetFileName(filePath);
        string? pwd = null;
        while (true)
        {
            try
            {
                PdfEngine opened = PdfEngine.OpenFile(filePath, pwd);
                DisposeOwnedRightEngineWhenIdle();
                _rightEngine = opened;
                _ownsRight = true;
                _rightCombo.Items.Add(_rightEngine.FileName);
                _rightCombo.SelectedIndex = _rightCombo.Items.Count - 1;
                _pageIndex = 0;
                RecomputeSummaryAndRefresh();
                return;
            }
            catch (PdfPasswordRequiredException)
            {
                var pwdDlg = new PasswordDialog(fileName) { Owner = this };
                if (pwdDlg.ShowDialog() != true) return;
                pwd = pwdDlg.EnteredPassword;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Plain(), "Open PDF", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }
    }

    internal async Task WaitForCompareAsync()
    {
        try { await _activeCompareTask; }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex) { AppLogger.Warn("Compare", "Compare task wait interrupted", ex.Message); }
    }

#if INCLUDE_QA_TOOLS
    internal void SetOwnedRightEngineForAudit(PdfEngine engine)
    {
        DisposeOwnedRightEngineWhenIdle();
        _rightEngine = engine;
        _ownsRight = true;
        _pageIndex = 0;
        RecomputeSummaryAndRefresh();
    }
#endif

    private void RefreshDiff()
    {
        _compareCts?.Cancel();
        _compareCts?.Dispose();
        _compareCts = new CancellationTokenSource();
        CancellationToken ct = _compareCts.Token;
        // Going to another page stops the count of the changed pages; then it has to start again
        _activeCompareTask = RecomputeAndRenderAsync(recomputeSummary: _summary is null, ct);
    }

    private async Task RecomputeAndRenderAsync(bool recomputeSummary, CancellationToken ct)
    {
        PdfEngine? right = _rightEngine;
        if (right is null)
        {
            _summary = null;
            _nextChangedBtn.IsEnabled = false;
            _pageInfo.Text = "Select a second PDF to compare";
            _textDiffBox.Text = "Click 'Browse PDF...' or open a second tab to compare documents.";
            return;
        }

        int maxPages = Math.Max(1, Math.Max(_leftEngine.PageCount, right.PageCount));
        _pageIndex = Math.Clamp(_pageIndex, 0, maxPages - 1);
        int pageSnap = _pageIndex;
        _pageInfo.Text = $"Comparing Page {pageSnap + 1} / {maxPages}...";

        try
        {
            (PdfDiffSummary? summary, PdfPageDiffResult res) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                PdfDiffSummary? sum = recomputeSummary ? PdfDiffService.ComputeQuickSummary(_leftEngine, right) : _summary;
                ct.ThrowIfCancellationRequested();
                PdfPageDiffResult pageRes = PdfDiffService.ComparePage(_leftEngine, right, pageSnap, widthPx: 480);
                return (sum, pageRes);
            }, ct);

            if (_isClosed || ct.IsCancellationRequested || !ReferenceEquals(_rightEngine, right)) return;

            if (recomputeSummary)
            {
                _summary = summary;
                _nextChangedBtn.IsEnabled = _summary is not null && _summary.ChangedPageIndices.Count > 0;
            }

            _leftImg.Source = res.LeftImage;
            _rightImg.Source = res.RightImage;
            _diffImg.Source = res.DiffOverlayImage;
            string sumTag = _summary is not null ? $" ({_summary.PagesWithChanges} changed)" : "";
            _pageInfo.Text = $"Page {pageSnap + 1} / {maxPages}{sumTag} · {(res.HasDifferences ? $"{res.ChangedPixelPercent:0.00}% changed" : "Identical")}";
            var sb = new StringBuilder();
            foreach (string r in res.RemovedLines) sb.AppendLine($"− {r}");
            foreach (string a in res.AddedLines) sb.AppendLine($"+ {a}");
            _textDiffBox.Text = sb.Length > 0 ? sb.ToString() : "No text line differences on this page.";
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        catch (Exception ex)
        {
            if (!_isClosed && !ct.IsCancellationRequested)
                _textDiffBox.Text = ex.Plain();
        }
    }
}

// ===========================================================================
// 3. Saved Signatures, Stamps & Images Library (+ Edit in Studio & Rename)
// ===========================================================================
public sealed class SavedImageLibraryDialog : FluentWindow
{
    private readonly string? _customDir;
    private readonly WrapPanel _cardsPanel = new();

    public SavedImageLibraryAction Action { get; private set; } = SavedImageLibraryAction.Cancel;
    public BitmapSource? SelectedBitmap { get; private set; }
    public string SelectedName { get; private set; } = string.Empty;

    public SavedImageLibraryDialog(string? customDir = null)
    {
        _customDir = customDir;
        var shell = DialogChrome.CreateStudioShell(this, "Saved Pictures and Signatures", 780, 540, resizable: true, minWidth: 600, minHeight: 420, iconKey: "image");

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = DialogChrome.CreateFocusedSheetBody(_cardsPanel) };
        shell.Workspace.Children.Add(scroll);

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { Action = SavedImageLibraryAction.Cancel; DialogResult = false; }, isCancel: true);
        var importBtn = DialogChrome.PrimaryButton("+ New Picture...", (_, _) => { Action = SavedImageLibraryAction.ImportNew; DialogResult = true; });
        shell.SetFooter(null, [cancelBtn, importBtn]);

        Rebuild();
    }

    private void Rebuild()
    {
        _cardsPanel.Children.Clear();
        List<SavedImageEntry> entries = SavedImageLibrary.List(_customDir);
        if (entries.Count == 0)
        {
            _cardsPanel.Children.Add(DialogChrome.DiagnosticStrip("No saved stamps or images yet — click '+ New Picture...' to add one.", "muted", topMargin: 0));
            return;
        }
        foreach (SavedImageEntry e in entries)
        {
            SavedImageEntry entry = e;
            BitmapSource? bmp = SavedImageLibrary.LoadBitmap(entry, _customDir);
            var sp = new StackPanel { Width = 172 };
            var imgHost = new Border { Height = 100, Background = Brushes.White, CornerRadius = new CornerRadius(4), Padding = new Thickness(6), Child = new Image { Source = bmp, Stretch = Stretch.Uniform } };
            sp.Children.Add(imgHost);
            var nm = new TextBlock { Text = entry.Name, FontSize = 11.6, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 6, 0, 6) };
            nm.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            sp.Children.Add(nm);

            var row1 = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var del = DialogChrome.SmallButton("×", (_, _) => { SavedImageLibrary.Delete(entry.Id, _customDir); Rebuild(); });
            del.Width = 26; del.Padding = new Thickness(0); del.ToolTip = "Delete from library";
            DockPanel.SetDock(del, Dock.Right);
            row1.Children.Add(del);
            var use = DialogChrome.PrimaryButton("Place", (_, _) => { SelectedBitmap = bmp; SelectedName = entry.Name; Action = SavedImageLibraryAction.PlaceSaved; DialogResult = true; }, isDefault: false);
            use.Height = 25; use.Margin = new Thickness(0, 0, 5, 0);
            row1.Children.Add(use);
            sp.Children.Add(row1);

            var row2 = new Grid();
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var editBtn = DialogChrome.SmallButton("Edit", (_, _) =>
            {
                if (bmp is null) return;
                var ed = new ImageEditorDialog(bmp, entry.Name) { Owner = this };
                if (ed.ShowDialog() == true && ed.ResultImage is not null)
                {
                    SavedImageLibrary.SaveImage(ed.ResultImage, entry.Name, replaceId: entry.Id, customDir: _customDir);
                    Rebuild();
                }
            });
            editBtn.Height = 23; editBtn.FontSize = 10.8;
            var renBtn = DialogChrome.SmallButton("Rename", (_, _) =>
            {
                var dlg = new NoteInputDialog("Rename Saved Image", "New Name:", entry.Name, "Save") { Owner = this };
                if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.NoteText))
                {
                    SavedImageLibrary.Rename(entry.Id, dlg.NoteText.Trim(), _customDir);
                    Rebuild();
                }
            });
            renBtn.Height = 23; renBtn.FontSize = 10.8;
            Grid.SetColumn(editBtn, 0); Grid.SetColumn(renBtn, 2);
            row2.Children.Add(editBtn); row2.Children.Add(renBtn);
            sp.Children.Add(row2);

            var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(8), Margin = new Thickness(0, 0, 10, 10), Child = sp };
            card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            _cardsPanel.Children.Add(card);
        }
    }
}

// ===========================================================================
// 4. Batch Processing Studio (+ Add Folder & Dynamic Redaction Profile Selector)
// ===========================================================================
public sealed class BatchStudioDialog : FluentWindow
{
    private readonly ObservableCollection<string> _files = [];
    private readonly ListBox _listBox;
    private readonly ComboBox _opCombo = new() { Height = 30, FontSize = 12 };
    private readonly StackPanel _paramPanel = new();
    private readonly TextBlock _paramLbl;
    private readonly TextBox _paramBox = new() { Text = "CONFIDENTIAL", Height = 28, Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
    private readonly StackPanel _profilePanel = new() { Visibility = Visibility.Collapsed };
    private readonly ComboBox _profileCombo = new() { Height = 28, FontSize = 11.8 };
    private readonly DialogChrome.StudioShell _shell;
    private readonly TextBlock _statusText;
    private readonly Button _runBtn;

    public BatchStudioDialog()
    {
        var shell = DialogChrome.CreateStudioShell(this, "Many Files at Once", 940, 590, resizable: true, minWidth: 760, minHeight: 460, iconKey: "batch");
        _shell = shell;
        var panes = DialogChrome.CreateMasterDetail(rightWidth: 340);
        shell.Workspace.Children.Add(panes.Root);

        var leftDock = new DockPanel();
        var topBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var addBtn = DialogChrome.SmallButton("+ Add PDFs...", (_, _) => AddPdfs());
        var addFldBtn = DialogChrome.SmallButton("+ Add Folder...", (_, _) => AddFolder());
        var rmBtn = DialogChrome.SmallButton("Remove", (_, _) => { if (_listBox is not null && _listBox.SelectedIndex >= 0) _files.RemoveAt(_listBox.SelectedIndex); }).OnlyWhen(() => _listBox?.SelectedIndex >= 0);
        var clrBtn = DialogChrome.SmallButton("Clear", (_, _) => _files.Clear()).OnlyWhen(() => _files.Count > 0);
        addBtn.Margin = new Thickness(0, 0, 6, 2); addFldBtn.Margin = new Thickness(0, 0, 6, 2); rmBtn.Margin = new Thickness(0, 0, 4, 2);
        topBar.Children.Add(addBtn); topBar.Children.Add(addFldBtn); topBar.Children.Add(rmBtn); topBar.Children.Add(clrBtn);
        var topBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 9, 14, 7), Child = topBar };
        topBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        DockPanel.SetDock(topBd, Dock.Top);
        leftDock.Children.Add(topBd);

        _listBox = new ListBox { ItemsSource = _files, BorderThickness = new Thickness(0), Padding = new Thickness(14, 10, 14, 10), Tag = "Drop PDFs or folders here" };
        ListBoxDragReorderBehavior.Attach(_listBox, _files, onExternalFilesDropped: paths =>
        {
            foreach (string p in paths)
            {
                if (Directory.Exists(p))
                    foreach (string f in BatchProcessorService.PdfsIn(p)) AddUnique(f);
                else if (p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) AddUnique(p);
            }
        });
        leftDock.Children.Add(_listBox);
        panes.LeftPane.Child = leftDock;

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("What to do", 0, 8));
        static string FormatBatchOp(BatchOperationKind op) => op switch
        {
            BatchOperationKind.CompressLossless => "Compress without any loss",
            BatchOperationKind.CompressBalanced150 => "Compress, recommended",
            BatchOperationKind.CompressSmallest => "Compress, smallest file",
            BatchOperationKind.CompressBelowSize => "Compress, each file below a size",
            BatchOperationKind.AddWatermark => "Watermark",
            BatchOperationKind.AddBatesFooter => "Running page numbers",
            BatchOperationKind.DeskewNormalizeA4 => "Straighten scans, all pages A4",
            BatchOperationKind.OfflineOcr => "Read scans (OCR)",
            BatchOperationKind.AutoRedactPii => "Redact private data",
            BatchOperationKind.SanitizeMetadata => "Remove hidden data",
            BatchOperationKind.ConvertToPdfA2b => "Save as PDF/A",
            _ => op.ToString()
        };
        int defaultIdx = 0;
        // The four ways to compress stand together, as in the Compress window
        BatchOperationKind[] allOps = [.. Enum.GetValues<BatchOperationKind>().OrderBy(k => k switch { BatchOperationKind.CompressBalanced150 => 0, BatchOperationKind.CompressLossless => 1, BatchOperationKind.CompressSmallest => 2, BatchOperationKind.CompressBelowSize => 3, _ => 4 + (int)k })];
        for (int i = 0; i < allOps.Length; i++)
        {
            _opCombo.Items.Add(new ComboBoxItem { Content = FormatBatchOp(allOps[i]), Tag = allOps[i] });
            if (allOps[i] == BatchOperationKind.CompressBalanced150) defaultIdx = i;
        }
        _opCombo.SelectedIndex = defaultIdx;
        _opCombo.Margin = new Thickness(0, 0, 0, 12);
        sp.Children.Add(_opCombo);

        _paramLbl = DialogChrome.FieldLabel("Watermark Text:");
        _paramPanel.Children.Add(_paramLbl);
        _paramBox.Margin = new Thickness(0, 0, 0, 12);
        _paramPanel.Children.Add(_paramBox);
        sp.Children.Add(_paramPanel);

        _profilePanel.Children.Add(DialogChrome.FieldLabel("Saved Redaction Profile:"));
        _profileCombo.ItemsSource = RedactionProfileStore.LoadAll();
        if (_profileCombo.Items.Count > 0) _profileCombo.SelectedIndex = 0;
        _profileCombo.Margin = new Thickness(0, 0, 0, 12);
        _profilePanel.Children.Add(_profileCombo);
        sp.Children.Add(_profilePanel);

        void SyncOpFields()
        {
            BatchOperationKind op = _opCombo.SelectedItem is ComboBoxItem { Tag: BatchOperationKind k } ? k : BatchOperationKind.CompressBalanced150;
            if (op == BatchOperationKind.AddWatermark)
            {
                _paramLbl.Text = "Watermark Text:";
                if (_paramBox.Text is "ANNEX-" or "2") _paramBox.Text = "CONFIDENTIAL";
                _paramPanel.Visibility = Visibility.Visible;
                _profilePanel.Visibility = Visibility.Collapsed;
            }
            else if (op == BatchOperationKind.AddBatesFooter)
            {
                _paramLbl.Text = "Text before the number:";
                if (_paramBox.Text is "CONFIDENTIAL" or "2") _paramBox.Text = "ANNEX-";
                _paramPanel.Visibility = Visibility.Visible;
                _profilePanel.Visibility = Visibility.Collapsed;
            }
            else if (op == BatchOperationKind.CompressBelowSize)
            {
                _paramLbl.Text = "At most, in MB for each file:";
                if (_paramBox.Text is "CONFIDENTIAL" or "ANNEX-") _paramBox.Text = "2";
                _paramPanel.Visibility = Visibility.Visible;
                _profilePanel.Visibility = Visibility.Collapsed;
            }
            else if (op == BatchOperationKind.AutoRedactPii)
            {
                _paramPanel.Visibility = Visibility.Collapsed;
                _profilePanel.Visibility = Visibility.Visible;
            }
            else
            {
                _paramPanel.Visibility = Visibility.Collapsed;
                _profilePanel.Visibility = Visibility.Collapsed;
            }
        }
        _opCombo.SelectionChanged += (_, _) => SyncOpFields();
        SyncOpFields();

        panes.RightPane.Child = sp;

        _statusText = new TextBlock { Text = "Ready", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var closeBtn = DialogChrome.SecondaryButton("Close", (_, _) => { if (_shell.IsTaskRunning) Close(); else DialogResult = false; }, isCancel: true);
        _runBtn = DialogChrome.PrimaryButton("Start...", async (_, _) => await RunBatchAsync());
        shell.SetFooter([_statusText], [closeBtn, _runBtn]);

    }

    internal string? OutputFolder { get; private set; }
    internal string Outcome { get; private set; } = "";
    /// <summary>Each file that was not done, and each that was done with something to know about it.</summary>
    internal List<string> Problems { get; private set; } = [];

    private async Task<Dictionary<string, string>> AskPasswordsAsync()
    {
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        List<string> files = [.. _files];
        _statusText.Text = "Looking at the files...";
        _runBtn.IsEnabled = false;
        List<string> locked;
        try { locked = await Task.Run(() => BatchProcessorService.Locked(files)); }
        finally { _runBtn.IsEnabled = true; _statusText.Text = "Ready"; }
        foreach (string file in locked)
        {
            // Files that belong together often have the same password
            string? right = known.Values.Distinct().FirstOrDefault(p => Opens(file, p));
            while (right is null)
            {
                var ask = new PasswordDialog(Path.GetFileName(file)) { Owner = this };
                if (ask.ShowDialog() != true) break; // stays closed and is named in the result
                if (Opens(file, ask.EnteredPassword)) right = ask.EnteredPassword;
            }
            if (right is not null) known[file] = right;
        }
        return known;

        static bool Opens(string file, string password)
        {
            try { using PdfEngine e = PdfEngine.OpenFile(file, password); return true; }
            catch (Exception) { return false; /* the answer to the question: this password does not open it */ }
        }
    }

    private void AddUnique(string f)
    {
        if (!_files.Contains(f, StringComparer.OrdinalIgnoreCase)) _files.Add(f);
    }

    private void AddPdfs()
    {
        var dlg = new OpenFileDialog { Filter = "PDF Documents (*.pdf)|*.pdf", Multiselect = true };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (Outside.Choose(dlg, this) == true && dlg.FileNames.Length > 0)
        {
            DialogPathMemory.RememberOpenPath(dlg.FileNames[0]);
            foreach (string f in dlg.FileNames) AddUnique(f);
        }
    }

    private void AddFolder()
    {
        var fd = new OpenFolderDialog { Title = "Select Folder Containing PDFs" };
        if (!string.IsNullOrEmpty(DialogPathMemory.LastOpenDirectory)) fd.InitialDirectory = DialogPathMemory.LastOpenDirectory;
        if (Outside.Choose(fd, this) == true && Directory.Exists(fd.FolderName))
        {
            DialogPathMemory.RememberOpenPath(fd.FolderName);
            foreach (string f in BatchProcessorService.PdfsIn(fd.FolderName)) AddUnique(f);
        }
    }

    private async Task RunBatchAsync()
    {
        if (_files.Count == 0) { AddPdfs(); return; }
        BatchOperationKind op = _opCombo.SelectedItem is ComboBoxItem { Tag: BatchOperationKind k } ? k : BatchOperationKind.CompressBalanced150;
        double limit = 2;
        if (op == BatchOperationKind.CompressBelowSize && !(double.TryParse(_paramBox.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out limit) && limit is >= 0.05 and <= 2000))
        {
            _statusText.Text = "Type a size between 0.05 and 2000 MB";
            _paramBox.Focus();
            return;
        }
        var fd = new OpenFolderDialog { Title = "Select Output Folder for Processed PDFs" };
        DialogPathMemory.ApplyOutputFolder(fd);
        if (Outside.Choose(fd, this) != true) return;
        DialogPathMemory.RememberOutputFolder(fd.FolderName);

        var prof = _profileCombo.SelectedItem as RedactionProfile;
        var opts = new BatchRunOptions(op, WatermarkText: _paramBox.Text.Trim(), BatesPrefix: _paramBox.Text.Trim(), RedactProfile: prof, LimitMb: limit, Passwords: await AskPasswordsAsync());

        if (_shell.IsTaskRunning) return;
        _runBtn.IsEnabled = false;
        List<string> files = [.. _files];
        bool done = await _shell.Track(WorkAsync());
        if (IsLoaded) { _runBtn.IsEnabled = true; if (done) DialogResult = true; }

        async Task<bool> WorkAsync()
        {
            try
            {
                BatchRunSummary sum = await _shell.RunInDialogAsync($"{(_opCombo.SelectedItem as ComboBoxItem)?.Content} ({Words.N(files.Count, "file")})", (report, ct) =>
                {
                    var prog = new Progress<(int Done, int Total, string CurrentFile)>(p => report($"{p.Done} of {p.Total}: {p.CurrentFile}", p.Total > 0 ? p.Done * 100.0 / p.Total : 0));
                    return BatchProcessorService.RunBatchAsync(files, fd.FolderName, opts, prog, ct);
                });
                OutputFolder = sum.SucceededCount > 0 ? fd.FolderName : null;
                Outcome = sum.FailedCount == 0 ? $"{Words.N(sum.SucceededCount, "file")} done" : $"{sum.SucceededCount} of {Words.N(files.Count, "file")} done, {sum.FailedCount} not";
                Problems = [.. sum.Items.Where(i => !i.Succeeded).Select(i => $"{Path.GetFileName(i.InputPath)}: {i.Note}"), .. sum.Items.Where(i => i.Succeeded && i.Note.Contains(',')).Select(i => $"{Path.GetFileName(i.InputPath)}: done{i.Note[i.Note.IndexOf(',')..]}")];
                Problems.AddRange(sum.Items.SelectMany(i => i.Missing.Select(m => $"{Path.GetFileName(i.InputPath)}: {m}")));
                if (_shell.Background is { } job) job.Outcome = Outcome;
                return true;
            }
            catch (OperationCanceledException) { if (IsLoaded) _statusText.Text = "Stopped"; }
            catch (Exception ex) { AppLogger.Error("Batch", "Many files at once failed", ex); MessageBox.Show(IsLoaded ? this : Application.Current.MainWindow, ex.Plain(), "Many Files at Once", MessageBoxButton.OK, MessageBoxImage.Error); }
            return false;
        }
    }
}
