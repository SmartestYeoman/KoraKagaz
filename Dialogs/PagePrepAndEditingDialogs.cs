using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
// 1. Headers, Footers & Bates Numbering (Full Controls + Live Multi-Page Preview)
// ===========================================================================
public sealed class HeaderFooterDialog : FluentWindow
{
    private readonly string _fileName;
    private readonly int _totalPages;
    private readonly PdfEngine _engine;
    private int _previewPageIndex;

    private readonly TextBox _hl, _hc, _hr, _fl, _fc, _fr;
    private readonly TextBox _rangeBox, _startNum, _batesPrefix, _batesStart, _batesDigits, _fontSizeBox, _marginBox;
    private readonly ComboBox _colorCombo;
    private readonly ResultPreview _preview;
    internal ResultPreview Preview => _preview;
    internal void FillForTest(string footer, string range, string first, string size) => (_fc.Text, _fr.Text, _rangeBox.Text, _startNum.Text, _fontSizeBox.Text) = (footer, "{bates}", range, first, size);
    private readonly TextBlock _pageCap;

    public HeaderFooterOptions? ResultOptions { get; private set; }

    public HeaderFooterDialog(string fileName, int totalPages, PdfEngine engine, int previewPageIndex = 0)
    {
        _fileName = fileName;
        _totalPages = Math.Max(1, totalPages);
        _engine = engine;
        _previewPageIndex = Math.Clamp(previewPageIndex, 0, Math.Max(0, engine.PageCount - 1));

        var shell = DialogChrome.CreateStudioShell(
            this, "Headers and Page Numbers",
            1020, 630, resizable: true, minWidth: 860, minHeight: 560, iconKey: "pageSetup");

        TextBox Box(string initial, string placeholder = "")
            => new() { Text = initial, Height = 28, Padding = new Thickness(8, 3, 8, 3), FontSize = 11.6, ToolTip = placeholder };

        _hl = Box(""); _hc = Box(""); _hr = Box("");
        _fl = Box(""); _fc = Box("Page {page} of {total}"); _fr = Box("");
        _rangeBox = Box($"1-{_totalPages}");
        DialogChrome.SayIfNoPages(_rangeBox, () => _totalPages);
        _startNum = Box("1").NumberOnly(1, 9999999, whole: true);
        _batesPrefix = Box("ANNEX-");
        _batesStart = Box("1").NumberOnly(1, 99999999, whole: true);
        _batesDigits = Box("4").NumberOnly(1, 8, whole: true);
        _fontSizeBox = Box("9.5").NumberOnly(6, 36);
        _marginBox = Box("24").NumberOnly(8, 144);
        _colorCombo = new ComboBox { Height = 28, FontSize = 11.6 };
        _colorCombo.Items.Add("Dark grey");
        _colorCombo.Items.Add("Black");
        _colorCombo.Items.Add("Blue");
        _colorCombo.Items.Add("Red");
        _colorCombo.SelectedIndex = 0;

        var sp = new StackPanel();
        var presetHdr = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var clrBtn = DialogChrome.SmallButton("Clear All", (_, _) =>
        {
            _hl.Text = ""; _hc.Text = ""; _hr.Text = "";
            _fl.Text = ""; _fc.Text = ""; _fr.Text = "";
            UpdateLive();
        });
        clrBtn.Height = 22; clrBtn.FontSize = 10.6;
        DockPanel.SetDock(clrBtn, Dock.Right);
        presetHdr.Children.Add(clrBtn);
        presetHdr.Children.Add(DialogChrome.Eyebrow("Common texts", 2, 0));
        sp.Children.Add(presetHdr);

        var presets = DialogChrome.PresetPillGrid(
        [
            ("Page X of Y", () => { _hl.Text = ""; _hc.Text = ""; _hr.Text = ""; _fl.Text = ""; _fc.Text = "Page {page} of {total}"; _fr.Text = ""; }, true),
            ("Running Number", () => { _hl.Text = ""; _hc.Text = ""; _hr.Text = ""; _fl.Text = ""; _fc.Text = ""; _fr.Text = "{bates}"; }, false),
            ("Confidential", () => { _hl.Text = "CONFIDENTIAL"; _hc.Text = ""; _hr.Text = "{date}"; _fl.Text = ""; _fc.Text = "Page {page} of {total}"; _fr.Text = "{bates}"; }, false)
        ]);
        presets.Margin = new Thickness(0, 0, 0, 10);
        sp.Children.Add(presets);

        Grid ThreeCol(string l1, FrameworkElement t1, string l2, FrameworkElement t2, string l3, FrameworkElement t3)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            StackPanel Col(string lbl, FrameworkElement el) { var st = new StackPanel(); st.Children.Add(DialogChrome.FieldLabel(lbl)); st.Children.Add(el); return st; }
            var c1 = Col(l1, t1); Grid.SetColumn(c1, 0);
            var c2 = Col(l2, t2); Grid.SetColumn(c2, 2);
            var c3 = Col(l3, t3); Grid.SetColumn(c3, 4);
            g.Children.Add(c1); g.Children.Add(c2); g.Children.Add(c3);
            return g;
        }

        sp.Children.Add(DialogChrome.Eyebrow("Top of the page", 0, 4));
        sp.Children.Add(ThreeCol("Left", _hl, "Middle", _hc, "Right", _hr));
        sp.Children.Add(DialogChrome.Eyebrow("Bottom of the page", 0, 4));
        sp.Children.Add(ThreeCol("Left", _fl, "Middle", _fc, "Right", _fr));

        sp.Children.Add(DialogChrome.Eyebrow("Numbering", 0, 4));
        sp.Children.Add(ThreeCol("Running number, before it", _batesPrefix, "Starts at", _batesStart, "Digits", _batesDigits));
        sp.Children.Add(ThreeCol("Pages", _rangeBox, "First page number", _startNum, "Colour", _colorCombo));

        var styleRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        styleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        styleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        styleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var szCol = new StackPanel(); szCol.Children.Add(DialogChrome.FieldLabel("Font Size (pt)")); szCol.Children.Add(_fontSizeBox); Grid.SetColumn(szCol, 0);
        var mgCol = new StackPanel(); mgCol.Children.Add(DialogChrome.FieldLabel("Margin (pt)")); mgCol.Children.Add(_marginBox); Grid.SetColumn(mgCol, 2);
        styleRow.Children.Add(szCol); styleRow.Children.Add(mgCol);
        sp.Children.Add(styleRow);

        sp.Children.Add(DialogChrome.DiagnosticStrip("These are filled in: {page} {total} {bates} (running number) {date} {file}", "muted", topMargin: 2));

