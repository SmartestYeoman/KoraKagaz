using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using DataGrid = System.Windows.Controls.DataGrid;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

/// <summary>
/// Interactive Universal Document Reconciliation Studio (PDF / Excel .xlsx / CSV).
/// Supports configurable tolerances, instant status filtering, jump-to-PDF-page, and live-formula Excel export.
/// </summary>
public sealed class ReconciliationDialog : FluentWindow
{
    private readonly List<PdfEngine> _openEngines;
    private readonly Action<PdfEngine, int>? _jumpToPage;

    private readonly ComboBox _sourceACombo;
    private readonly ComboBox _sourceBCombo;
    private readonly TextBox _amtTolBox;
    private readonly TextBox _dateTolBox;
    private readonly TextBox _fuzzyBox;
    private readonly CheckBox _chkAutoOcr;
    private readonly Button _runBtn;
    private readonly TextBlock _kpiText;
    private readonly TextBox _filterSearchBox;
    private readonly DataGrid _grid;
    private readonly TextBlock _statusText;
    private readonly Button _jumpBtn;
    private readonly Button _exportBtn;

    private readonly Dictionary<string, PdfEngine> _engineByLabel = new(StringComparer.Ordinal);
    private ReconciliationResult? _lastResult;
    private PdfEngine? _lastEngineA;
    private PdfEngine? _lastEngineB;
    private string _activeFilter = "All";
    private readonly CancellationTokenSource _cts = new();
    private bool _isRunning;
    private bool _isClosed;

    public ReconciliationResult? LastResult => _lastResult;

    public ReconciliationDialog(PdfEngine? activeEngine = null, IReadOnlyList<PdfEngine>? otherOpenEngines = null, Action<PdfEngine, int>? jumpToPage = null)
    {
        _jumpToPage = jumpToPage;
        _openEngines = [];
        if (activeEngine is not null) _openEngines.Add(activeEngine);
        if (otherOpenEngines is not null)
        {
            foreach (PdfEngine e in otherOpenEngines)
                if (!_openEngines.Any(x => ReferenceEquals(x, e))) _openEngines.Add(e);
        }

        Grid body = DialogChrome.CreateShell(this, "Universal Document Reconciliation Studio (PDF / Excel / CSV)", 1020, 660, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Sources
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Tolerances + Run
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // KPI + Filters
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // DataGrid
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Footer

        // --- Row 0: Source A & Source B pickers ---
        var srcGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        srcGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        srcGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        srcGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _sourceACombo = new ComboBox { IsEditable = true, FontSize = 12, VerticalContentAlignment = VerticalAlignment.Center };
        _sourceBCombo = new ComboBox { IsEditable = true, FontSize = 12, VerticalContentAlignment = VerticalAlignment.Center };
        PopulateOpenTabs(_sourceACombo);
        PopulateOpenTabs(_sourceBCombo);
        if (_openEngines.Count >= 1) _sourceACombo.SelectedIndex = 0;
        if (_openEngines.Count >= 2) _sourceBCombo.SelectedIndex = 1;

        Grid BuildSourcePanel(string caption, ComboBox combo)
        {
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lbl = DialogChrome.SectionLabel(caption);
            lbl.Margin = new Thickness(0, 0, 0, 4);
            Grid.SetRow(lbl, 0); Grid.SetColumnSpan(lbl, 2);
            g.Children.Add(lbl);

            Grid.SetRow(combo, 1); Grid.SetColumn(combo, 0);
            g.Children.Add(combo);

            var browseBtn = new Button { Content = "Browse...", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(6, 0, 0, 0), FontSize = 12 };
            browseBtn.Click += (_, _) => BrowseSourceInto(combo);
            Grid.SetRow(browseBtn, 1); Grid.SetColumn(browseBtn, 1);
            g.Children.Add(browseBtn);
            return g;
        }

        Grid leftSrc = BuildSourcePanel("Source A (Base Document — PDF / Excel / CSV):", _sourceACombo);
        Grid.SetColumn(leftSrc, 0);
        srcGrid.Children.Add(leftSrc);

        var swapBtn = new Button
        {
            Content = "⇄",
            ToolTip = "Swap Source A and Source B",
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(10, 20, 10, 0),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        swapBtn.Click += (_, _) =>
        {
            string tmpTxt = _sourceACombo.Text;
            _sourceACombo.Text = _sourceBCombo.Text;
            _sourceBCombo.Text = tmpTxt;
        };
        Grid.SetColumn(swapBtn, 1);
        srcGrid.Children.Add(swapBtn);

        Grid rightSrc = BuildSourcePanel("Source B (Counterparty / Ledger — PDF / Excel / CSV):", _sourceBCombo);
        Grid.SetColumn(rightSrc, 2);
        srcGrid.Children.Add(rightSrc);

        Grid.SetRow(srcGrid, 0);
        body.Children.Add(srcGrid);

        // --- Row 1: Matching Tolerances & Run Button ---
        var optBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10), LastChildFill = false };
        var optLeft = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        optLeft.Children.Add(new TextBlock { Text = "Amount Tol:", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 6, 0) });
        _amtTolBox = new TextBox { Text = "1.00", Width = 64, FontSize = 12, Margin = new Thickness(0, 0, 14, 0) };
        optLeft.Children.Add(_amtTolBox);

