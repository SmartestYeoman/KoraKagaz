using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using DataGrid = System.Windows.Controls.DataGrid;
using DataGridCellInfo = System.Windows.Controls.DataGridCellInfo;
using Image = System.Windows.Controls.Image;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using Path = System.IO.Path;
using TextBlock = System.Windows.Controls.TextBlock;

namespace KoraKagaz;

/// <summary>
/// Autonomous Table Snip Studio (D5+): interactive visual column-splitter canvas over the cropped PDF region,
/// live re-extraction controls (Auto / Borderless / Vector Grid / Force OCR / Row Tolerance / Merge Wrapped),
/// full grid autonomy (add/delete/merge/split/reorder rows &amp; columns, promote header, undo/redo),
/// and 1-click Copy for Word (CF_HTML), Copy for Excel (TSV), or Save as .docx / .xlsx / .csv.
/// </summary>
public sealed class TableSnipPreviewDialog : FluentWindow
{
    private readonly TableSnipResult _initialSnip;
    private TableSnipResult _currentSnip;
    private readonly PdfEngine? _engine;
    private readonly int _pageIndex;
    private readonly PdfRect _pdfRect;
    private readonly bool _hasVisualSource;

    private readonly DataGrid _grid;
    private readonly CheckBox _chkHeader;
    private readonly CheckBox _chkAlignNumeric;
    private readonly TextBlock _statusText;
    private readonly TextBlock _metaPillText;

    // Live extraction controls (present when _hasVisualSource)
    private ComboBox? _modeCombo;
    private CheckBox? _chkMergeWrapped;
    private Slider? _rowTolSlider;
    private TextBlock? _rowTolLabel;
    private Image? _cropImage;
    private Canvas? _splitterCanvas;
    private Border? _rulerStrip;

    // Visual split state (interior X coordinates in visual PDF points)
    private List<double> _customSplitsVisualX = [];
    private double _visRegL;
    private double _visRegR;
    private int _draggingSplitIdx = -1;
    private bool _suppressReextract;
    private CancellationTokenSource? _reextractCts;

    // Grid state & Undo/Redo history
    private readonly Stack<GridSnapshot> _undoStack = new();
    private readonly Stack<GridSnapshot> _redoStack = new();
    private List<string> _colHeaders = [];
    private Button? _btnUndo;
    private Button? _btnRedo;

    private sealed record GridSnapshot(List<string[]> Rows, List<string> ColHeaders, bool HasHeader, bool[] NumericCols, List<double> CustomSplits);

    public string? LastActionToast { get; private set; }
    public TableSnipResult? EditedResult { get; private set; }

    public TableSnipPreviewDialog(TableSnipResult snip, int pageNumber)
        : this(snip, pageNumber, null, -1, default)
    {
    }