        var panes = DialogChrome.CreateSplitInspector(leftWidth: 470);
        panes.LeftPane.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = sp };

        var rightDock = new DockPanel();
        var navDock = new DockPanel();
        var navBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var prevBtn = DialogChrome.SmallButton("◀ Prev", (_, _) => StepPreviewPage(-1)); prevBtn.Margin = new Thickness(0, 0, 4, 0);
        var nextBtn = DialogChrome.SmallButton("Next ▶", (_, _) => StepPreviewPage(1));
        navBtns.Children.Add(prevBtn); navBtns.Children.Add(nextBtn);
        DockPanel.SetDock(navBtns, Dock.Right);
        navDock.Children.Add(navBtns);
        _pageCap = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _pageCap.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        navDock.Children.Add(_pageCap);

        var topBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 8, 14, 8), Child = navDock };
        topBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        DockPanel.SetDock(topBd, Dock.Top);
        rightDock.Children.Add(topBd);

        var pageImg = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(pageImg, BitmapScalingMode.HighQuality);
        var card = new Border { Background = Brushes.White, Margin = new Thickness(22), CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = pageImg };
        var well = new Border { Child = card };
        well.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
        rightDock.Children.Add(well);
        panes.RightPane.Child = rightDock;
        shell.Workspace.Children.Add(panes.Root);
        _preview = new ResultPreview(engine, pageImg);

        foreach (TextBox tb in new[] { _hl, _hc, _hr, _fl, _fc, _fr, _rangeBox, _batesPrefix, _batesStart, _batesDigits, _startNum, _fontSizeBox, _marginBox })
            tb.TextChanged += (_, _) => UpdateLive();
        _colorCombo.SelectionChanged += (_, _) => UpdateLive();
        UpdateLive();

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Apply Headers & Footers", (_, _) =>
        {
            if (ReadOptions(tell: true) is not { } options) return;
            ResultOptions = options;
            DialogResult = true;
        });
        shell.SetFooter(null, [cancelBtn, okBtn]);
    }

    private void StepPreviewPage(int delta)
    {
        if (_engine is null || _engine.PageCount <= 0) return;
        _previewPageIndex = (_previewPageIndex + delta + _engine.PageCount) % _engine.PageCount;
        UpdateLive();
    }

    private HeaderFooterOptions? ReadOptions(bool tell)
    {
        HeaderFooterOptions? Wrong(string why, TextBox where)
        {
            if (!tell) return null;
            MessageBox.Show(this, why, "Headers and Page Numbers", MessageBoxButton.OK, MessageBoxImage.Warning);
            where.Focus();
            return null;
        }
        if (PdfOperations.TryParsePageRanges(_rangeBox.Text, _totalPages, out string reason) is not { } pages) return Wrong(reason, _rangeBox);
        if (!Entries.TryWhole(_startNum.Text, out int pStart) || pStart < 1)
        {
            return Wrong("The first page number must be a positive whole number.", _startNum);
        }
        if (!Entries.TryWhole(_batesStart.Text, out int bStart) || bStart < 1)
        {
            return Wrong("The running number must start with a whole number of 1 or more.", _batesStart);
        }
        if (!Entries.TryWhole(_batesDigits.Text, out int bDigits) || bDigits < 1 || bDigits > 8)
        {
            return Wrong("The digits must be between 1 and 8.", _batesDigits);
        }
        if (!Entries.TryNumber(_fontSizeBox.Text, out double fSize) || fSize < 6 || fSize > 36)
        {
            return Wrong("Font size must be between 6 and 36 pt.", _fontSizeBox);
        }
        if (!Entries.TryNumber(_marginBox.Text, out double mPt) || mPt < 8.0 || mPt > 144.0)
        {
            return Wrong("Margin must be between 8 and 144 pt.", _marginBox);
        }
        return new HeaderFooterOptions(
            _hl.Text.Trim(), _hc.Text.Trim(), _hr.Text.Trim(),
            _fl.Text.Trim(), _fc.Text.Trim(), _fr.Text.Trim(),
            pages, pStart, _batesPrefix.Text.Trim(), bStart, bDigits, "", (float)fSize, mPt, GetSelectedColor(), _fileName);
    }

    private Color GetSelectedColor() => _colorCombo.SelectedIndex switch
    {
        1 => Color.FromRgb(0x18, 0x18, 0x1B),
        2 => Color.FromRgb(0x1E, 0x40, 0xAF),
        3 => Color.FromRgb(0xB8, 0x23, 0x30),
        _ => Color.FromRgb(0x4B, 0x55, 0x63)
    };

    private void UpdateLive()
    {
        if (_preview is null) return;
        HeaderFooterOptions? options = ReadOptions(tell: false), one = options?.ForPageAlone(_previewPageIndex, _totalPages);
        _pageCap.Text = $"Page {_previewPageIndex + 1} of {_engine.PageCount}" + (options is null ? " · an entry on the left is not valid" : one is null ? " · not among the chosen pages" : "");
        _preview.Show(_previewPageIndex, one is null ? null : page => PdfOperations.AddHeadersFootersOrBates(page, null, one));
    }
}

// ===========================================================================
// 2. Normalize to A4 & Deskew Scans (Live Before / After Preview Split Inspector)
// ===========================================================================
public sealed class NormalizeDeskewDialog : FluentWindow
{
    private readonly int _totalPages;
    private readonly PdfEngine? _engine;
    private int _previewPageIndex;
    private readonly ToggleButton _chkA4;
    private readonly ToggleButton _chkDeskew;
    private readonly ToggleButton _chkContrast;
    private readonly TextBox _rangeBox;
    private readonly Image? _beforeImg;
    private readonly Image? _afterImg;
    private readonly TextBlock? _previewPageLabel;
    private readonly TextBlock? _previewInfoText;
    private CancellationTokenSource? _prevCts;
    private bool _isClosed;

    public bool NormalizeToA4 => _chkA4.IsChecked == true;
    public bool AutoDeskewScans => _chkDeskew.IsChecked == true;
    public bool EnhanceScanContrast => _chkContrast.IsChecked == true;
    public List<int> TargetPageIndices { get; private set; } = [];
    internal Func<NormalizeDeskewDialog, DialogChrome.InDialogTaskContext, Task<bool>>? ExecuteInDialogAsync { get; set; }

    public NormalizeDeskewDialog(string fileName, int totalPages, PdfEngine? engine = null, int previewPageIndex = 0)
    {
        _totalPages = Math.Max(1, totalPages);
        _engine = engine;
        _previewPageIndex = Math.Clamp(previewPageIndex, 0, Math.Max(0, _totalPages - 1));

        var shell = DialogChrome.CreateStudioShell(
            this, "Straighten Scans",
            engine is not null ? 980 : 540,
            engine is not null ? 580 : null,
            resizable: engine is not null, minWidth: engine is not null ? 860 : 540, minHeight: 460, iconKey: "pageSetup");

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("What to clean up", 0, 8));
        sp.Children.Add(DialogChrome.ToggleSwitchRow("Make every page A4", true, _ => TriggerDeskewPreview(), out _chkA4));
        sp.Children.Add(DialogChrome.ToggleSwitchRow("Straighten crooked scans", true, _ => TriggerDeskewPreview(), out _chkDeskew));
        sp.Children.Add(DialogChrome.ToggleSwitchRow("Whiten grey backgrounds, darken the text", false, _ => TriggerDeskewPreview(), out _chkContrast));

        sp.Children.Add(DialogChrome.HairlineDivider(12, 12));
        sp.Children.Add(DialogChrome.FieldLabel($"Page Range (1–{_totalPages})"));
        _rangeBox = new TextBox { Text = $"1-{_totalPages}", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
        DialogChrome.SayIfNoPages(_rangeBox, () => _totalPages);
        sp.Children.Add(_rangeBox);

        sp.Children.Add(DialogChrome.DiagnosticStrip($"{fileName} · Pages with real text stay as sharp as they are", "success", topMargin: 10));

        if (engine is not null)
        {
            var panes = DialogChrome.CreateSplitInspector(leftWidth: 365);
            panes.LeftPane.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = sp };

            var rightDock = new DockPanel();
            var topDock = new DockPanel();
            var navBtns = new StackPanel { Orientation = Orientation.Horizontal };
            var prevBtn = DialogChrome.SmallButton("◀ Prev", (_, _) => StepPage(-1)); prevBtn.Margin = new Thickness(0, 0, 4, 0);
            var nextBtn = DialogChrome.SmallButton("Next ▶", (_, _) => StepPage(1));
            navBtns.Children.Add(prevBtn); navBtns.Children.Add(nextBtn);
            DockPanel.SetDock(navBtns, Dock.Right);
            topDock.Children.Add(navBtns);
            _previewPageLabel = new TextBlock { Text = $"Live Before / After · Page {_previewPageIndex + 1} / {engine.PageCount}", FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            _previewPageLabel.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            topDock.Children.Add(_previewPageLabel);
            var topBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(14, 8, 14, 8), Child = topDock };
            topBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            DockPanel.SetDock(topBd, Dock.Top);
            rightDock.Children.Add(topBd);

            _previewInfoText = new TextBlock { Text = "Looking at the page...", FontSize = 11.2, Padding = new Thickness(14, 7, 14, 7), TextTrimming = TextTrimming.CharacterEllipsis };
            _previewInfoText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            var infoBd = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = _previewInfoText };
            infoBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            DockPanel.SetDock(infoBd, Dock.Bottom);
            rightDock.Children.Add(infoBd);