        optLeft.Children.Add(new TextBlock { Text = "Date Drift (days):", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 6, 0) });
        _dateTolBox = new TextBox { Text = "3", Width = 46, FontSize = 12, Margin = new Thickness(0, 0, 14, 0) };
        optLeft.Children.Add(_dateTolBox);

        optLeft.Children.Add(new TextBlock { Text = "Fuzzy Text %:", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 6, 0) });
        _fuzzyBox = new TextBox { Text = "60", Width = 48, FontSize = 12, Margin = new Thickness(0, 0, 14, 0) };
        optLeft.Children.Add(_fuzzyBox);

        _chkAutoOcr = new CheckBox { Content = "Auto-OCR scanned PDFs", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        optLeft.Children.Add(_chkAutoOcr);
        DockPanel.SetDock(optLeft, Dock.Left);

        _runBtn = new Button
        {
            Content = "Run Reconciliation",
            IsDefault = true,
            Padding = new Thickness(16, 6, 16, 6),
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5
        };
        _runBtn.Click += async (_, _) => await RunReconciliationAsync();
        DockPanel.SetDock(_runBtn, Dock.Right);

        optBar.Children.Add(optLeft);
        optBar.Children.Add(_runBtn);
        Grid.SetRow(optBar, 1);
        body.Children.Add(optBar);

        // --- Row 2: KPI Summary Banner + Status Filter Chips ---
        var midPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var kpiBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 8)
        };
        kpiBorder.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        kpiBorder.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        _kpiText = new TextBlock
        {
            Text = "Select Source A and Source B (PDF, Excel .xlsx, or CSV), then click 'Run Reconciliation'.",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        kpiBorder.Child = _kpiText;
        midPanel.Children.Add(kpiBorder);

        var filterDock = new DockPanel { LastChildFill = true };
        var chipPanel = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (string filterName in new[] { "All", "Exceptions", "Mismatches", "Only in A", "Only in B", "Matched" })
        {
            string captured = filterName;
            var btn = new Button { Content = filterName, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0), FontSize = 11.5 };
            btn.Click += (_, _) => { _activeFilter = captured; ApplyGridFilter(); };
            chipPanel.Children.Add(btn);
        }
        DockPanel.SetDock(chipPanel, Dock.Left);

        _filterSearchBox = new TextBox { Width = 220, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, ToolTip = "Filter rows by key, description, or amount" };
        _filterSearchBox.TextChanged += (_, _) => ApplyGridFilter();
        DockPanel.SetDock(_filterSearchBox, Dock.Right);

        filterDock.Children.Add(chipPanel);
        filterDock.Children.Add(_filterSearchBox);
        midPanel.Children.Add(filterDock);
        Grid.SetRow(midPanel, 2);
        body.Children.Add(midPanel);

        // --- Row 3: Tabular Side-by-Side Reconciliation DataGrid ---
        _grid = new DataGrid
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.All,
            SelectionMode = DataGridSelectionMode.Single,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 10)
        };
        _grid.Columns.Add(new DataGridTextColumn { Header = "Status", Binding = new Binding(nameof(ReconcileMatchRow.StatusLabel)), Width = 118 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Conf.", Binding = new Binding(nameof(ReconcileMatchRow.ConfidenceText)), Width = 54 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Key / Ref", Binding = new Binding(nameof(ReconcileMatchRow.MatchedKey)), Width = 118 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Date A", Binding = new Binding(nameof(ReconcileMatchRow.DateAText)), Width = 86 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Particulars A", Binding = new Binding(nameof(ReconcileMatchRow.DescA)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Amount A", Binding = new Binding(nameof(ReconcileMatchRow.AmountAText)), Width = 92 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Date B", Binding = new Binding(nameof(ReconcileMatchRow.DateBText)), Width = 86 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Particulars B", Binding = new Binding(nameof(ReconcileMatchRow.DescB)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Amount B", Binding = new Binding(nameof(ReconcileMatchRow.AmountBText)), Width = 92 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Variance", Binding = new Binding(nameof(ReconcileMatchRow.VarianceText)), Width = 88 });
        _grid.SelectionChanged += (_, _) => UpdateJumpButtonState();
        Grid.SetRow(_grid, 3);
        body.Children.Add(_grid);

        // --- Row 4: Footer Actions ---
        var footer = new DockPanel { LastChildFill = true };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        _jumpBtn = new Button { Content = "Jump to PDF Page", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };
        _jumpBtn.Click += (_, _) => JumpSelectedRowToPdf();
        _exportBtn = new Button { Content = "Export Excel (.xlsx)...", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), FontWeight = FontWeights.SemiBold, IsEnabled = false };
        _exportBtn.Click += (_, _) => ExportExcelReport();
        var closeBtn = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        rightBtns.Children.Add(_jumpBtn);
        rightBtns.Children.Add(_exportBtn);
        rightBtns.Children.Add(closeBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);

        _statusText = new TextBlock { Text = "Ready", FontSize = 11.5, Opacity = 0.78, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0) };
        footer.Children.Add(rightBtns);
        footer.Children.Add(_statusText);
        Grid.SetRow(footer, 4);
        body.Children.Add(footer);

        Closed += (_, _) => { _isClosed = true; try { _cts.Cancel(); _cts.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ } };
    }

    private void PopulateOpenTabs(ComboBox combo)
    {
        for (int i = 0; i < _openEngines.Count; i++)
        {
            PdfEngine eng = _openEngines[i];
            string label = $"[Open Tab] {eng.FileName}";
            if (_engineByLabel.ContainsKey(label))
                label = $"[Open Tab #{i + 1}] {eng.FileName}";
            _engineByLabel[label] = eng;
            combo.Items.Add(label);
        }
    }

    private void BrowseSourceInto(ComboBox combo)
    {
        var ofd = new OpenFileDialog
        {
            Filter = "Reconcilable Files (*.pdf;*.xlsx;*.csv;*.tsv)|*.pdf;*.xlsx;*.csv;*.tsv;*.txt|PDF Document (*.pdf)|*.pdf|Excel Workbook (*.xlsx)|*.xlsx|CSV / TSV (*.csv;*.tsv)|*.csv;*.tsv"
        };
        if (ofd.ShowDialog(this) == true)
            combo.Text = ofd.FileName;
    }

    private async Task RunReconciliationAsync()
    {
        if (_isRunning || _isClosed) return;
        string srcA = _sourceACombo.Text.Trim();
        string srcB = _sourceBCombo.Text.Trim();
        if (string.IsNullOrWhiteSpace(srcA) || string.IsNullOrWhiteSpace(srcB))
        {
            MessageBox.Show(this, "Choose both Source A and Source B before running reconciliation.", "Document Reconciliation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        decimal amtTol = decimal.TryParse(_amtTolBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal at) && at >= 0m ? at : 1.00m;
        int dateTol = int.TryParse(_dateTolBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int dt) && dt >= 0 ? Math.Min(dt, 365) : 3;
        double minSim = double.TryParse(_fuzzyBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fs) ? Math.Clamp(fs / 100.0, 0.25, 1.0) : 0.60;
        var opts = new ReconcileOptions(AmountTolerance: amtTol, DateToleranceDays: dateTol, MinTextSimilarity: minSim, UseOcrForScanned: _chkAutoOcr.IsChecked == true);

        _isRunning = true;
        _runBtn.IsEnabled = false;
        _exportBtn.IsEnabled = false;
        _statusText.Text = "Extracting records from Source A & Source B...";

        try
        {
            var prog = new Progress<string>(msg => { if (!_isClosed) _statusText.Text = msg; });

            _lastEngineA = _engineByLabel.TryGetValue(srcA, out PdfEngine? engA) ? engA : null;
            _lastEngineB = _engineByLabel.TryGetValue(srcB, out PdfEngine? engB) ? engB : null;

            string labelA = _lastEngineA is not null ? _lastEngineA.FileName : Path.GetFileName(srcA);
            string labelB = _lastEngineB is not null ? _lastEngineB.FileName : Path.GetFileName(srcB);

            List<ReconcileRecord> recA = _lastEngineA is not null
                ? await ReconciliationService.ExtractRecordsFromPdfEngineAsync(_lastEngineA, opts.UseOcrForScanned, prog, _cts.Token)
                : await ReconciliationService.ExtractRecordsFromFileAsync(srcA, null, opts.UseOcrForScanned, prog, _cts.Token);

            List<ReconcileRecord> recB = _lastEngineB is not null
                ? await ReconciliationService.ExtractRecordsFromPdfEngineAsync(_lastEngineB, opts.UseOcrForScanned, prog, _cts.Token)
                : await ReconciliationService.ExtractRecordsFromFileAsync(srcB, null, opts.UseOcrForScanned, prog, _cts.Token);

            if (_isClosed) return;
            _statusText.Text = $"Matching {recA.Count} records vs {recB.Count} records...";
            _lastResult = await Task.Run(() => ReconciliationService.Reconcile(labelA, recA, labelB, recB, opts), _cts.Token);
            if (_isClosed) return;

            _kpiText.Text = _lastResult.Summary;
            _statusText.Text = $"Completed in {_lastResult.ElapsedMs}ms — {_lastResult.RecordsA.Count} in A, {_lastResult.RecordsB.Count} in B.";
            _exportBtn.IsEnabled = _lastResult.Rows.Count > 0;
            ApplyGridFilter();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("Reconcile", "Document reconciliation failed", ex);
            if (!_isClosed)
            {
                _statusText.Text = $"Error: {ex.Message}";
                MessageBox.Show(this, $"Reconciliation failed: {ex.Message}", "Document Reconciliation", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            _isRunning = false;
            if (!_isClosed) _runBtn.IsEnabled = true;
        }
    }

    internal void LoadPreviewResultForAudit(ReconciliationResult res)
    {
        _lastResult = res;
        _kpiText.Text = res.Summary;
        _statusText.Text = $"Completed in {res.ElapsedMs}ms — {res.RecordsA.Count} in A, {res.RecordsB.Count} in B.";
        _exportBtn.IsEnabled = res.Rows.Count > 0;
        ApplyGridFilter();
    }

    internal void ApplyGridFilter()
    {
        if (_lastResult is null)
        {
            _grid.ItemsSource = null;
            return;
        }
        string q = _filterSearchBox.Text.Trim();
        IEnumerable<ReconcileMatchRow> filtered = _lastResult.Rows;
        filtered = _activeFilter switch
        {
            "Exceptions" => filtered.Where(r => r.IsException),
            "Mismatches" => filtered.Where(r => r.Status == ReconcileMatchStatus.ValueMismatch),
            "Only in A" => filtered.Where(r => r.Status == ReconcileMatchStatus.OnlyInA),
            "Only in B" => filtered.Where(r => r.Status == ReconcileMatchStatus.OnlyInB),
            "Matched" => filtered.Where(r => !r.IsException),
            _ => filtered
        };
        if (q.Length > 0)
        {
            filtered = filtered.Where(r =>
                r.MatchedKey.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.DescA.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.DescB.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.AmountAText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.AmountBText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Reason.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        _grid.ItemsSource = filtered.ToList();
        UpdateJumpButtonState();
    }

    private void UpdateJumpButtonState()
    {
        if (_grid.SelectedItem is not ReconcileMatchRow row || _jumpToPage is null)
        {
            _jumpBtn.IsEnabled = false;
            return;
        }
        bool canA = _lastEngineA is not null && row.ItemA?.PdfPageIndex is int;
        bool canB = _lastEngineB is not null && row.ItemB?.PdfPageIndex is int;
        _jumpBtn.IsEnabled = canA || canB;
    }

    private void JumpSelectedRowToPdf()
    {
        if (_grid.SelectedItem is not ReconcileMatchRow row || _jumpToPage is null) return;
        if (_lastEngineA is not null && row.ItemA?.PdfPageIndex is int pgA)
            _jumpToPage(_lastEngineA, pgA);
        else if (_lastEngineB is not null && row.ItemB?.PdfPageIndex is int pgB)
            _jumpToPage(_lastEngineB, pgB);
    }

    private void ExportExcelReport()
    {
        if (_lastResult is null) return;
        var sfd = new SaveFileDialog
        {
            Filter = "Excel Workbook (*.xlsx)|*.xlsx",
            FileName = "Reconciliation_Report.xlsx",
            DefaultExt = ".xlsx"
        };
        if (sfd.ShowDialog(this) != true) return;
        try
        {
            ReconciliationService.ExportToExcel(_lastResult, sfd.FileName);
            if (MessageBox.Show(this, $"Exported reconciliation workbook:\n{sfd.FileName}\n\nOpen the Excel report now?", "Export Complete", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(sfd.FileName) { UseShellExecute = true }); }
                catch (Exception ex) { AppLogger.Warn("Reconcile", "Could not launch exported Excel report", ex.Message); }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Reconcile", "Export Excel reconciliation failed", ex);
            MessageBox.Show(this, $"Export failed: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