    public TableSnipPreviewDialog(TableSnipResult snip, int pageNumber, PdfEngine? engine, int pageIndex, PdfRect pdfRect)
    {
        _initialSnip = snip;
        _currentSnip = snip;
        _engine = engine;
        _pageIndex = pageIndex;
        _pdfRect = pdfRect;
        _hasVisualSource = engine is not null && pageIndex >= 0 && pageIndex < engine.PageCount;

        _visRegL = snip.VisualRegionLeft;
        _visRegR = snip.VisualRegionRight > snip.VisualRegionLeft ? snip.VisualRegionRight : snip.VisualRegionLeft + 100.0;
        if (snip.DetectedColumnSplitsX is { Length: > 0 })
            _customSplitsVisualX = [.. snip.DetectedColumnSplitsX];

        double winW = _hasVisualSource ? 1020 : 820;
        double winH = _hasVisualSource ? 740 : 580;
        Grid body = DialogChrome.CreateShell(this, $"Table Snip Studio — Page {pageNumber}", winW, winH, resizable: true);

        if (_hasVisualSource)
        {
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(235), MinHeight = 140, MaxHeight = 420 }); // Visual splitter pane
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });                                      // GridSplitter
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 200 }); // Editable grid pane
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                                       // Sticky action bar
        }
        else
        {
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                                       // Options strip
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 220 }); // Editable grid pane
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                                       // Sticky action bar
        }

        _metaPillText = new TextBlock
        {
            Text = FormatMetaText(snip),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _metaPillText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazAccentBrush");
        var metaPill = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 3, 10, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _metaPillText
        };
        metaPill.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBgBrush");
        metaPill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentSoftBorderBrush");

        _chkHeader = new CheckBox
        {
            Content = "Header row",
            IsChecked = snip.HasHeaderRow,
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11.5,
            ToolTip = "Style row 1 as bold shaded header in Word & Excel"
        };
        _chkAlignNumeric = new CheckBox
        {
            Content = "Right-align numbers",
            IsChecked = true,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11.5,
            ToolTip = "Right-align numeric columns when pasting/exporting to Word"
        };

        if (_hasVisualSource)
        {
            Border visualCard = BuildVisualSplitterCard(pageNumber, metaPill);
            Grid.SetRow(visualCard, 0);
            body.Children.Add(visualCard);

            var splitter = new GridSplitter
            {
                Height = 6,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent,
                Cursor = Cursors.SizeNS,
                ToolTip = "Drag to resize Visual Preview vs. Table Grid"
            };
            Grid.SetRow(splitter, 1);
            body.Children.Add(splitter);
        }
        else
        {
            var optWrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            optWrap.Children.Add(_chkHeader);
            optWrap.Children.Add(_chkAlignNumeric);
            Border topCard = DialogChrome.SectionCard(
                $"Extracted Table (Page {pageNumber})",
                "Edit cells, rows, and columns freely below, then copy or export to Word, Excel, or CSV.",
                optWrap,
                headerRight: metaPill);
            Grid.SetRow(topCard, 0);
            body.Children.Add(topCard);
        }

        // Editable Grid + Full Autonomy Toolbar Card
        var gridHost = new Grid();
        gridHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        gridHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Border autonomyBar = BuildGridAutonomyToolbar();
        Grid.SetRow(autonomyBar, 0);
        gridHost.Children.Add(autonomyBar);

        _grid = new DataGrid
        {
            AutoGenerateColumns = true,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            CanUserSortColumns = false,
            IsReadOnly = false,
            SelectionMode = DataGridSelectionMode.Extended,
            SelectionUnit = DataGridSelectionUnit.Cell,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.All,
            FontSize = 12,
            RowHeight = double.NaN,
            MinRowHeight = 26,
            Margin = new Thickness(0, 6, 0, 0)
        };
        _grid.AutoGeneratingColumn += (_, e) =>
        {
            if (e.Column is DataGridTextColumn textCol)
            {
                var elemStyle = new Style(typeof(TextBlock));
                elemStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
                elemStyle.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(6, 4, 6, 4)));
                elemStyle.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
                textCol.ElementStyle = elemStyle;

                var editStyle = new Style(typeof(System.Windows.Controls.TextBox));
                editStyle.Setters.Add(new Setter(System.Windows.Controls.TextBox.TextWrappingProperty, TextWrapping.Wrap));
                editStyle.Setters.Add(new Setter(System.Windows.Controls.TextBox.AcceptsReturnProperty, true));
                editStyle.Setters.Add(new Setter(System.Windows.Controls.TextBox.PaddingProperty, new Thickness(4, 2, 4, 2)));
                textCol.EditingElementStyle = editStyle;
            }
        };
        Grid.SetRow(_grid, 1);
        gridHost.Children.Add(_grid);

        Border gridCard = DialogChrome.SectionCard(
            "Editable Table Grid",
            "Double-click any cell to edit • Use the toolbar above to add, delete, merge, split, or reorder rows & columns",
            gridHost,
            margin: new Thickness(0, 0, 0, 2));
        Grid.SetRow(gridCard, _hasVisualSource ? 2 : 1);
        body.Children.Add(gridCard);

        // Sticky Action Bar
        _statusText = new TextBlock
        {
            Text = "Ready — drag red dividers above or edit cells directly",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");

        var closeBtn = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(10, 6, 10, 6) };
        var saveCsvBtn = new Button { Content = "Save .csv", Padding = new Thickness(10, 6, 10, 6), ToolTip = "Export UTF-8 CSV file" };
        var saveXlsxBtn = new Button { Content = "Save .xlsx", Padding = new Thickness(10, 6, 10, 6), ToolTip = "Export formatted Excel workbook with typed numbers" };
        var saveDocxBtn = new Button { Content = "Save .docx", Padding = new Thickness(10, 6, 10, 6), ToolTip = "Export formatted Word table" };
        var copyExcelBtn = new Button { Content = "Copy Excel (TSV)", Padding = new Thickness(11, 6, 11, 6), ToolTip = "Copy plain tab-separated cells for Excel" };
        var copyWordBtn = new Button { Content = "Copy Word Table", Padding = new Thickness(13, 6, 13, 6), FontWeight = FontWeights.SemiBold, IsDefault = true, ToolTip = "Copy styled HTML + TSV table for Word & Excel" };

        saveCsvBtn.Click += (_, _) => SaveAsCsv();
        saveXlsxBtn.Click += (_, _) => SaveAsExcelXlsx();
        saveDocxBtn.Click += (_, _) => SaveAsWordDocx();
        copyExcelBtn.Click += (_, _) => CopyForExcel();
        copyWordBtn.Click += (_, _) => CopyForWord();

        Border actionBar = DialogChrome.CreateActionBar([_statusText], [closeBtn, saveCsvBtn, saveXlsxBtn, saveDocxBtn, copyExcelBtn, copyWordBtn]);
        Grid.SetRow(actionBar, _hasVisualSource ? 3 : 2);
        body.Children.Add(actionBar);

        LoadSnipIntoGrid(snip, resetHeaders: true);

        // Keyboard shortcuts for Undo / Redo inside the Studio
        PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
            {
                Undo();
                e.Handled = true;
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Y && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
            {
                Redo();
                e.Handled = true;
            }
        };

        Closed += (_, _) =>
        {
            try { EditedResult = BuildEditedResult(); } catch { }
            _reextractCts?.Cancel();
            _reextractCts?.Dispose();
        };
    }

    private Border BuildVisualSplitterCard(int pageNumber, Border metaPill)
    {
        var container = new Grid();
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Row 0: Live Re-Extract Controls
        var ctrlBar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) };

        var modeLbl = new TextBlock { Text = "Mode:", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        _modeCombo = new ComboBox
        {
            Width = 136,
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 10, 0),
            SelectedIndex = 0
        };
        _modeCombo.Items.Add("Auto Detect");
        _modeCombo.Items.Add("Borderless");
        _modeCombo.Items.Add("Vector Grid");
        _modeCombo.Items.Add("Force OCR (220)");
        _modeCombo.Items.Add("Force OCR (300)");
        _modeCombo.SelectionChanged += (_, _) => { if (!_suppressReextract) _ = ReextractAsync(useCustomSplits: false); };

        _chkMergeWrapped = new CheckBox
        {
            Content = "Merge wrapped lines",
            IsChecked = true,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        _chkMergeWrapped.Click += (_, _) => { if (!_suppressReextract) _ = ReextractAsync(useCustomSplits: _customSplitsVisualX.Count > 0); };

        _rowTolLabel = new TextBlock { Text = "Row tol: 1.0x", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        _rowTolSlider = new Slider
        {
            Minimum = 0.6,
            Maximum = 1.8,
            Value = 1.0,
            TickFrequency = 0.1,
            IsSnapToTickEnabled = true,
            Width = 82,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            ToolTip = "Adjust vertical line grouping tolerance (lower = separate tight rows, higher = merge skewed rows)"
        };
        _rowTolSlider.ValueChanged += (_, _) =>
        {
            if (_rowTolLabel is not null) _rowTolLabel.Text = $"Row tol: {_rowTolSlider.Value:0.0}x";
        };
        _rowTolSlider.PreviewMouseUp += (_, _) => { if (!_suppressReextract) _ = ReextractAsync(useCustomSplits: _customSplitsVisualX.Count > 0); };

        var btnAddSplit = MakeToolBtn("+ Add Split", "Insert a new vertical column divider in the widest column", () => AddSplitAtWidestGap());
        var btnAutoSplits = MakeToolBtn("Auto Splits", "Reset dividers to automatic column detection", () =>
        {
            _customSplitsVisualX.Clear();
            _ = ReextractAsync(useCustomSplits: false);
        });

        ctrlBar.Children.Add(modeLbl);
        ctrlBar.Children.Add(_modeCombo);
        ctrlBar.Children.Add(_chkMergeWrapped);
        ctrlBar.Children.Add(_rowTolLabel);
        ctrlBar.Children.Add(_rowTolSlider);
        ctrlBar.Children.Add(btnAddSplit);
        ctrlBar.Children.Add(btnAutoSplits);
        ctrlBar.Children.Add(_chkHeader);
        ctrlBar.Children.Add(_chkAlignNumeric);

        Grid.SetRow(ctrlBar, 0);
        container.Children.Add(ctrlBar);

        // Row 1: Cropped PDF Preview + Interactive Ruler + Draggable Crimson Column Dividers
        BitmapSource? cropBmp = TryRenderCroppedRegionBitmap();

        var visualHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        visualHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) }); // Clickable ruler strip
        visualHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _rulerStrip = new Border
        {
            Height = 18,
            Cursor = Cursors.Cross,
            BorderThickness = new Thickness(1, 1, 1, 0),
            ToolTip = "Click anywhere on this ruler to add a vertical column split • Drag red lines to move • Right-click line to remove"
        };
        _rulerStrip.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceAltBrush");
        _rulerStrip.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        _rulerStrip.Child = new TextBlock
        {
            Text = "Click ruler to add column split  •  Drag red lines to adjust  •  Right-click line to remove",
            FontSize = 10,
            Opacity = 0.72,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        _rulerStrip.MouseLeftButtonDown += RulerStrip_MouseLeftButtonDown;
        Grid.SetRow(_rulerStrip, 0);
        visualHost.Children.Add(_rulerStrip);

        var imgOverlayGrid = new Grid();
        _cropImage = new Image
        {
            Source = cropBmp,
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(_cropImage, BitmapScalingMode.HighQuality);
        _cropImage.SizeChanged += (_, _) => RedrawSplitterOverlay();
        imgOverlayGrid.Children.Add(_cropImage);

        _splitterCanvas = new Canvas
        {
            Background = Brushes.Transparent,
            ClipToBounds = false
        };
        _splitterCanvas.MouseMove += SplitterCanvas_MouseMove;
        _splitterCanvas.MouseLeftButtonUp += SplitterCanvas_MouseLeftButtonUp;
        imgOverlayGrid.Children.Add(_splitterCanvas);

        Grid.SetRow(imgOverlayGrid, 1);
        visualHost.Children.Add(imgOverlayGrid);

        var previewBorder = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4),
            Child = visualHost
        };
        previewBorder.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        previewBorder.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");

        Grid.SetRow(previewBorder, 1);
        container.Children.Add(previewBorder);

        return DialogChrome.SectionCard(
            $"Visual Column Splitter (Page {pageNumber})",
            "Drag red dividers to fix column boundaries live, or switch extraction mode if a scanned/rotated table needs OCR.",
            container,
            headerRight: metaPill,
            margin: new Thickness(0, 0, 0, 2));
    }

    private Border BuildGridAutonomyToolbar()
    {
        var bar = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };

        bar.Children.Add(MakeToolBtn("+ Row", "Insert blank row below selection", AddRow));
        bar.Children.Add(MakeToolBtn("Del Row(s)", "Delete selected row(s)", DeleteSelectedRows));
        bar.Children.Add(MakeToolBtn("Merge Rows", "Merge 2+ selected rows into one (joins wrapped lines)", MergeSelectedRows));
        bar.Children.Add(MakeToolBtn("Split Lines", "Expand multi-line cells (with line breaks) in selected row(s) into separate rows", SplitMultiLineRows));
        bar.Children.Add(MakeToolBtn("Promote Header", "Move selected row to top as Header Row", PromoteSelectedRowToHeader));
        bar.Children.Add(MakeToolBtn("Row ↑", "Move selected row up", () => MoveSelectedRow(-1)));
        bar.Children.Add(MakeToolBtn("Row ↓", "Move selected row down", () => MoveSelectedRow(1)));
        bar.Children.Add(MakeToolBtn("Clean Empty", "Remove completely blank rows & trim cell whitespace", CleanEmptyRowsAndTrim));

        bar.Children.Add(MakeSeparator());

        bar.Children.Add(MakeToolBtn("+ Col", "Insert blank column after active column", AddColumn));
        bar.Children.Add(MakeToolBtn("Del Col", "Delete active column", DeleteActiveColumn));
        bar.Children.Add(MakeToolBtn("Merge ←", "Merge active column into left neighbor", () => MergeActiveColumn(-1)));
        bar.Children.Add(MakeToolBtn("Merge →", "Merge active column into right neighbor", () => MergeActiveColumn(1)));
        bar.Children.Add(MakeToolBtn("Split Col", "Split active column on delimiter (space / tab / comma / pipe)", SplitActiveColumn));
        bar.Children.Add(MakeToolBtn("Col ←", "Move active column left", () => MoveActiveColumn(-1)));
        bar.Children.Add(MakeToolBtn("Col →", "Move active column right", () => MoveActiveColumn(1)));

        bar.Children.Add(MakeSeparator());

        _btnUndo = MakeToolBtn("Undo", "Undo last grid/split change (Ctrl+Z)", Undo);
        _btnRedo = MakeToolBtn("Redo", "Redo change (Ctrl+Y)", Redo);
        var btnReset = MakeToolBtn("Reset", "Restore original auto-extracted table", ResetToInitial);
        bar.Children.Add(_btnUndo);
        bar.Children.Add(_btnRedo);
        bar.Children.Add(btnReset);

        UpdateUndoRedoButtons();

        var wrapBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 4, 6, 4),
            Child = bar
        };
        wrapBorder.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceAltBrush");
        wrapBorder.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        return wrapBorder;
    }

    private static Button MakeToolBtn(string label, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            ToolTip = tooltip,
            FontSize = 11,
            Padding = new Thickness(7, 3, 7, 3),
            Margin = new Thickness(0, 1, 4, 1),
            MinHeight = 24
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Border MakeSeparator() => new()
    {
        Width = 1,
        Height = 16,
        Margin = new Thickness(3, 2, 7, 2),
        Opacity = 0.35,
        Background = Brushes.Gray
    };

    // =======================================================================
    // Visual Crop Rendering & Interactive Draggable Column Splitters
    // =======================================================================

    private BitmapSource? TryRenderCroppedRegionBitmap()
    {
        if (_engine is null || _pageIndex < 0 || _pageIndex >= _engine.PageCount) return null;
        try
        {
            PdfPageSize sz = _engine.PageSizes[_pageIndex];
            const double dpi = 150.0;
            int pxW = Math.Clamp((int)Math.Round(sz.WidthPt * dpi / 72.0), 100, 3200);
            int pxH = Math.Clamp((int)Math.Round(sz.HeightPt * dpi / 72.0), 100, 3200);
            BitmapSource full = _engine.RenderPage(_pageIndex, pxW, pxH, rotationSteps: 0, dpi: dpi);
            PageCoordMap map = _engine.GetPageCoordMap(_pageIndex, pxW, pxH, 0);
            if (!map.IsValid) return full;

            Rect cropDip = map.PdfRectToDip(_pdfRect);
            int cx = Math.Clamp((int)Math.Floor(cropDip.X) - 2, 0, pxW - 2);
            int cy = Math.Clamp((int)Math.Floor(cropDip.Y) - 2, 0, pxH - 2);
            int cw = Math.Clamp((int)Math.Ceiling(cropDip.Width) + 4, 2, pxW - cx);
            int ch = Math.Clamp((int)Math.Ceiling(cropDip.Height) + 4, 2, pxH - cy);

            var cropped = new CroppedBitmap(full, new Int32Rect(cx, cy, cw, ch));
            cropped.Freeze();
            return cropped;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Convert", "Snip studio crop render failed", ex.Message);
            return null;
        }
    }

    private void RedrawSplitterOverlay()
    {
        if (_splitterCanvas is null || _cropImage is null) return;
        _splitterCanvas.Children.Clear();
        double imgW = _cropImage.ActualWidth;
        double imgH = _cropImage.ActualHeight;
        if (imgW < 10 || imgH < 10) return;

        if (_rulerStrip is not null) _rulerStrip.Width = imgW;
        _splitterCanvas.Width = imgW;
        _splitterCanvas.Height = imgH;

        double spanW = Math.Max(1.0, _visRegR - _visRegL);
        var lineBrush = new SolidColorBrush(Color.FromRgb(220, 38, 38)); // Crisp crimson
        var hitBrush = Brushes.Transparent;

        for (int i = 0; i < _customSplitsVisualX.Count; i++)
        {
            double xVis = _customSplitsVisualX[i];
            double norm = (xVis - _visRegL) / spanW;
            if (norm <= 0.01 || norm >= 0.99) continue;
            double xPx = norm * imgW;
            int splitIdx = i;

            // Visible crimson vertical line
            var line = new Line
            {
                X1 = xPx,
                X2 = xPx,
                Y1 = 0,
                Y2 = imgH,
                Stroke = lineBrush,
                StrokeThickness = 1.6,
                StrokeDashArray = [4, 2],
                IsHitTestVisible = false
            };
            _splitterCanvas.Children.Add(line);

            // Top triangular/pill drag handle
            var handle = new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(5),
                Background = lineBrush,
                BorderBrush = Brushes.White,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.SizeWE,
                ToolTip = "Drag left/right to move column divider • Right-click to remove"
            };
            Canvas.SetLeft(handle, xPx - 5);
            Canvas.SetTop(handle, -5);

            // Wide invisible hit target along full height for effortless dragging
            var hitZone = new Rectangle
            {
                Width = 12,
                Height = imgH + 6,
                Fill = hitBrush,
                Cursor = Cursors.SizeWE,
                ToolTip = "Drag to move column split • Right-click to remove"
            };
            Canvas.SetLeft(hitZone, xPx - 6);
            Canvas.SetTop(hitZone, -4);

            void OnDown(object s, MouseButtonEventArgs e)
            {
                _draggingSplitIdx = splitIdx;
                _splitterCanvas.CaptureMouse();
                e.Handled = true;
            }
            void OnRight(object s, MouseButtonEventArgs e)
            {
                if (splitIdx >= 0 && splitIdx < _customSplitsVisualX.Count)
                {
                    PushUndoSnapshot();
                    _customSplitsVisualX.RemoveAt(splitIdx);
                    RedrawSplitterOverlay();
                    _ = ReextractAsync(useCustomSplits: _customSplitsVisualX.Count > 0);
                }
                e.Handled = true;
            }

            handle.MouseLeftButtonDown += OnDown;
            handle.MouseRightButtonDown += OnRight;
            hitZone.MouseLeftButtonDown += OnDown;
            hitZone.MouseRightButtonDown += OnRight;

            _splitterCanvas.Children.Add(hitZone);
            _splitterCanvas.Children.Add(handle);
        }
    }

    private void RulerStrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_cropImage is null || _cropImage.ActualWidth < 10) return;
        double xPx = e.GetPosition(_cropImage).X;
        double norm = Math.Clamp(xPx / _cropImage.ActualWidth, 0.03, 0.97);
        double xVis = _visRegL + norm * Math.Max(1.0, _visRegR - _visRegL);

        PushUndoSnapshot();
        _customSplitsVisualX.Add(xVis);
        _customSplitsVisualX.Sort();
        RedrawSplitterOverlay();
        _ = ReextractAsync(useCustomSplits: true);
    }

    private void SplitterCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingSplitIdx < 0 || _draggingSplitIdx >= _customSplitsVisualX.Count || _cropImage is null || _cropImage.ActualWidth < 10)
            return;
        double xPx = e.GetPosition(_cropImage).X;
        double norm = Math.Clamp(xPx / _cropImage.ActualWidth, 0.02, 0.98);
        _customSplitsVisualX[_draggingSplitIdx] = _visRegL + norm * Math.Max(1.0, _visRegR - _visRegL);
        RedrawSplitterOverlay();
    }

    private void SplitterCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingSplitIdx < 0) return;
        _draggingSplitIdx = -1;
        _splitterCanvas?.ReleaseMouseCapture();
        _customSplitsVisualX.Sort();
        RedrawSplitterOverlay();
        _ = ReextractAsync(useCustomSplits: true);
    }

    private void AddSplitAtWidestGap()
    {
        double spanW = Math.Max(1.0, _visRegR - _visRegL);
        var pts = new List<double> { _visRegL };
        pts.AddRange(_customSplitsVisualX.OrderBy(x => x));
        pts.Add(_visRegR);

        double bestGap = 0;
        double bestMid = _visRegL + spanW * 0.5;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            double g = pts[i + 1] - pts[i];
            if (g > bestGap)
            {
                bestGap = g;
                bestMid = (pts[i] + pts[i + 1]) * 0.5;
            }
        }
        PushUndoSnapshot();
        _customSplitsVisualX.Add(bestMid);
        _customSplitsVisualX.Sort();
        RedrawSplitterOverlay();
        _ = ReextractAsync(useCustomSplits: true);
    }

    private async Task ReextractAsync(bool useCustomSplits)
    {
        if (_engine is null || _pageIndex < 0) return;

        _reextractCts?.Cancel();
        _reextractCts?.Dispose();
        _reextractCts = new CancellationTokenSource();
        CancellationToken ct = _reextractCts.Token;

        TableSnipExtractionMode mode = (_modeCombo?.SelectedIndex ?? 0) switch
        {
            1 => TableSnipExtractionMode.Borderless,
            2 => TableSnipExtractionMode.VectorGrid,
            3 => TableSnipExtractionMode.ForceOcr,
            4 => TableSnipExtractionMode.ForceOcr,
            _ => TableSnipExtractionMode.Auto
        };
        int ocrDpi = (_modeCombo?.SelectedIndex ?? 0) == 4 ? 300 : 220;
        bool mergeWrapped = _chkMergeWrapped?.IsChecked ?? true;
        double rowTol = _rowTolSlider?.Value ?? 1.0;
        double[]? splits = useCustomSplits && _customSplitsVisualX.Count > 0
            ? [.. _customSplitsVisualX.OrderBy(x => x)]
            : null;

        _statusText.Text = mode == TableSnipExtractionMode.ForceOcr
            ? $"Running offline OCR ({ocrDpi} DPI)..."
            : "Re-extracting table structure...";

        try
        {
            var opts = new TableSnipOptions(mode, UseOcrForScanned: true, MergeWrappedRows: mergeWrapped, RowToleranceScale: rowTol, OcrDpi: ocrDpi, CustomColumnSplitsVisualX: splits);
            TableSnipResult updated = await PdfConverterService.ExtractRegionTableAsync(_engine, _pageIndex, _pdfRect, opts, ct);
            if (ct.IsCancellationRequested) return;

            _currentSnip = updated;
            if (updated.VisualRegionRight > updated.VisualRegionLeft)
            {
                _visRegL = updated.VisualRegionLeft;
                _visRegR = updated.VisualRegionRight;
            }
            if (!useCustomSplits)
            {
                _customSplitsVisualX = updated.DetectedColumnSplitsX is { Length: > 0 }
                    ? [.. updated.DetectedColumnSplitsX]
                    : [];
            }

            _suppressReextract = true;
            _chkHeader.IsChecked = updated.HasHeaderRow;
            _suppressReextract = false;

            LoadSnipIntoGrid(updated, resetHeaders: true);
            RedrawSplitterOverlay();
            _statusText.Text = $"Updated: {updated.RowCount} rows × {updated.ColCount} cols ({updated.DetectionMode})";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warn("Convert", "Snip studio re-extract failed", ex.Message);
            _statusText.Text = $"Re-extract failed: {ex.Message}";
        }
    }

    // =======================================================================
    // Grid Data Management & Full Row/Column Autonomy
    // =======================================================================

    private void LoadSnipIntoGrid(TableSnipResult snip, bool resetHeaders)
    {
        int cols = Math.Max(1, snip.ColCount);
        if (resetHeaders || _colHeaders.Count != cols)
        {
            _colHeaders = new List<string>(cols);
            for (int c = 0; c < cols; c++) _colHeaders.Add($"Col {c + 1}");
        }

        BindRowsToGrid(snip.Rows, _colHeaders);
        _metaPillText.Text = FormatMetaText(snip);
    }

    private void BindRowsToGrid(List<string[]> rows, List<string> headers)
    {
        int cols = Math.Max(1, headers.Count);
        var dt = new DataTable();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int c = 0; c < cols; c++)
        {
            string baseName = string.IsNullOrWhiteSpace(headers[c]) ? $"Col {c + 1}" : headers[c].Trim();
            string name = baseName;
            int n = 2;
            while (!usedNames.Add(name)) name = $"{baseName} ({n++})";
            dt.Columns.Add(name, typeof(string));
        }

        foreach (string[] row in rows)
        {
            object[] vals = new object[cols];
            for (int c = 0; c < cols; c++)
                vals[c] = c < row.Length ? (row[c] ?? string.Empty) : string.Empty;
            dt.Rows.Add(vals);
        }

        _grid.ItemsSource = dt.DefaultView;
        _metaPillText.Text = $"{rows.Count} rows × {cols} cols • {_currentSnip.DetectionMode}";
    }

    private List<string[]> ReadCurrentRows()
    {
        _grid.CommitEdit(DataGridEditingUnit.Cell, true);
        _grid.CommitEdit(DataGridEditingUnit.Row, true);
        var rows = new List<string[]>();
        if (_grid.ItemsSource is DataView { Table: { } dt })
        {
            int cols = dt.Columns.Count;
            foreach (DataRow dr in dt.Rows)
            {
                string[] r = new string[cols];
                for (int c = 0; c < cols; c++)
                    r[c] = dr[c]?.ToString() ?? string.Empty;
                rows.Add(r);
            }
        }
        return rows;
    }

    private List<int> GetSelectedRowIndices()
    {
        if (_grid.ItemsSource is not DataView { Table: { } dt }) return [];
        var set = new SortedSet<int>();
        foreach (DataGridCellInfo cell in _grid.SelectedCells)
        {
            if (cell.Item is DataRowView drv)
            {
                int idx = dt.Rows.IndexOf(drv.Row);
                if (idx >= 0) set.Add(idx);
            }
        }
        if (set.Count == 0 && _grid.SelectedItem is DataRowView selDrv)
        {
            int idx = dt.Rows.IndexOf(selDrv.Row);
            if (idx >= 0) set.Add(idx);
        }
        return [.. set];
    }

    private int GetActiveColumnIndex()
    {
        if (_grid.CurrentCell.Column is not null)
            return Math.Clamp(_grid.CurrentCell.Column.DisplayIndex, 0, Math.Max(0, _colHeaders.Count - 1));
        if (_grid.SelectedCells.Count > 0 && _grid.SelectedCells[0].Column is not null)
            return Math.Clamp(_grid.SelectedCells[0].Column.DisplayIndex, 0, Math.Max(0, _colHeaders.Count - 1));
        return Math.Max(0, _colHeaders.Count - 1);
    }

    private void PushUndoSnapshot()
    {
        var rows = ReadCurrentRows().Select(r => (string[])r.Clone()).ToList();
        _undoStack.Push(new GridSnapshot(
            rows,
            [.. _colHeaders],
            _chkHeader.IsChecked == true,
            (bool[])_currentSnip.NumericColumns.Clone(),
            [.. _customSplitsVisualX]));
        _redoStack.Clear();
        UpdateUndoRedoButtons();
    }

    private void UpdateUndoRedoButtons()
    {
        if (_btnUndo is not null) _btnUndo.IsEnabled = _undoStack.Count > 0;
        if (_btnRedo is not null) _btnRedo.IsEnabled = _redoStack.Count > 0;
    }

    private void Undo()
    {
        if (_undoStack.Count == 0) return;
        var curRows = ReadCurrentRows().Select(r => (string[])r.Clone()).ToList();
        _redoStack.Push(new GridSnapshot(curRows, [.. _colHeaders], _chkHeader.IsChecked == true, (bool[])_currentSnip.NumericColumns.Clone(), [.. _customSplitsVisualX]));
        GridSnapshot snap = _undoStack.Pop();
        ApplySnapshot(snap);
        _statusText.Text = "Undid last change";
    }

    private void Redo()
    {
        if (_redoStack.Count == 0) return;
        var curRows = ReadCurrentRows().Select(r => (string[])r.Clone()).ToList();
        _undoStack.Push(new GridSnapshot(curRows, [.. _colHeaders], _chkHeader.IsChecked == true, (bool[])_currentSnip.NumericColumns.Clone(), [.. _customSplitsVisualX]));
        GridSnapshot snap = _redoStack.Pop();
        ApplySnapshot(snap);
        _statusText.Text = "Redid change";
    }

    private void ApplySnapshot(GridSnapshot snap)
    {
        _colHeaders = [.. snap.ColHeaders];
        _chkHeader.IsChecked = snap.HasHeader;
        _customSplitsVisualX = [.. snap.CustomSplits];
        _currentSnip = _currentSnip with { Rows = snap.Rows, RowCount = snap.Rows.Count, ColCount = _colHeaders.Count, NumericColumns = snap.NumericCols };
        BindRowsToGrid(snap.Rows, _colHeaders);
        RedrawSplitterOverlay();
        UpdateUndoRedoButtons();
    }

    private void ResetToInitial()
    {
        PushUndoSnapshot();
        _currentSnip = _initialSnip;
        _customSplitsVisualX = _initialSnip.DetectedColumnSplitsX is { Length: > 0 } ? [.. _initialSnip.DetectedColumnSplitsX] : [];
        _chkHeader.IsChecked = _initialSnip.HasHeaderRow;
        LoadSnipIntoGrid(_initialSnip, resetHeaders: true);
        RedrawSplitterOverlay();
        _statusText.Text = "Reset to original auto-detected table";
    }

    // --- Row Actions ---

    private void AddRow()
    {
        var rows = ReadCurrentRows();
        var sel = GetSelectedRowIndices();
        int insertAt = sel.Count > 0 ? sel[^1] + 1 : rows.Count;
        PushUndoSnapshot();
        rows.Insert(insertAt, new string[Math.Max(1, _colHeaders.Count)]);
        BindRowsToGrid(rows, _colHeaders);
        _statusText.Text = $"Inserted row {insertAt + 1}";
    }

    private void DeleteSelectedRows()
    {
        var rows = ReadCurrentRows();
        var sel = GetSelectedRowIndices();
        if (sel.Count == 0) { _statusText.Text = "Select one or more rows first"; return; }
        if (sel.Count >= rows.Count) { _statusText.Text = "Cannot delete every row in the table"; return; }
        PushUndoSnapshot();
        for (int i = sel.Count - 1; i >= 0; i--)
            rows.RemoveAt(sel[i]);
        BindRowsToGrid(rows, _colHeaders);
        _statusText.Text = $"Deleted {sel.Count} row(s)";
    }

    private void MergeSelectedRows()
    {
        var rows = ReadCurrentRows();
        var sel = GetSelectedRowIndices();
        if (sel.Count < 2) { _statusText.Text = "Select 2 or more rows (Shift+Click) to merge them"; return; }
        PushUndoSnapshot();
        int targetIdx = sel[0];
        int cols = _colHeaders.Count;
        string[] merged = new string[cols];
        for (int c = 0; c < cols; c++)
        {
            var parts = new List<string>();
            foreach (int rIdx in sel)
            {
                string v = (c < rows[rIdx].Length ? rows[rIdx][c] : string.Empty).Trim();
                if (!string.IsNullOrEmpty(v)) parts.Add(v);
            }
            merged[c] = string.Join(" ", parts);
        }
        rows[targetIdx] = merged;
        for (int i = sel.Count - 1; i >= 1; i--)
            rows.RemoveAt(sel[i]);
        BindRowsToGrid(rows, _colHeaders);
        _statusText.Text = $"Merged {sel.Count} rows into row {targetIdx + 1}";
    }

    private void SplitMultiLineRows()
    {
        var rows = ReadCurrentRows();
        var sel = GetSelectedRowIndices();
        var targets = sel.Count > 0 ? sel : Enumerable.Range(0, rows.Count).ToList();
        int cols = Math.Max(1, _colHeaders.Count);
        int expandedCount = 0;

        var newRows = new List<string[]>(rows.Count);
        for (int r = 0; r < rows.Count; r++)
        {
            if (!targets.Contains(r))
            {
                newRows.Add(rows[r]);
                continue;
            }

            string[][] splitCols = new string[cols][];
            int maxLines = 1;
            for (int c = 0; c < cols; c++)
            {
                string val = c < rows[r].Length ? (rows[r][c] ?? string.Empty) : string.Empty;
                splitCols[c] = val.Replace("\r\n", "\n").Split('\n');
                if (splitCols[c].Length > maxLines) maxLines = splitCols[c].Length;
            }

            if (maxLines <= 1)
            {
                newRows.Add(rows[r]);
                continue;
            }

            expandedCount++;
            for (int li = 0; li < maxLines; li++)
            {
                var sub = new string[cols];
                for (int c = 0; c < cols; c++)
                    sub[c] = li < splitCols[c].Length ? splitCols[c][li].Trim() : string.Empty;
                if (sub.Any(s => !string.IsNullOrWhiteSpace(s)))
                    newRows.Add(sub);
            }
        }

        if (expandedCount == 0)
        {
            _statusText.Text = "No multi-line cells found in selected row(s)";
            return;
        }
        PushUndoSnapshot();
        BindRowsToGrid(newRows, _colHeaders);
        _statusText.Text = $"Expanded {expandedCount} multi-line row(s) into {newRows.Count} total rows";
    }

    private void PromoteSelectedRowToHeader()
    {
        var rows = ReadCurrentRows();
        var sel = GetSelectedRowIndices();
        if (sel.Count == 0) { _statusText.Text = "Select a row to promote to header"; return; }
        int idx = sel[0];
        PushUndoSnapshot();
        if (idx > 0)
        {
            string[] hdrRow = rows[idx];
            rows.RemoveAt(idx);
            rows.Insert(0, hdrRow);
        }
        _chkHeader.IsChecked = true;
        BindRowsToGrid(rows, _colHeaders);
        _statusText.Text = "Promoted selected row to Header Row";
    }

    private void MoveSelectedRow(int delta)
    {
        var rows = ReadCurrentRows();
        var sel = GetSelectedRowIndices();
        if (sel.Count != 1) { _statusText.Text = "Select a single row to move"; return; }
        int idx = sel[0];
        int dest = idx + delta;
        if (dest < 0 || dest >= rows.Count) return;
        PushUndoSnapshot();
        (rows[idx], rows[dest]) = (rows[dest], rows[idx]);
        BindRowsToGrid(rows, _colHeaders);
        _statusText.Text = $"Moved row {idx + 1} to {dest + 1}";
    }

    private void CleanEmptyRowsAndTrim()
    {
        var rows = ReadCurrentRows();
        PushUndoSnapshot();
        int removed = 0;
        var cleaned = new List<string[]>(rows.Count);
        foreach (string[] r in rows)
        {
            string[] trimmed = r.Select(c => (c ?? string.Empty).Trim()).ToArray();
            if (trimmed.All(string.IsNullOrEmpty)) { removed++; continue; }
            cleaned.Add(trimmed);
        }
        if (cleaned.Count == 0) cleaned.Add(new string[Math.Max(1, _colHeaders.Count)]);
        BindRowsToGrid(cleaned, _colHeaders);
        _statusText.Text = removed > 0 ? $"Removed {removed} empty row(s) and trimmed cells" : "Trimmed whitespace across all cells";
    }

    // --- Column Actions ---

    private void AddColumn()
    {
        var rows = ReadCurrentRows();
        int colIdx = Math.Min(GetActiveColumnIndex() + 1, _colHeaders.Count);
        PushUndoSnapshot();
        _colHeaders.Insert(colIdx, $"Col {_colHeaders.Count + 1}");
        for (int r = 0; r < rows.Count; r++)
        {
            var list = rows[r].ToList();
            list.Insert(Math.Min(colIdx, list.Count), string.Empty);
            rows[r] = [.. list];
        }
        BindRowsToGrid(rows, _colHeaders);
        _statusText.Text = $"Inserted column at position {colIdx + 1}";
    }

    private void DeleteActiveColumn()
    {
        if (_colHeaders.Count <= 1) { _statusText.Text = "Cannot delete the last remaining column"; return; }
        var rows = ReadCurrentRows();
        int colIdx = GetActiveColumnIndex();
        PushUndoSnapshot();
        _colHeaders.RemoveAt(colIdx);
        for (int r = 0; r < rows.Count; r++)
        {
            var list = rows[r].ToList();
            if (colIdx < list.Count) list.RemoveAt(colIdx);
            rows[r] = [.. list];
        }
        BindRowsToGrid(rows, _colHeaders);
        _statusText.Text = $"Deleted column {colIdx + 1}";
    }

    private void MergeActiveColumn(int direction)
    {
        int colIdx = GetActiveColumnIndex();
        int otherIdx = colIdx + direction;
        if (otherIdx < 0 || otherIdx >= _colHeaders.Count) { _statusText.Text = "No adjacent column in that direction"; return; }
        int leftIdx = Math.Min(colIdx, otherIdx);
        int rightIdx = Math.Max(colIdx, otherIdx);

        var rows = ReadCurrentRows();
        PushUndoSnapshot();
        for (int r = 0; r < rows.Count; r++)
        {
            var list = rows[r].ToList();
            string a = leftIdx < list.Count ? list[leftIdx].Trim() : string.Empty;
            string b = rightIdx < list.Count ? list[rightIdx].Trim() : string.Empty;
            list[leftIdx] = string.IsNullOrEmpty(a) ? b : (string.IsNullOrEmpty(b) ? a : $"{a} {b}");
            if (rightIdx < list.Count) list.RemoveAt(rightIdx);
            rows[r] = [.. list];
        }
        _colHeaders.RemoveAt(rightIdx);
        BindRowsToGrid(rows, _colHeaders);
        _statusText.Text = $"Merged columns {leftIdx + 1} & {rightIdx + 1}";
    }

    private void SplitActiveColumn()
    {
        int colIdx = GetActiveColumnIndex();
        var rows = ReadCurrentRows();
        // Split each cell in colIdx on last whitespace token (ideal for glued "Description 12,345.00") or first tab/comma/pipe
        PushUndoSnapshot();
        _colHeaders.Insert(colIdx + 1, $"Col {_colHeaders.Count + 1}");
        for (int r = 0; r < rows.Count; r++)
        {
            var list = rows[r].ToList();
            string val = colIdx < list.Count ? list[colIdx].Trim() : string.Empty;
            string leftPart = val;
            string rightPart = string.Empty;
            int splitPos = val.IndexOfAny(['\t', '|']);
            if (splitPos < 0) splitPos = val.LastIndexOf(' ');
            if (splitPos > 0 && splitPos + 1 < val.Length)
            {
                leftPart = val[..splitPos].Trim();
                rightPart = val[(splitPos + 1)..].Trim();
            }
            list[colIdx] = leftPart;
            list.Insert(colIdx + 1, rightPart);
            rows[r] = [.. list];
        }
        BindRowsToGrid(rows, _colHeaders);
        _statusText.Text = $"Split column {colIdx + 1} into two columns";
    }

    private void MoveActiveColumn(int delta)
    {
        int colIdx = GetActiveColumnIndex();
        int dest = colIdx + delta;
        if (dest < 0 || dest >= _colHeaders.Count) return;
        var rows = ReadCurrentRows();
        PushUndoSnapshot();
        (_colHeaders[colIdx], _colHeaders[dest]) = (_colHeaders[dest], _colHeaders[colIdx]);
        for (int r = 0; r < rows.Count; r++)
        {
            (rows[r][colIdx], rows[r][dest]) = (rows[r][dest], rows[r][colIdx]);
        }
        BindRowsToGrid(rows, _colHeaders);
        _statusText.Text = $"Moved column {colIdx + 1} to {dest + 1}";
    }

    // =======================================================================
    // Export & Clipboard Actions
    // =======================================================================

    private TableSnipResult BuildEditedResult()
    {
        List<string[]> rows = ReadCurrentRows();
        int cols = Math.Max(1, _colHeaders.Count);
        bool hasHeader = _chkHeader.IsChecked == true;
        bool[] numCols = new bool[cols];
        if (_chkAlignNumeric.IsChecked == true)
        {
            int startRow = hasHeader && rows.Count > 1 ? 1 : 0;
            for (int c = 0; c < cols; c++)
            {
                int nonEmpty = 0, numeric = 0;
                for (int r = startRow; r < rows.Count; r++)
                {
                    string v = c < rows[r].Length ? rows[r][c].Trim() : string.Empty;
                    if (string.IsNullOrEmpty(v)) continue;
                    nonEmpty++;
                    if (PdfConverterService.LooksLikeNumericTableCell(v)) numeric++;
                }
                numCols[c] = nonEmpty > 0 && numeric >= Math.Ceiling(nonEmpty * 0.6);
            }
        }

        string tsv = PdfConverterService.BuildTsvFromRows(rows);
        var (htmlFrag, cfHtml) = PdfConverterService.BuildTableHtmlAndCfHtml(rows, numCols, hasHeader, colSpans: null);
        return _currentSnip with
        {
            Rows = rows,
            NumericColumns = numCols,
            HasHeaderRow = hasHeader,
            ColSpans = null,
            Tsv = tsv,
            HtmlFragment = htmlFrag,
            CfHtmlClipboard = cfHtml,
            RowCount = rows.Count,
            ColCount = cols
        };
    }

    private void CopyForWord()
    {
        TableSnipResult cur = BuildEditedResult();
        EditedResult = cur;
        if (PdfViewControl.TrySetClipboardTable(cur.Tsv, cur.CfHtmlClipboard, includeHtml: true))
        {
            LastActionToast = $"Copied {cur.RowCount} × {cur.ColCount} formatted table — paste into Word or Excel (Ctrl+V)";
            DialogResult = true;
        }
        else
        {
            _statusText.Text = "Clipboard busy — please try again.";
        }
    }

    private void CopyForExcel()
    {
        TableSnipResult cur = BuildEditedResult();
        EditedResult = cur;
        if (PdfViewControl.TrySetClipboardTable(cur.Tsv, cur.CfHtmlClipboard, includeHtml: false))
        {
            LastActionToast = $"Copied {cur.RowCount} × {cur.ColCount} plain TSV cells — paste into Excel (Ctrl+V)";
            DialogResult = true;
        }
        else
        {
            _statusText.Text = "Clipboard busy — please try again.";
        }
    }

    private void SaveAsWordDocx()
    {
        TableSnipResult cur = BuildEditedResult();
        var sfd = new SaveFileDialog
        {
            Title = "Save Snipped Table as Word Document",
            FileName = "Snipped_Table.docx",
            Filter = "Word Document (*.docx)|*.docx"
        };
        DialogPathMemory.ApplySaveDirectory(sfd);
        if (sfd.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(sfd.FileName);
        try
        {
            PdfConverterService.ExportSnippedTableToWord(cur, sfd.FileName, _chkHeader.IsChecked == true, _chkAlignNumeric.IsChecked == true);
            LastActionToast = $"Saved table to {Path.GetFileName(sfd.FileName)}";
            _statusText.Text = $"Saved: {Path.GetFileName(sfd.FileName)}";
            if (MessageBox.Show(this, $"Saved formatted Word table to:\n{sfd.FileName}\n\nOpen it now?", "Table Saved", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                Process.Start(new ProcessStartInfo(sfd.FileName) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Error("Convert", "SaveAsWordDocx failed", ex);
            MessageBox.Show(this, $"Could not save Word file: {ex.Message}", "Table Snip Studio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveAsExcelXlsx()
    {
        TableSnipResult cur = BuildEditedResult();
        var sfd = new SaveFileDialog
        {
            Title = "Save Snipped Table as Excel Workbook",
            FileName = "Snipped_Table.xlsx",
            Filter = "Excel Workbook (*.xlsx)|*.xlsx"
        };
        DialogPathMemory.ApplySaveDirectory(sfd);
        if (sfd.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(sfd.FileName);
        try
        {
            PdfConverterService.ExportSnippedTableToExcel(cur, sfd.FileName, _chkHeader.IsChecked == true);
            LastActionToast = $"Saved Excel workbook to {Path.GetFileName(sfd.FileName)}";
            _statusText.Text = $"Saved: {Path.GetFileName(sfd.FileName)}";
            if (MessageBox.Show(this, $"Saved Excel workbook to:\n{sfd.FileName}\n\nOpen it now?", "Table Saved", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                Process.Start(new ProcessStartInfo(sfd.FileName) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Error("Convert", "SaveAsExcelXlsx failed", ex);
            MessageBox.Show(this, $"Could not save Excel file: {ex.Message}", "Table Snip Studio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveAsCsv()
    {
        TableSnipResult cur = BuildEditedResult();
        var sfd = new SaveFileDialog
        {
            Title = "Save Snipped Table as CSV",
            FileName = "Snipped_Table.csv",
            Filter = "CSV File (*.csv)|*.csv"
        };
        DialogPathMemory.ApplySaveDirectory(sfd);
        if (sfd.ShowDialog(this) != true) return;
        DialogPathMemory.RememberSavePath(sfd.FileName);
        try
        {
            PdfConverterService.ExportSnippedTableToCsv(cur, sfd.FileName);
            LastActionToast = $"Saved CSV to {Path.GetFileName(sfd.FileName)}";
            _statusText.Text = $"Saved: {Path.GetFileName(sfd.FileName)}";
        }
        catch (Exception ex)
        {
            AppLogger.Error("Convert", "SaveAsCsv failed", ex);
            MessageBox.Show(this, $"Could not save CSV file: {ex.Message}", "Table Snip Studio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string FormatMetaText(TableSnipResult snip)
        => $"{snip.RowCount} rows × {snip.ColCount} cols • {snip.DetectionMode}";
}