            var cmpGrid = new Grid { Margin = new Thickness(14) };
            cmpGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cmpGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            cmpGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _beforeImg = new Image { Stretch = Stretch.Uniform };
            _afterImg = new Image { Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(_beforeImg, BitmapScalingMode.HighQuality);
            RenderOptions.SetBitmapScalingMode(_afterImg, BitmapScalingMode.HighQuality);

            Border MakeCard(string cap, Image img)
            {
                var g = new Grid();
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                var capTb = new TextBlock { Text = cap, FontSize = 11, FontWeight = FontWeights.SemiBold, Padding = new Thickness(10, 6, 10, 6) };
                capTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
                var capBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = capTb };
                capBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
                Grid.SetRow(capBd, 0); g.Children.Add(capBd);
                var well = new Border { Padding = new Thickness(8), CornerRadius = new CornerRadius(0, 0, 7, 7), Child = img };
                well.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
                Grid.SetRow(well, 1); g.Children.Add(well);
                var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), ClipToBounds = true, Child = g };
                card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
                card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
                return card;
            }
            var leftCard = MakeCard("Original (Before)", _beforeImg); Grid.SetColumn(leftCard, 0);
            var rightCard = MakeCard("Cleaned (After)", _afterImg); Grid.SetColumn(rightCard, 2);
            cmpGrid.Children.Add(leftCard); cmpGrid.Children.Add(rightCard);

            var stageWell = new Border { Child = cmpGrid };
            stageWell.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
            rightDock.Children.Add(stageWell);
            panes.RightPane.Child = rightDock;
            shell.Workspace.Children.Add(panes.Root);

            Loaded += (_, _) => TriggerDeskewPreview();
            Closed += (_, _) => { _isClosed = true; _prevCts?.Cancel(); _prevCts?.Dispose(); };
        }
        else
        {
            shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));
        }

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { if (shell.IsTaskRunning) Close(); else DialogResult = false; }, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Clean Up Pages", async (_, _) =>
        {
            if (shell.IsTaskRunning) return;
            if (!NormalizeToA4 && !AutoDeskewScans && !EnhanceScanContrast)
            {
                MessageBox.Show(this, "Enable at least one cleanup option.", "Deskew & Normalize", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            List<int> parsed = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
            if (parsed.Count == 0) parsed = Enumerable.Range(0, _totalPages).ToList();
            TargetPageIndices = parsed;
            if (ExecuteInDialogAsync is not null)
            {
                bool done = await shell.Track(ExecuteInDialogAsync(this, new DialogChrome.InDialogTaskContext(this, shell)));
                if (done && IsLoaded) DialogResult = true;
            }
            else
            {
                DialogResult = true;
            }
        });
        shell.SetFooter(null, [cancelBtn, okBtn]);
    }

    private void StepPage(int delta)
    {
        if (_engine is null || _engine.PageCount <= 0) return;
        _previewPageIndex = (_previewPageIndex + delta + _engine.PageCount) % _engine.PageCount;
        TriggerDeskewPreview();
    }

    private void TriggerDeskewPreview()
        => AsyncSafe.FireAndForget(TriggerDeskewPreviewAsync, "PagePrep", "Live deskew preview");

    private async Task TriggerDeskewPreviewAsync()
    {
        if (_engine is null || _beforeImg is null || _afterImg is null || _isClosed) return;
        _prevCts?.Cancel();
        _prevCts?.Dispose();
        _prevCts = new CancellationTokenSource();
        CancellationToken ct = _prevCts.Token;

        int pIdx = _previewPageIndex;
        bool doA4 = NormalizeToA4, doDeskew = AutoDeskewScans, doContrast = EnhanceScanContrast;
        if (_previewPageLabel is not null) _previewPageLabel.Text = $"Page {pIdx + 1} of {_engine.PageCount}";
        if (_previewInfoText is not null) _previewInfoText.Text = "Looking at the page...";

        try
        {
            var res = await Task.Run(() =>
            {
                PdfPageSize sz = _engine.PageSizes[pIdx];
                double sc = Math.Min(480.0 / Math.Max(1.0, sz.WidthPt), 620.0 / Math.Max(1.0, sz.HeightPt));
                int pxW = Math.Max(64, (int)Math.Round(sz.WidthPt * sc));
                int pxH = Math.Max(64, (int)Math.Round(sz.HeightPt * sc));
                BitmapSource orig = _engine.RenderPage(pIdx, pxW, pxH, rotationSteps: 0, dpi: 96, forPrint: true, lcdText: false);
                bool isScan = _engine.GetPageText(pIdx).Trim().Length < 25 || _engine.IsScan(pIdx);
                double skew = (doDeskew && isScan) ? PdfOperations.DetectPageSkewDegrees(_engine, pIdx) : 0.0;
                // The tool itself makes the right picture, so it is what the file will look like
                byte[] single = PdfOperations.ExtractPages(_engine.RawBytes, _engine.OpenedPassword, [pIdx]);
                BitmapSource after = ResultPreview.Draw(single, one => PdfOperations.NormalizeAndDeskewPdf(one, null, doA4, doDeskew, null, doContrast, ct));
                string from = $"{sz.WidthPt / 72.0 * 25.4:0} × {sz.HeightPt / 72.0 * 25.4:0} mm", to = doA4 ? (sz.WidthPt > sz.HeightPt ? "A4, wide" : "A4") : "same size";
                string what = !isScan ? "real text, stays as sharp as it is" : Math.Abs(skew) >= 0.5 ? $"scan, turned by {Math.Abs(skew):0.0}°" : "scan, already straight";
                return (orig, after, $"{from} → {to} · {what}{(doContrast && isScan ? " · background whitened" : "")}");
            }, ct);
            if (_isClosed || ct.IsCancellationRequested) return;
            _beforeImg.Source = res.orig;
            _afterImg.Source = res.after;
            if (_previewInfoText is not null) _previewInfoText.Text = res.Item3;
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex) { if (!_isClosed && _previewInfoText is not null) _previewInfoText.Text = $"Preview unavailable: {ex.Plain()}"; }
    }
}

// ===========================================================================
// 3. Inline Text Editor Dialog (Color Swatches + Live Styled Text Preview)
// ===========================================================================
public sealed class InlineTextEditDialog : FluentWindow
{
    private readonly TextBox _textBox;
    private readonly ComboBox _fontCombo;
    private readonly CheckBox _chkBold = new() { Content = "Bold", FontSize = 12, Margin = new Thickness(0, 0, 14, 0) };
    private readonly CheckBox _chkItalic = new() { Content = "Italic", FontSize = 12 };
    private readonly TextBox _sizeBox;
    private readonly CheckBox _chkCamouflage;
    private readonly Color? _sampledBgColor;
    private Color _selectedColor;
    private readonly List<(Button Btn, Color Col)> _colorButtons = [];
    private readonly ResultPreview _preview;
    internal ResultPreview Preview => _preview;
    private readonly EditableTextBlock _block;
    private readonly int _page;
    internal void TypeForTest(string text) => _textBox.Text = text;

    public string EditedText => _textBox.Text;
    public string SelectedFontChoice => PdfOperations.BuildEditFontChoice(_fontCombo.SelectedItem?.ToString(), _chkBold.IsChecked == true, _chkItalic.IsChecked == true, _textBox.Text);
    public float SelectedFontSizePt => (float)Math.Clamp(Entries.Number(_sizeBox.Text, 11), 5, 96);
    public Color SelectedColor => _selectedColor;
    public Color? SelectedCamouflageBgColor => _chkCamouflage.IsChecked == true ? _sampledBgColor : null;
    public bool DeleteRequested { get; private set; }

    public InlineTextEditDialog(EditableTextBlock block, PdfEngine engine)
    {
        _block = block with { PageIndex = 0 };
        _page = block.PageIndex;
        _selectedColor = block.FillColor;
        _sampledBgColor = block.SampledBackgroundColor;

        var shell = DialogChrome.CreateStudioShell(this, $"Edit Text — Page {block.PageIndex + 1}", 560, null, resizable: false, iconKey: "editText");

        var sp = new StackPanel();

        sp.Children.Add(DialogChrome.Eyebrow("On the page", 0, 6));
        var picture = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        // The text with its surroundings, wide enough to read
        Rect at = engine.PdfToSeen(block.PageIndex, block.Bounds);
        double tall = Math.Clamp(at.Height + 44, 72, 170), wide = Math.Max(tall * 4.3, at.Width + 40);
        PdfPageSize sheet = engine.PageSizes[block.PageIndex];
        double left = Math.Clamp(at.X + at.Width / 2 - wide / 2, 0, Math.Max(0, sheet.WidthPt - wide)), up = Math.Clamp(at.Y + Math.Min(at.Height, tall) / 2 - tall / 2, 0, Math.Max(0, sheet.HeightPt - tall));
        picture.Height = Math.Min(150, 510 * tall / Math.Min(wide, sheet.WidthPt));
        _preview = new ResultPreview(engine, picture) { Part = new Rect(left, up, wide, tall) };
        sp.Children.Add(new Border { Background = Brushes.White, CornerRadius = new CornerRadius(6), Padding = new Thickness(4), Margin = new Thickness(0, 0, 0, 12), Child = picture });

        sp.Children.Add(DialogChrome.FieldLabel("Text", 6));
        _textBox = new TextBox { Text = block.Text, Height = 78, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(10, 7, 10, 7), FontSize = 12.2, Margin = new Thickness(0, 0, 0, 10) };
        sp.Children.Add(_textBox);

        var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });

        var fCol = new StackPanel();
        fCol.Children.Add(DialogChrome.FieldLabel("Font"));
        _fontCombo = new ComboBox { Height = 30, FontSize = 12 };
        foreach (string f in new[] { "Helvetica", "Times New Roman", "Courier", "Calibri", "Arial", "Nirmala UI" })
            _fontCombo.Items.Add(f);
        _fontCombo.SelectedIndex = 0;
        fCol.Children.Add(_fontCombo);
        Grid.SetColumn(fCol, 0);

        var sCol = new StackPanel();
        sCol.Children.Add(DialogChrome.FieldLabel("Size (pt)"));
        _sizeBox = new TextBox { Text = Math.Clamp(block.FontSizePt, 6f, 72f).ToString("0.#", CultureInfo.InvariantCulture), Height = 30, Padding = new Thickness(8, 4, 8, 4), FontSize = 12 };
        sCol.Children.Add(_sizeBox);
        Grid.SetColumn(sCol, 2);

        row.Children.Add(fCol); row.Children.Add(sCol);
        sp.Children.Add(row);

        // Style + Color Swatches Row
        var styleColorRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var stylePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        stylePanel.Children.Add(_chkBold); stylePanel.Children.Add(_chkItalic);
        DockPanel.SetDock(stylePanel, Dock.Left);
        styleColorRow.Children.Add(stylePanel);

        var swatchPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var cLbl = DialogChrome.FieldLabel("Colour", 0); cLbl.VerticalAlignment = VerticalAlignment.Center; cLbl.Margin = new Thickness(0, 0, 6, 0);
        swatchPanel.Children.Add(cLbl);

        var palette = new List<Color>
        {
            block.FillColor,
            Color.FromRgb(0x18, 0x18, 0x1B),
            Color.FromRgb(0x4B, 0x55, 0x63),
            Color.FromRgb(0x1E, 0x40, 0xAF),
            Color.FromRgb(0xB8, 0x23, 0x30),
            Color.FromRgb(0x1E, 0x7E, 0x4E)
        }.Distinct().ToList();

        foreach (Color c in palette)
        {
            Color col = c;
            string name = c == block.FillColor ? "Colour of this text"
                : c.R < 0x20 && c.B < 0x20 ? "Black" : c.R == 0x4B ? "Grey" : c.B == 0xAF ? "Blue" : c.R == 0xB8 ? "Red" : "Green";
            var swBd = new FrameworkElementFactory(typeof(Border));
            swBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            swBd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Button.Background)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            swBd.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding(nameof(Button.BorderBrush)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            swBd.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding(nameof(Button.BorderThickness)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            var sw = new Button
            {
                Width = 22, Height = 22, Padding = new Thickness(0), Margin = new Thickness(0, 0, 5, 0), Cursor = Cursors.Hand,
                Background = new SolidColorBrush(col), BorderThickness = new Thickness(1),
                ToolTip = name, Tag = col,
                Template = new ControlTemplate(typeof(Button)) { VisualTree = swBd }
            };
            System.Windows.Automation.AutomationProperties.SetName(sw, name);
            sw.Click += (_, _) => SelectColor(col);
            _colorButtons.Add((sw, col));
            swatchPanel.Children.Add(sw);
        }
        styleColorRow.Children.Add(swatchPanel);
        sp.Children.Add(styleColorRow);

        _chkCamouflage = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "Fill the background behind the text with the colour of the page",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 11.4
            },
            IsChecked = _sampledBgColor.HasValue,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        sp.Children.Add(_chkCamouflage);

        _textBox.TextChanged += (_, _) => UpdateLivePreview();
        _fontCombo.SelectionChanged += (_, _) => UpdateLivePreview();
        _sizeBox.NumberOnly(5, 96);
        _sizeBox.TextChanged += (_, _) => UpdateLivePreview();
        _chkBold.Click += (_, _) => UpdateLivePreview();
        _chkItalic.Click += (_, _) => UpdateLivePreview();
        _chkCamouflage.Click += (_, _) => UpdateLivePreview();

        SelectColor(_selectedColor);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var delBtn = DialogChrome.SecondaryButton("Delete Text", (_, _) => { DeleteRequested = true; DialogResult = true; });
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Apply Edit", (_, _) => DialogResult = true);
        shell.SetFooter([delBtn], [cancelBtn, okBtn]);
        Loaded += (_, _) => { _textBox.Focus(); _textBox.SelectAll(); };
    }

    private void SelectColor(Color c)
    {
        _selectedColor = c;
        foreach (var (btn, col) in _colorButtons)
        {
            btn.BorderThickness = new Thickness(col == c ? 2.2 : 1.0);
            btn.BorderBrush = col == c ? new SolidColorBrush(Color.FromRgb(0xE0, 0x4F, 0x5B)) : new SolidColorBrush(Color.FromRgb(160, 160, 160));
        }
        UpdateLivePreview();
    }

    private void UpdateLivePreview()
    {
        (string text, string font, float size, Color colour, Color? behind) = (_textBox.Text, SelectedFontChoice, SelectedFontSizePt, _selectedColor, SelectedCamouflageBgColor);
        _preview.Show(_page, page => PdfOperations.ApplyInPlaceTextEdit(page, null, _block, text, font, size, colour, deleteOnly: string.IsNullOrWhiteSpace(text), camouflageBgColor: behind));
    }
}

// ===========================================================================
// 4. Manage Bookmarks (TOC) Dialog (+ Update Selected In-Place Editing)
// ===========================================================================
public sealed class ManageBookmarksDialog : FluentWindow
{
    private sealed record BookmarkRowItem(string Title, int PageIndex, int Level = 0, int From = -1, bool NewTarget = false)
    {
        public override string ToString() => $"{new string(' ', Level * 6)}{(PageIndex >= 0 ? $"p. {PageIndex + 1}" : "link")}  —  {Title}";
    }

    private readonly int _totalPages;
    private readonly ObservableCollection<BookmarkRowItem> _items = [];
    private readonly ListBox _listBox;
    private readonly TextBox _titleBox;
    private readonly TextBox _pageBox;
    private readonly Button _updateBtn;
    private readonly Button _upBtn;
    private readonly Button _downBtn;
    private readonly Button _remBtn;

    private readonly Button _inBtn, _outBtn;
    private string _shownPage = "";

    public List<EditableBookmark> ResultBookmarks { get { Tidy(); return [.. _items.Select(x => new EditableBookmark(x.Title, x.PageIndex, x.Level, x.From, x.NewTarget))]; } }

    public ManageBookmarksDialog(string fileName, int totalPages, int currentPage1Based, IReadOnlyList<BookmarkItem> existing)
    {
        _totalPages = Math.Max(1, totalPages);
        foreach (EditableBookmark b in PdfOperations.ListBookmarks(existing)) _items.Add(new BookmarkRowItem(b.Title, Math.Min(b.PageIndex, _totalPages - 1), b.Level, b.From));

        var shell = DialogChrome.CreateStudioShell(this, $"Bookmarks — {fileName}", 700, 520, resizable: true, minWidth: 560, minHeight: 420, iconKey: "bookmark");

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var addDock = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var addBtn = DialogChrome.PrimaryButton("+ Add", (_, _) => AddItem(), isDefault: false);
        addBtn.Height = 30; addBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(addBtn, Dock.Right);
        addDock.Children.Add(addBtn);

        _pageBox = new TextBox { Text = Math.Clamp(currentPage1Based, 1, _totalPages).ToString(CultureInfo.InvariantCulture), Width = 64, Height = 30, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(6, 0, 0, 0), ToolTip = "Target page number" };
        DockPanel.SetDock(_pageBox, Dock.Right);
        addDock.Children.Add(_pageBox.NumberOnly(1, _totalPages, whole: true));

        _titleBox = new TextBox { Text = $"Section {_items.Count + 1}", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12, ToolTip = "Bookmark title" };
        addDock.Children.Add(_titleBox);
        Grid.SetRow(addDock, 0); grid.Children.Add(addDock);

        _listBox = new ListBox { ItemsSource = _items, Tag = "No bookmarks yet — enter a title and page number above to add" };
        _listBox.SelectionChanged += (_, _) =>
        {
            if (_listBox.SelectedItem is BookmarkRowItem bm)
            {
                _titleBox.Text = bm.Title;
                if (bm.PageIndex >= 0) _pageBox.Text = (bm.PageIndex + 1).ToString(CultureInfo.InvariantCulture);
                _shownPage = _pageBox.Text;
            }
            SyncSelectionButtons();
        };
        _listBox.KeyDown += (_, e) => { if (e.Key == Key.Delete) { e.Handled = true; RemoveSelected(); } };
        ListBoxDragReorderBehavior.Attach(_listBox, _items);
        Grid.SetRow(_listBox, 1); grid.Children.Add(_listBox);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(grid));

        _updateBtn = DialogChrome.SmallButton("Change", (_, _) => UpdateSelected());
        _upBtn = DialogChrome.SmallButton("Move Up", (_, _) => MoveBlock(up: true));
        _downBtn = DialogChrome.SmallButton("Move Down", (_, _) => MoveBlock(up: false));
        _inBtn = DialogChrome.SmallButton("Indent", (_, _) => Shift(1));
        _inBtn.ToolTip = "Puts it below the bookmark above it";
        _outBtn = DialogChrome.SmallButton("Outdent", (_, _) => Shift(-1));
        _outBtn.ToolTip = "Takes it out of the bookmark it stands below";
        _remBtn = DialogChrome.SmallButton("Remove", (_, _) => RemoveSelected());
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var saveBtn = DialogChrome.PrimaryButton("Save Bookmarks", (_, _) => DialogResult = true);
        shell.SetFooter([_updateBtn, _upBtn, _downBtn, _inBtn, _outBtn, _remBtn], [cancelBtn, saveBtn]);
        _items.CollectionChanged += (_, e) => { if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move) Dispatcher.BeginInvoke(Tidy); };
        SyncSelectionButtons();
    }

    private void SyncSelectionButtons()
    {
        int i = _listBox.SelectedIndex;
        bool hasSel = i >= 0 && i < _items.Count;
        _updateBtn.IsEnabled = hasSel;
        _upBtn.IsEnabled = hasSel && Before(i) >= 0;
        _downBtn.IsEnabled = hasSel && End(i) is var end && end < _items.Count && _items[end].Level == _items[i].Level;
        _inBtn.IsEnabled = hasSel && i > 0 && _items[i].Level <= _items[i - 1].Level;
        _outBtn.IsEnabled = hasSel && _items[i].Level > 0;
        _remBtn.IsEnabled = hasSel;
    }

    /// <summary>The first line after a bookmark and all below it.</summary>
    private int End(int i)
    {
        int end = i + 1;
        while (end < _items.Count && _items[end].Level > _items[i].Level) end++;
        return end;
    }

    /// <summary>The bookmark before it on the same level, or -1.</summary>
    private int Before(int i)
    {
        int b = i - 1;
        while (b >= 0 && _items[b].Level > _items[i].Level) b--;
        return b >= 0 && _items[b].Level == _items[i].Level ? b : -1;
    }

    private void MoveBlock(bool up)
    {
        int i = _listBox.SelectedIndex;
        if (i < 0) return;
        // Moving down is the next one moving up
        int first = up ? Before(i) : i, second = up ? i : End(i);
        if (first < 0 || second >= _items.Count || _items[second].Level != _items[first].Level) return;
        int count = End(second) - second, above = second - first;
        for (int k = 0; k < count; k++) _items.Move(second + k, first + k);
        _listBox.SelectedIndex = up ? first : i + (count > 0 ? count : above);
        SyncSelectionButtons();
    }

    private void Shift(int by)
    {
        int i = _listBox.SelectedIndex;
        if (i < 0) return;
        for (int k = i, end = End(i); k < end; k++) _items[k] = _items[k] with { Level = _items[k].Level + by };
        Tidy();
        _listBox.SelectedIndex = i;
        SyncSelectionButtons();
    }

    /// <summary>After dragging one may stand deeper than one step below the line above it.</summary>
    private void Tidy()
    {
        int chosen = _listBox.SelectedIndex;
        for (int i = 0; i < _items.Count; i++)
        {
            int most = i == 0 ? 0 : _items[i - 1].Level + 1;
            if (_items[i].Level > most) _items[i] = _items[i] with { Level = most };
        }
        if (_listBox.SelectedIndex != chosen) _listBox.SelectedIndex = chosen;
    }

    private void AddItem()
    {
        string title = _titleBox.Text.Trim();
        if (string.IsNullOrEmpty(title)) return;
        if (Entries.StopAtWrong(_pageBox)) return;
        int pg = Entries.TryWhole(_pageBox.Text, out int n) ? Math.Clamp(n, 1, _totalPages) : 1;
        // Below the chosen one, on its level; without a choice at the end
        int after = _listBox.SelectedIndex, at = after < 0 ? _items.Count : End(after);
        _items.Insert(at, new BookmarkRowItem(title, pg - 1, after < 0 ? 0 : _items[after].Level));
        _listBox.SelectedIndex = at;
        _titleBox.Text = $"Section {_items.Count + 1}";
        SyncSelectionButtons();
    }

    private void UpdateSelected()
    {
        int i = _listBox.SelectedIndex;
        if (i < 0 || i >= _items.Count) return;
        string title = _titleBox.Text.Trim();
        if (string.IsNullOrEmpty(title)) return;
        if (Entries.StopAtWrong(_pageBox)) return;
        int pg = Entries.TryWhole(_pageBox.Text, out int n) ? Math.Clamp(n, 1, _totalPages) : 1;
        _items[i] = _pageBox.Text == _shownPage ? _items[i] with { Title = title } : _items[i] with { Title = title, PageIndex = pg - 1, NewTarget = true };
        _listBox.SelectedIndex = i;
        SyncSelectionButtons();
    }

    private void RemoveSelected()
    {
        int i = _listBox.SelectedIndex;
        if (i < 0) return;
        // Those below it stay, one step further out
        for (int k = i + 1, end = End(i); k < end; k++) _items[k] = _items[k] with { Level = _items[k].Level - 1 };
        _items.RemoveAt(i);
        if (_items.Count > 0) _listBox.SelectedIndex = Math.Min(i, _items.Count - 1);
        SyncSelectionButtons();
    }
}

// ===========================================================================
// 5. Manage Clickable Hyperlinks Dialog (Placement Position + Update + Test/Jump)
// ===========================================================================
public sealed class ManageLinksDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly int _pageIndex;
    private readonly PdfRect? _selectedTextRect;
    private byte[] _workingBytes;
    private readonly ObservableCollection<PdfPageLinkInfo> _links = [];
    private readonly ListBox _listBox;
    private readonly RadioButton _rbUrl = new() { GroupName = "LinkKindV3", IsChecked = true };
    private readonly RadioButton _rbPage = new() { GroupName = "LinkKindV3" };
    private readonly TextBox _urlBox = new() { Text = "https://", Height = 28, Padding = new Thickness(9, 3, 9, 3), FontSize = 11.8 };
    private readonly TextBox _targetPgBox = new() { Text = "1", Width = 80, Height = 28, Padding = new Thickness(8, 3, 8, 3), HorizontalAlignment = HorizontalAlignment.Left, FontSize = 11.8 };
    private readonly ComboBox _posCombo = new() { Height = 28, FontSize = 11.6, Margin = new Thickness(0, 0, 0, 8) };
    private readonly ToggleButton _swBorder;
    private readonly PlaceOnPage _place;
    private readonly int _presets;
    private Rect _drawn;
    private readonly Button _updateLinkBtn;
    private readonly Button _testLinkBtn;
    private readonly Button _delBtn;

    public byte[]? UpdatedPdfBytes { get; private set; }
    public int? JumpToPageRequested { get; private set; }

    public ManageLinksDialog(PdfEngine engine, int pageIndex, PdfRect? selectedTextRect = null, string? selectedTextPreview = null)
    {
        _engine = engine;
        _pageIndex = Math.Clamp(pageIndex, 0, Math.Max(0, engine.PageCount - 1));
        _selectedTextRect = selectedTextRect;
        _workingBytes = engine.RawBytes;

        var shell = DialogChrome.CreateStudioShell(this, $"Links — Page {_pageIndex + 1}", 820, 540, resizable: true, minWidth: 660, minHeight: 450, iconKey: "link");
        var panes = DialogChrome.CreateMasterDetail(rightWidth: 360);
        shell.Workspace.Children.Add(panes.Root);

        // Left: Existing Links on Page
        var leftDock = new DockPanel { Margin = new Thickness(14, 12, 14, 12) };
        var eb = DialogChrome.Eyebrow($"Existing Links on Page {_pageIndex + 1}", 0, 8);
        DockPanel.SetDock(eb, Dock.Top);
        leftDock.Children.Add(eb);

        _listBox = new ListBox { ItemsSource = _links, DisplayMemberPath = nameof(PdfPageLinkInfo.TargetLabel), Tag = "No clickable links on this page yet" };
        _listBox.SelectionChanged += (_, _) => PopulateFromSelected();
        _listBox.MaxHeight = 130;
        DockPanel.SetDock(_listBox, Dock.Top);
        leftDock.Children.Add(_listBox);
        var where = DialogChrome.FieldLabel("Draw a frame on the page, or choose a place at the right");
        where.Margin = new Thickness(0, 12, 0, 6); where.TextWrapping = TextWrapping.Wrap;
        DockPanel.SetDock(where, Dock.Top);
        leftDock.Children.Add(where);
        _place = new PlaceOnPage(engine);
        _place.Drawn += r => { _drawn = r; if (_posCombo.Items.Count == _presets) _posCombo.Items.Add("Where I drew the frame"); _posCombo.SelectedIndex = _presets; ShowPlace(); };
        leftDock.Children.Add(_place);
        panes.LeftPane.Child = leftDock;

        // Right: Add / Edit Link Controls
        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Link", 0, 8));
        if (!string.IsNullOrWhiteSpace(selectedTextPreview))
        {
            sp.Children.Add(DialogChrome.DiagnosticStrip($"Selected text: \"{selectedTextPreview.Trim()}\"", "info", topMargin: 0));
            sp.Children.Add(new Border { Height = 6 });
        }

        sp.Children.Add(DialogChrome.OptionTile(_rbUrl, "Web page or e-mail", "https:// or mailto:", extraContent: _urlBox, bottomMargin: 6));
        sp.Children.Add(DialogChrome.OptionTile(_rbPage, $"Page in this PDF (1–{engine.PageCount})", "Alt+Left goes back", extraContent: _targetPgBox.NumberOnly(1, engine.PageCount, whole: true, counts: () => _rbPage.IsChecked == true), bottomMargin: 8));

        sp.Children.Add(DialogChrome.FieldLabel("Where on the page"));
        if (_selectedTextRect is not null)
            _posCombo.Items.Add($"Selected Text ({(selectedTextPreview?.Trim() ?? "Selection")})");
        _posCombo.Items.Add("Top");
        _posCombo.Items.Add("Middle");
        _posCombo.Items.Add("Bottom");
        _posCombo.Items.Add("Bottom Right Corner");
        _presets = _posCombo.Items.Count;
        _posCombo.SelectedIndex = 0;
        _posCombo.SelectionChanged += (_, _) => ShowPlace();
        sp.Children.Add(_posCombo);

        sp.Children.Add(DialogChrome.ToggleSwitchRow("Draw a blue border", true, _ => ShowPlace(), out _swBorder));

        var btnRow = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        btnRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var addBtn = DialogChrome.PrimaryButton("+ Add Link", (_, _) => AddLink(), isDefault: false);
        _updateLinkBtn = DialogChrome.SecondaryButton("Change Selected", (_, _) => UpdateSelectedLink());
        _updateLinkBtn.IsEnabled = false;
        Grid.SetColumn(addBtn, 0); Grid.SetColumn(_updateLinkBtn, 2);
        btnRow.Children.Add(addBtn); btnRow.Children.Add(_updateLinkBtn);
        sp.Children.Add(btnRow);

        panes.RightPane.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = sp };

        _testLinkBtn = DialogChrome.SmallButton("Try It", (_, _) => TestSelectedLink()); _testLinkBtn.IsEnabled = false;
        _delBtn = DialogChrome.SmallButton("Delete Selected Link", (_, _) => DeleteSelected()); _delBtn.IsEnabled = false;
        var doneBtn = DialogChrome.PrimaryButton("Done", (_, _) => DialogResult = UpdatedPdfBytes is not null);
        doneBtn.IsCancel = true;
        shell.SetFooter([_testLinkBtn, _delBtn], [doneBtn]);

        ReloadLinks();
    }

    public static string ValidateAndNormalizeExternalUrl(string rawUrl)
    {
        string trimmed = (rawUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new ArgumentException("URL cannot be empty.");

        bool hasExplicitScheme = System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^[a-zA-Z][a-zA-Z0-9+.-]*:");
        if (!hasExplicitScheme)
            trimmed = "https://" + trimmed;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
            throw new ArgumentException("Invalid URL syntax.");

        string scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https" or "mailto"))
            throw new ArgumentException($"Unsupported or unsafe URL scheme '{uri.Scheme}:'. Only http, https, and mailto links are allowed.");

        return uri.AbsoluteUri;
    }

    public static bool ConfirmOpenExternalLink(Window? owner, string normalizedUrl)
    {
        System.Windows.MessageBoxResult res = owner is not null
            ? MessageBox.Show(owner, $"Open this external link in your browser?\n\n{normalizedUrl}", "Open External Link", MessageBoxButton.YesNo, MessageBoxImage.Question)
            : MessageBox.Show($"Open this external link in your browser?\n\n{normalizedUrl}", "Open External Link", MessageBoxButton.YesNo, MessageBoxImage.Question);
        return res == System.Windows.MessageBoxResult.Yes;
    }

    private void PopulateFromSelected()
    {
        bool hasSel = _listBox.SelectedItem is PdfPageLinkInfo;
        _updateLinkBtn.IsEnabled = hasSel;
        _testLinkBtn.IsEnabled = hasSel;
        _delBtn.IsEnabled = hasSel;
        if (_listBox.SelectedItem is PdfPageLinkInfo l)
        {
            if (l.IsExternalUrl) { _rbUrl.IsChecked = true; _urlBox.Text = l.Url ?? "https://"; }
            else { _rbPage.IsChecked = true; _targetPgBox.Text = (Math.Max(0, l.TargetPageIndex) + 1).ToString(CultureInfo.InvariantCulture); }
        }
    }

    private void ReloadLinks()
    {
        _links.Clear();
        try
        {
            foreach (PdfPageLinkInfo l in PdfOperations.ListPageLinks(_workingBytes, _engine.OpenedPassword, _pageIndex))
                _links.Add(l);
        }
        catch (Exception ex) { AppLogger.Warn("Links", "Could not list page links", ex.Message); }
        PopulateFromSelected();
        ShowPlace();
    }

    private void ShowPlace()
    {
        if (_swBorder is null) return;
        byte[] now = _workingBytes;
        string? password = _engine.OpenedPassword;
        bool border = _swBorder.IsChecked == true;
        PdfRect at = ResolvePlacementRect();
        _place.Show(_pageIndex, _engine.PdfToSeen(_pageIndex, at), _ =>
        {
            byte[] page = PdfOperations.ExtractPages(now, password, [_pageIndex]);
            return border ? PdfOperations.AddPageLink(page, null, 0, at, "https://example.com", -1, true) : page;
        });
    }

    internal void ChoosePlace(int index) => _posCombo.SelectedIndex = index;
    internal PdfRect ResolvePlacementRect()
    {
        if (_posCombo.SelectedIndex == _presets) return _engine.SeenToPdf(_pageIndex, _drawn);
        if (_selectedTextRect is PdfRect sel && _posCombo.SelectedIndex == 0) return sel;
        PdfPageSize sz = _engine.PageSizes[_pageIndex];
        double mX = Math.Min(48.0, sz.WidthPt * 0.1), mY = Math.Min(42.0, sz.HeightPt * 0.08);
        double stripH = Math.Min(26.0, Math.Max(14.0, sz.HeightPt - mY * 2.0));
        double brW = Math.Min(174.0, Math.Max(32.0, sz.WidthPt - mX * 2.0));
        int presetIdx = _selectedTextRect is not null ? _posCombo.SelectedIndex - 1 : _posCombo.SelectedIndex;
        PdfRect seen = presetIdx switch
        {
            0 => new PdfRect(mX, sz.HeightPt - mY, Math.Max(mX + 20.0, sz.WidthPt - mX), Math.Max(mY, sz.HeightPt - mY - stripH)),
            1 => new PdfRect(sz.WidthPt * 0.25, sz.HeightPt * 0.54, sz.WidthPt * 0.75, sz.HeightPt * 0.48),
            3 => new PdfRect(Math.Max(mX, sz.WidthPt - mX - brW), mY + stripH, Math.Max(mX + 20.0, sz.WidthPt - mX), mY),
            _ => new PdfRect(mX, mY + stripH, Math.Max(mX + 20.0, sz.WidthPt - mX), mY)
        };
        return _engine.SeenToPdf(_pageIndex, seen.Left, seen.Bottom, seen.Right - seen.Left, seen.Top - seen.Bottom);
    }

    private void AddLink()
    {
        try
        {
            string? url = _rbUrl.IsChecked == true ? ValidateAndNormalizeExternalUrl(_urlBox.Text) : null;
            if (Entries.StopAtWrong(_targetPgBox)) return;
            int targetPg = _rbPage.IsChecked == true && Entries.TryWhole(_targetPgBox.Text, out int p) ? Math.Clamp(p, 1, _engine.PageCount) - 1 : -1;
            _workingBytes = PdfOperations.AddPageLink(_workingBytes, _engine.OpenedPassword, _pageIndex, ResolvePlacementRect(), url, targetPg, _swBorder.IsChecked == true);
            UpdatedPdfBytes = _workingBytes;
            ReloadLinks();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Plain(), "Add Link", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void UpdateSelectedLink()
    {
        if (_listBox.SelectedItem is not PdfPageLinkInfo link) return;
        try
        {
            string? url = _rbUrl.IsChecked == true ? ValidateAndNormalizeExternalUrl(_urlBox.Text) : null;
            if (Entries.StopAtWrong(_targetPgBox)) return;
            int targetPg = _rbPage.IsChecked == true && Entries.TryWhole(_targetPgBox.Text, out int p) ? Math.Clamp(p, 1, _engine.PageCount) - 1 : -1;
            _workingBytes = PdfOperations.UpdatePageLink(_workingBytes, _engine.OpenedPassword, _pageIndex, link.Index, url, targetPg, _swBorder.IsChecked == true);
            UpdatedPdfBytes = _workingBytes;
            ReloadLinks();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Plain(), "Update Link", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void TestSelectedLink()
    {
        if (_listBox.SelectedItem is not PdfPageLinkInfo l) return;
        try
        {
            if (l.IsExternalUrl && !string.IsNullOrWhiteSpace(l.Url))
            {
                string safeUrl = ValidateAndNormalizeExternalUrl(l.Url);
                if (!ConfirmOpenExternalLink(this, safeUrl)) return;
                Outside.Start(new System.Diagnostics.ProcessStartInfo(safeUrl) { UseShellExecute = true });
            }
            else if (l.TargetPageIndex >= 0 && l.TargetPageIndex < _engine.PageCount)
            {
                JumpToPageRequested = l.TargetPageIndex + 1;
                Close();
            }
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Plain(), "Open Link", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void DeleteSelected()
    {
        if (_listBox.SelectedItem is not PdfPageLinkInfo link) return;
        try
        {
            _workingBytes = PdfOperations.DeletePageLink(_workingBytes, _engine.OpenedPassword, _pageIndex, link.Index);
            UpdatedPdfBytes = _workingBytes;
            ReloadLinks();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Plain(), "Delete Link", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
}

// ===========================================================================
// 6. Interactive Fillable Form & Signature Field Designer (Target Page, Position & Options)
// ===========================================================================
public sealed class FormDesignerDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly int _pageIndex;
    private readonly ObservableCollection<FormFieldDesignSpec> _queued = [];
    private readonly ListBox _queueList;
    private readonly ComboBox _typeCombo;
    private readonly TextBox _nameBox;
    private readonly TextBox _tipBox;
    private readonly TextBox _optsBox;
    private readonly TextBox _pageBox;
    private readonly ComboBox _posCombo;
    private readonly PlaceOnPage _place;
    private Rect _drawn;

    public List<FormFieldDesignSpec> DesignedFields => [.. _queued];

    public FormDesignerDialog(PdfEngine engine, int currentPage1Based)
    {
        _engine = engine;
        _pageIndex = Math.Clamp(currentPage1Based - 1, 0, Math.Max(0, engine.PageCount - 1));

        var shell = DialogChrome.CreateStudioShell(this, $"Form Fields — Page {_pageIndex + 1}", 880, 580, resizable: true, minWidth: 720, minHeight: 480, iconKey: "form");
        var panes = DialogChrome.CreateSplitInspector(leftWidth: 380);
        shell.Workspace.Children.Add(panes.Root);

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Add Form Field", 0, 8));
        sp.Children.Add(DialogChrome.FieldLabel("Field Type"));
        _typeCombo = new ComboBox { Height = 28, FontSize = 11.8, Margin = new Thickness(0, 0, 0, 8) };
        foreach ((FormDesignerFieldType t, string name) in new[]
                 {
                     (FormDesignerFieldType.Text, "Text"), (FormDesignerFieldType.MultilineText, "Text with several lines"), (FormDesignerFieldType.CheckBox, "Tick box"),
                     (FormDesignerFieldType.Dropdown, "List to choose from"), (FormDesignerFieldType.RadioGroup, "Buttons, one of several"), (FormDesignerFieldType.DateField, "Date"),
                     (FormDesignerFieldType.SignatureBox, "Signature")
                 }) _typeCombo.Items.Add(new ComboBoxItem { Content = name, Tag = t });
        _typeCombo.SelectedIndex = 0;
        sp.Children.Add(_typeCombo);

        sp.Children.Add(DialogChrome.FieldLabel("Field Name"));
        _nameBox = new TextBox { Text = "Field_1", Height = 28, Padding = new Thickness(9, 3, 9, 3), FontSize = 11.8, Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(_nameBox);

        sp.Children.Add(DialogChrome.FieldLabel("Text shown in it"));
        _tipBox = new TextBox { Text = "Enter value", Height = 28, Padding = new Thickness(9, 3, 9, 3), FontSize = 11.8, Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(_tipBox);

        var choices = new StackPanel();
        choices.Children.Add(DialogChrome.FieldLabel("Choices (separate with commas)"));
        _optsBox = new TextBox { Text = "Option 1, Option 2, Option 3", Height = 28, Padding = new Thickness(9, 3, 9, 3), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 8) };
        choices.Children.Add(_optsBox);
        sp.Children.Add(choices);
        void ShowChoices() => choices.Visibility = _typeCombo.SelectedItem is ComboBoxItem { Tag: FormDesignerFieldType.Dropdown or FormDesignerFieldType.RadioGroup } ? Visibility.Visible : Visibility.Collapsed;
        _typeCombo.SelectionChanged += (_, _) => ShowChoices();
        ShowChoices();

        var locGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        locGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        locGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        locGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var pgCol = new StackPanel();
        pgCol.Children.Add(DialogChrome.FieldLabel($"Page (1–{engine.PageCount})"));
        _pageBox = new TextBox { Text = (_pageIndex + 1).ToString(CultureInfo.InvariantCulture), Height = 28, Padding = new Thickness(8, 3, 8, 3), FontSize = 11.8 };
        pgCol.Children.Add(_pageBox.NumberOnly(1, engine.PageCount, whole: true));
        Grid.SetColumn(pgCol, 0);

        var posCol = new StackPanel();
        posCol.Children.Add(DialogChrome.FieldLabel("Position"));
        _posCombo = new ComboBox { Height = 28, FontSize = 11.6 };
        foreach (string pos in new[] { "Bottom Left", "Bottom Center", "Bottom Right", "Middle Left", "Middle Right", "Top Right" })
            _posCombo.Items.Add(pos);
        _posCombo.SelectedIndex = 0;
        posCol.Children.Add(_posCombo);
        Grid.SetColumn(posCol, 2);
        locGrid.Children.Add(pgCol); locGrid.Children.Add(posCol);
        sp.Children.Add(locGrid);

        var addBtn = DialogChrome.PrimaryButton("+ Add Field", (_, _) => QueueSingleField(), isDefault: false);
        addBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        sp.Children.Add(addBtn);

        sp.Children.Add(DialogChrome.HairlineDivider(12, 10));
        sp.Children.Add(DialogChrome.Eyebrow("Signature boxes", 0, 6));
        var p2Btn = DialogChrome.SmallButton("+ Client & Auditor (2 boxes)", (_, _) => AddSignaturePreset(twoBoxes: true));
        p2Btn.HorizontalAlignment = HorizontalAlignment.Stretch; p2Btn.Margin = new Thickness(0, 0, 0, 6);
        var p3Btn = DialogChrome.SmallButton("+ 2 Directors & Auditor (3 boxes)", (_, _) => AddSignaturePreset(twoBoxes: false));
        p3Btn.HorizontalAlignment = HorizontalAlignment.Stretch;
        sp.Children.Add(p2Btn); sp.Children.Add(p3Btn);
        panes.LeftPane.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = sp };

        var rightDock = new DockPanel { Margin = new Thickness(14, 12, 14, 12) };
        var eb = DialogChrome.Eyebrow("Fields to add", 0, 8);
        DockPanel.SetDock(eb, Dock.Top);
        rightDock.Children.Add(eb);
        _queueList = new ListBox { ItemsSource = _queued, DisplayMemberPath = nameof(FormFieldDesignSpec.FieldName), Tag = "Add a field on the left" };
        _queueList.MaxHeight = 120;
        DockPanel.SetDock(_queueList, Dock.Top);
        rightDock.Children.Add(_queueList);
        var where = DialogChrome.FieldLabel("Draw a frame on the page, or choose a position at the left");
        where.Margin = new Thickness(0, 12, 0, 6); where.TextWrapping = TextWrapping.Wrap;
        DockPanel.SetDock(where, Dock.Top);
        rightDock.Children.Add(where);
        _place = new PlaceOnPage(engine);
        _place.Drawn += r => { _drawn = r; if (_posCombo.Items.Count == 6) _posCombo.Items.Add("Where I drew the frame"); _posCombo.SelectedIndex = 6; ShowPlace(); };
        rightDock.Children.Add(_place);
        panes.RightPane.Child = rightDock;
        _typeCombo.SelectionChanged += (_, _) => ShowPlace();
        _posCombo.SelectionChanged += (_, _) => ShowPlace();
        foreach (TextBox box in new[] { _pageBox, _tipBox, _optsBox }) box.TextChanged += (_, _) => ShowPlace();
        _queued.CollectionChanged += (_, _) => ShowPlace();
        ShowPlace();

        var remBtn = DialogChrome.SmallButton("Remove Selected", (_, _) => { if (_queueList.SelectedIndex >= 0) _queued.RemoveAt(_queueList.SelectedIndex); });
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Add to the PDF", (_, _) => DialogResult = _queued.Count > 0);
        shell.SetFooter([remBtn], [cancelBtn, okBtn]);
    }

    private int ParseTargetPageIndex()
        => Entries.TryWhole(_pageBox.Text, out int p) ? Math.Clamp(p - 1, 0, Math.Max(0, _engine.PageCount - 1)) : _pageIndex;

    private string MakeUniqueName(string baseName)
    {
        string clean = string.IsNullOrWhiteSpace(baseName) ? "Field" : baseName.Trim();
        string cand = clean;
        int n = 2;
        while (_queued.Any(f => string.Equals(f.FieldName, cand, StringComparison.OrdinalIgnoreCase)))
            cand = $"{clean}_{n++}";
        return cand;
    }

    internal void QueueCurrentField(int place = 0)
    {
        _posCombo.SelectedIndex = place;
        QueueSingleField();
    }
    internal void QueueSignatureBoxes(bool two) => AddSignaturePreset(two);

    private void QueueSingleField() => _queued.Add(FieldNow());

    // The fields so far and the one being set up, as they will look
    private void ShowPlace()
    {
        FormFieldDesignSpec next = FieldNow();
        FormFieldDesignSpec[] shown = [.. _queued.Append(next).Where(f => f.PageIndex == next.PageIndex).Select(f => f with { PageIndex = 0 })];
        _place.Show(next.PageIndex, _engine.PdfToSeen(next.PageIndex, next.Rect), page => PdfFormService.AddFormFieldsToPdf(page, null, shown));
    }

    private FormFieldDesignSpec FieldNow()
    {
        int pgIdx = ParseTargetPageIndex();
        PdfPageSize sz = _engine.PageSizes[pgIdx];
        FormDesignerFieldType kind = _typeCombo.SelectedItem is ComboBoxItem { Tag: FormDesignerFieldType ft } ? ft : FormDesignerFieldType.Text;
        double h = Math.Min(Math.Max(10, sz.HeightPt * 0.4), kind == FormDesignerFieldType.SignatureBox ? 56 : kind == FormDesignerFieldType.MultilineText ? 64 : 24);
        double w = Math.Min(Math.Max(14, sz.WidthPt - 16), kind == FormDesignerFieldType.CheckBox ? 18 : 200);
        double m = 48.0;
        double stackOff = _queued.Count(q => q.PageIndex == pgIdx) * (h + 6);
        (double left, double bottom) = _posCombo.SelectedIndex switch
        {
            1 => ((sz.WidthPt - w) * 0.5, m + stackOff),
            2 => (Math.Max(m, sz.WidthPt - m - w), m + stackOff),
            3 => (m, Math.Max(m, sz.HeightPt * 0.5 - stackOff)),
            4 => (Math.Max(m, sz.WidthPt - m - w), Math.Max(m, sz.HeightPt * 0.5 - stackOff)),
            5 => (Math.Max(m, sz.WidthPt - m - w), Math.Max(m, sz.HeightPt - m - h - stackOff)),
            _ => (m, m + stackOff)
        };
        bottom = Math.Clamp(bottom, 6, Math.Max(6, sz.HeightPt - h - 6));
        string[]? opts = kind is FormDesignerFieldType.Dropdown or FormDesignerFieldType.RadioGroup
            ? _optsBox.Text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;
        PdfRect at = _posCombo.SelectedIndex == 6 ? _engine.SeenToPdf(pgIdx, _drawn) : _engine.SeenToPdf(pgIdx, left, bottom, w, h);
        return new FormFieldDesignSpec(kind, MakeUniqueName(_nameBox.Text), _tipBox.Text.Trim(), pgIdx, at, DropdownOptions: opts);
    }

    private void AddSignaturePreset(bool twoBoxes)
    {
        int pgIdx = ParseTargetPageIndex();
        PdfPageSize sz = _engine.PageSizes[pgIdx];
        double margin = 48, h = 58;
        if (twoBoxes)
        {
            double gap = 24, boxW = Math.Min(220, (sz.WidthPt - margin * 2 - gap) * 0.5);
            _queued.Add(new FormFieldDesignSpec(FormDesignerFieldType.SignatureBox, MakeUniqueName("Primary_Signatory_DSC"), "Primary Signatory", pgIdx, _engine.SeenToPdf(pgIdx, margin, margin, boxW, h)));
            _queued.Add(new FormFieldDesignSpec(FormDesignerFieldType.SignatureBox, MakeUniqueName("Authorized_Reviewer_DSC"), "Authorized Signatory / Reviewer", pgIdx, _engine.SeenToPdf(pgIdx, sz.WidthPt - margin - boxW, margin, boxW, h)));
        }
        else
        {
            double gap = 14, boxW = Math.Min(160, (sz.WidthPt - margin * 2 - gap * 2) / 3.0);
            _queued.Add(new FormFieldDesignSpec(FormDesignerFieldType.SignatureBox, MakeUniqueName("Signatory_1_DSC"), "Signatory 1", pgIdx, _engine.SeenToPdf(pgIdx, margin, margin, boxW, h)));
            _queued.Add(new FormFieldDesignSpec(FormDesignerFieldType.SignatureBox, MakeUniqueName("Signatory_2_DSC"), "Signatory 2", pgIdx, _engine.SeenToPdf(pgIdx, margin + boxW + gap, margin, boxW, h)));
            _queued.Add(new FormFieldDesignSpec(FormDesignerFieldType.SignatureBox, MakeUniqueName("Authorized_Reviewer_DSC"), "Authorized Reviewer", pgIdx, _engine.SeenToPdf(pgIdx, sz.WidthPt - margin - boxW, margin, boxW, h)));
        }
    }
}

// ===========================================================================
// 7. Native Dynamic XFA Form Editor Dialog (+ Live Field Filter Search)
// ===========================================================================
public sealed class XfaFormEditorDialog : FluentWindow
{
    private readonly Dictionary<string, Func<string>> _getters = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string SearchKey, FrameworkElement Row)> _fieldRows = [];

    public XfaSaveAction SelectedAction { get; private set; } = XfaSaveAction.Cancel;
    public Dictionary<string, string> UpdatedValues { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    public XfaFormEditorDialog(XfaFormInfo formInfo, string fileName)
    {
        var shell = DialogChrome.CreateStudioShell(this, $"Fill In Form — {fileName}", 780, 600, resizable: true, minWidth: 620, minHeight: 460, iconKey: "form");

        var bodyGrid = new Grid();
        bodyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bodyGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var topSp = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        topSp.Children.Add(DialogChrome.DiagnosticStrip($"{formInfo.Fields.Count} fields. Fill them in here, or turn the form into a normal PDF", "info", topMargin: 0));
        var filterRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var fLbl = DialogChrome.FieldLabel("Filter fields:", 0);
        fLbl.VerticalAlignment = VerticalAlignment.Center; fLbl.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(fLbl, Dock.Left);
        var filterBox = new TextBox { Height = 28, Padding = new Thickness(9, 3, 9, 3), FontSize = 11.8, ToolTip = "Type any field name or caption to filter" };
        filterRow.Children.Add(fLbl); filterRow.Children.Add(filterBox);
        topSp.Children.Add(filterRow);
        Grid.SetRow(topSp, 0);
        bodyGrid.Children.Add(topSp);

        var fieldsSp = new StackPanel();
        foreach (XfaFieldInfo f in formInfo.Fields)
        {
            string caption = string.IsNullOrWhiteSpace(f.Caption) ? f.Name : f.Caption;
            var rowPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            if (f.Kind == XfaFieldKind.CheckBox)
            {
                var cb = new CheckBox { Content = caption, IsChecked = f.Value is "1" or "true" or "Yes", Margin = new Thickness(0, 2, 0, 2) };
                _getters[f.Key] = () => cb.IsChecked == true ? f.OnValue : f.OffValue;
                rowPanel.Children.Add(cb);
            }
            else
            {
                rowPanel.Children.Add(DialogChrome.FieldLabel(caption));
                if (f.Kind is XfaFieldKind.ChoiceList or XfaFieldKind.RadioGroup && f.Options is { Count: > 0 })
                {
                    var cmb = new ComboBox { Height = 30, FontSize = 12 };
                    foreach (string o in f.Options) cmb.Items.Add(o);
                    cmb.SelectedItem = f.Value;
                    _getters[f.Key] = () => cmb.SelectedItem?.ToString() ?? string.Empty;
                    rowPanel.Children.Add(cmb);
                }
                else
                {
                    var tb = new TextBox { Text = f.Value ?? string.Empty, Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
                    _getters[f.Key] = () => tb.Text;
                    rowPanel.Children.Add(tb);
                }
            }
            _fieldRows.Add(($"{caption} {f.Name} {f.Key}", rowPanel));
            fieldsSp.Children.Add(rowPanel);
        }

        filterBox.TextChanged += (_, _) =>
        {
            string q = filterBox.Text.Trim();
            foreach (var (key, row) in _fieldRows)
                row.Visibility = string.IsNullOrEmpty(q) || key.Contains(q, StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        };

        var scroller = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = fieldsSp };
        Grid.SetRow(scroller, 1);
        bodyGrid.Children.Add(scroller);
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(bodyGrid));

        void Collect()
        {
            UpdatedValues.Clear();
            foreach (var kv in _getters) UpdatedValues[kv.Key] = kv.Value();
        }

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { SelectedAction = XfaSaveAction.Cancel; DialogResult = false; }, isCancel: true);
        var flatBtn = DialogChrome.SecondaryButton("Save as Plain PDF", (_, _) => { Collect(); SelectedAction = XfaSaveAction.ConvertFlattenedPdf; DialogResult = true; });
        var editBtn = DialogChrome.SecondaryButton("Save as Fillable PDF", (_, _) => { Collect(); SelectedAction = XfaSaveAction.ConvertEditablePdf; DialogResult = true; });
        var saveBtn = DialogChrome.PrimaryButton("Save Form Data", (_, _) => { Collect(); SelectedAction = XfaSaveAction.SaveXfaXml; DialogResult = true; });
        shell.SetFooter([cancelBtn], [flatBtn, editBtn, saveBtn]);
    }
}
