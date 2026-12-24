using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Image = System.Windows.Controls.Image;
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using RadioButton = System.Windows.Controls.RadioButton;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using ToggleButton = System.Windows.Controls.Primitives.ToggleButton;

namespace KoraKagaz;

// ===========================================================================
// 2. Headers, Footers, Page Numbers & Bates Numbering Dialog
// ===========================================================================
public sealed class HeaderFooterDialog : FluentWindow
{
    private readonly int _totalPages;
    private readonly string _fileName;
    private readonly PdfEngine? _engine;
    private int _previewPageIndex;

    private readonly TextBox _hdrLeft, _hdrCenter, _hdrRight;
    private readonly TextBox _ftrLeft, _ftrCenter, _ftrRight;
    private readonly TextBox _rangeBox;
    private readonly TextBox _startPageBox;
    private readonly TextBox _batesPrefixBox;
    private readonly TextBox _batesStartBox;
    private readonly TextBox _batesDigitsBox;
    private readonly TextBox _fontSizeBox;
    private readonly TextBox _marginBox;
    private readonly ComboBox _colorCombo;
    private readonly TextBlock _livePreviewText;
    private readonly Image? _previewPageImg;
    private readonly Canvas? _previewOverlay;
    private readonly TextBlock? _previewPageCaption;

    public HeaderFooterOptions? ResultOptions { get; private set; }

    public HeaderFooterDialog(string fileName, int totalPages, PdfEngine? engine = null, int previewPageIndex = 0)
    {
        _fileName = fileName;
        _totalPages = totalPages;
        _engine = engine;
        _previewPageIndex = Math.Clamp(previewPageIndex, 0, Math.Max(0, totalPages - 1));

        Grid body = DialogChrome.CreateShell(this, "Headers, Footers & Bates Numbering", engine is not null ? 920 : 620, engine is not null ? 560 : null, resizable: engine is not null);
        var stack = new StackPanel();

        var presetRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        stack.Children.Add(presetRow);

        stack.Children.Add(new TextBlock
        {
            Text = "Tokens:  {page}   {total}   {bates}   {date}   {file}",
            FontSize = 11.5,
            Opacity = 0.72,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var slotGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        for (int c = 0; c < 3; c++) slotGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        slotGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        slotGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        TextBox MakeSlot(string title, string initial, int row, int col)
        {
            var sp = new StackPanel { Margin = new Thickness(col > 0 ? 6 : 0, 0, 0, 8) };
            sp.Children.Add(new TextBlock { Text = title, FontSize = 11.5, Opacity = 0.82, Margin = new Thickness(0, 0, 0, 3) });
            var tb = new TextBox { Text = initial };
            tb.TextChanged += (_, _) => UpdatePreview();
            sp.Children.Add(tb);
            Grid.SetRow(sp, row);
            Grid.SetColumn(sp, col);
            slotGrid.Children.Add(sp);
            return tb;
        }

        _hdrLeft = MakeSlot("Header Left", "", 0, 0);
        _hdrCenter = MakeSlot("Header Center", "", 0, 1);
        _hdrRight = MakeSlot("Header Right", "", 0, 2);
        _ftrLeft = MakeSlot("Footer Left", "", 1, 0);
        _ftrCenter = MakeSlot("Footer Center", "Page {page} of {total}", 1, 1);
        _ftrRight = MakeSlot("Footer Right", "", 1, 2);
        stack.Children.Add(slotGrid);

        void AddPreset(string label, Action apply)
        {
            var b = new Button { Content = label, Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5, Margin = new Thickness(0, 0, 6, 4) };
            b.Click += (_, _) => { apply(); UpdatePreview(); };
            presetRow.Children.Add(b);
        }
        AddPreset("Page X of Y (Bottom Center)", () => { ClearSlots(); _ftrCenter.Text = "Page {page} of {total}"; });
        AddPreset("Bates Annexure (Bottom Right)", () => { ClearSlots(); _ftrRight.Text = "{bates}"; _ftrLeft.Text = "Page {page} of {total}"; });
        AddPreset("Confidential + Page #", () => { ClearSlots(); _hdrCenter.Text = "CONFIDENTIAL"; _ftrLeft.Text = "{date}"; _ftrRight.Text = "Page {page} of {total}"; });

        var cfgGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        for (int c = 0; c < 4; c++) cfgGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cfgGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        cfgGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        TextBox MakeMini(string lbl, string val, int r, int c)
        {
            var sp = new StackPanel { Margin = new Thickness(c > 0 ? 6 : 0, 0, 0, 6) };
            sp.Children.Add(new TextBlock { Text = lbl, FontSize = 11.5, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 3) });
            var tb = new TextBox { Text = val };
            tb.TextChanged += (_, _) => UpdatePreview();
            sp.Children.Add(tb);
            Grid.SetRow(sp, r);
            Grid.SetColumn(sp, c);
            cfgGrid.Children.Add(sp);
            return tb;
        }

        _batesPrefixBox = MakeMini("Bates Prefix", "ANNEX-", 0, 0);
        _batesStartBox = MakeMini("Bates Start #", "1", 0, 1);
        _batesDigitsBox = MakeMini("Bates Digits", "4", 0, 2);
        _startPageBox = MakeMini("Start Page #", "1", 0, 3);

        _rangeBox = MakeMini("Pages (All or 2-end)", "All", 1, 0);
        _fontSizeBox = MakeMini("Font Size (pt)", "9.5", 1, 1);
        _marginBox = MakeMini("Margin (pt)", "24", 1, 2);

        var colSp = new StackPanel { Margin = new Thickness(6, 0, 0, 6) };
        colSp.Children.Add(new TextBlock { Text = "Color", FontSize = 11.5, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 3) });
        _colorCombo = new ComboBox();
        _colorCombo.Items.Add("Dark Gray");
        _colorCombo.Items.Add("Black");
        _colorCombo.Items.Add("Navy Blue");
        _colorCombo.Items.Add("Crimson Red");
        _colorCombo.SelectedIndex = 0;
        _colorCombo.SelectionChanged += (_, _) => UpdatePreview();
        colSp.Children.Add(_colorCombo);
        Grid.SetRow(colSp, 1);
        Grid.SetColumn(colSp, 3);
        cfgGrid.Children.Add(colSp);
        stack.Children.Add(cfgGrid);

        var prevCard = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 14)
        };
        prevCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        prevCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        _livePreviewText = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        prevCard.Child = _livePreviewText;
        stack.Children.Add(prevCard);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var okBtn = new Button { Content = "Apply to PDF", IsDefault = true, Padding = new Thickness(18, 6, 18, 6), FontWeight = FontWeights.SemiBold };
        okBtn.Click += (_, _) => Confirm();
        footer.Children.Add(cancelBtn);
        footer.Children.Add(okBtn);
        stack.Children.Add(footer);

        if (_engine is not null && _engine.PageCount > 0)
        {
            var split = new Grid();
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.22, GridUnitType.Star), MinWidth = 460 });
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.78, GridUnitType.Star), MinWidth = 280 });

            var rightCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(10) };
            rightCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
            rightCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
            var rDock = new DockPanel();
            var rHdr = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            _previewPageCaption = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(_previewPageCaption, Dock.Left);
            if (_engine.PageCount > 1)
            {
                var navSp = new StackPanel { Orientation = Orientation.Horizontal };
                var prevBtn = new Button { Content = "Prev", Padding = new Thickness(7, 2, 7, 2), FontSize = 11, Margin = new Thickness(0, 0, 4, 0) };
                var nextBtn = new Button { Content = "Next", Padding = new Thickness(7, 2, 7, 2), FontSize = 11 };
                prevBtn.Click += (_, _) => { _previewPageIndex = (_previewPageIndex - 1 + _engine.PageCount) % _engine.PageCount; RenderPageBackdrop(); UpdatePreview(); };
                nextBtn.Click += (_, _) => { _previewPageIndex = (_previewPageIndex + 1) % _engine.PageCount; RenderPageBackdrop(); UpdatePreview(); };
                navSp.Children.Add(prevBtn);
                navSp.Children.Add(nextBtn);
                DockPanel.SetDock(navSp, Dock.Right);
                rHdr.Children.Add(navSp);
            }
            rHdr.Children.Add(_previewPageCaption);
            DockPanel.SetDock(rHdr, Dock.Top);
            rDock.Children.Add(rHdr);

            _previewPageImg = new Image { Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(_previewPageImg, BitmapScalingMode.HighQuality);
            _previewOverlay = new Canvas { IsHitTestVisible = false };
            _previewPageImg.SizeChanged += (_, _) => UpdatePreview();
            var pageGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            pageGrid.Children.Add(_previewPageImg);
            pageGrid.Children.Add(_previewOverlay);
            rDock.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(235, 237, 242)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6),
                ClipToBounds = true,
                Child = pageGrid
            });
            rightCard.Child = rDock;

            Grid.SetColumn(stack, 0);
            Grid.SetColumn(rightCard, 2);
            split.Children.Add(stack);
            split.Children.Add(rightCard);
            body.Children.Add(split);
            Loaded += (_, _) => { RenderPageBackdrop(); UpdatePreview(); };
        }
        else
        {
            body.Children.Add(stack);
        }
        UpdatePreview();
    }

    private void RenderPageBackdrop()
    {
        if (_engine is null || _previewPageImg is null || _engine.PageCount <= 0) return;
        try
        {
            PdfPageSize sz = _engine.PageSizes[_previewPageIndex];
            double scHf = Math.Min(540.0 / Math.Max(1.0, sz.WidthPt), 700.0 / Math.Max(1.0, sz.HeightPt));
            int pxW = Math.Max(64, (int)Math.Round(sz.WidthPt * scHf));
            int pxH = Math.Max(64, (int)Math.Round(sz.HeightPt * scHf));
            _previewPageImg.Source = _engine.RenderPage(_previewPageIndex, pxW, pxH, rotationSteps: 0, dpi: 96, forPrint: true, lcdText: false);
        }
        catch (Exception ex) { AppLogger.Warn("PagePrep", "Header/Footer preview render fallback", ex.Message); }
    }

    private void ClearSlots()
    {
        _hdrLeft.Text = ""; _hdrCenter.Text = ""; _hdrRight.Text = "";
        _ftrLeft.Text = ""; _ftrCenter.Text = ""; _ftrRight.Text = "";
    }

    private Color GetSelectedColor() => _colorCombo.SelectedIndex switch
    {
        1 => Colors.Black,
        2 => Color.FromRgb(28, 66, 128),
        3 => Color.FromRgb(185, 38, 38),
        _ => Color.FromRgb(64, 68, 76)
    };

    private void UpdatePreview()
    {
        int startPg = int.TryParse(_startPageBox.Text.Trim(), out int sp) ? sp : 1;
        int bStart = int.TryParse(_batesStartBox.Text.Trim(), out int bs) ? bs : 1;
        int bDig = int.TryParse(_batesDigitsBox.Text.Trim(), out int bd) ? Math.Clamp(bd, 2, 10) : 4;
        float fontSz = float.TryParse(_fontSizeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fs) ? Math.Clamp(fs, 6f, 20f) : 9.5f;
        double marginPt = double.TryParse(_marginBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mg) ? Math.Clamp(mg, 10.0, 96.0) : 24.0;

        int seq = _previewPageIndex;
        try
        {
            List<int> tgt = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
            int idxInRange = tgt.IndexOf(_previewPageIndex);
            seq = idxInRange >= 0 ? idxInRange : 0;
        }
        catch { seq = 0; }

        int effPageNum = startPg + seq;
        string batesVal = $"{_batesPrefixBox.Text}{(bStart + seq).ToString(CultureInfo.InvariantCulture).PadLeft(bDig, '0')}";
        string dateStr = WindowsDateTime.FormatDate(DateTime.Now);

        string Fmt(string s) => PdfOperations.FormatHeaderFooterTemplate(s, effPageNum, _totalPages, batesVal, _fileName, dateStr);
        string hl = Fmt(_hdrLeft.Text), hc = Fmt(_hdrCenter.Text), hr = Fmt(_hdrRight.Text);
        string fl = Fmt(_ftrLeft.Text), fc = Fmt(_ftrCenter.Text), fr = Fmt(_ftrRight.Text);
        string hLine = string.Join("   |   ", new[] { hl, hc, hr }.Where(x => x.Length > 0));
        string fLine = string.Join("   |   ", new[] { fl, fc, fr }.Where(x => x.Length > 0));
        _livePreviewText.Text = $"Preview (Page {_previewPageIndex + 1}):\nHeader: {(hLine.Length > 0 ? hLine : "(none)")}\nFooter: {(fLine.Length > 0 ? fLine : "(none)")}";

        if (_previewPageCaption is not null)
            _previewPageCaption.Text = $"Live Page Preview ({_previewPageIndex + 1} / {_totalPages})";

        if (_engine is null || _previewPageImg is null || _previewOverlay is null) return;
        _previewOverlay.Children.Clear();
        double w = _previewPageImg.ActualWidth;
        double h = _previewPageImg.ActualHeight;
        if (w < 20 || h < 20) return;
        _previewOverlay.Width = w;
        _previewOverlay.Height = h;

        PdfPageSize sz = _engine.PageSizes[Math.Clamp(_previewPageIndex, 0, _engine.PageCount - 1)];
        double scale = w / Math.Max(1.0, sz.WidthPt);
        double mPx = marginPt * scale;
        double fPx = Math.Max(6.5, fontSz * scale * 1.15);
        var brush = new SolidColorBrush(GetSelectedColor());

        var guideBrush = new SolidColorBrush(Color.FromArgb(65, 220, 38, 56));
        _previewOverlay.Children.Add(new Line { X1 = 0, X2 = w, Y1 = mPx, Y2 = mPx, Stroke = guideBrush, StrokeDashArray = new DoubleCollection([3, 3]), StrokeThickness = 0.8 });
        _previewOverlay.Children.Add(new Line { X1 = 0, X2 = w, Y1 = h - mPx, Y2 = h - mPx, Stroke = guideBrush, StrokeDashArray = new DoubleCollection([3, 3]), StrokeThickness = 0.8 });

        void DrawSlot(string txt, bool isHeader, int align)
        {
            if (string.IsNullOrEmpty(txt)) return;
            var tb = new TextBlock { Text = txt, FontSize = fPx, Foreground = brush, FontFamily = new FontFamily("Segoe UI") };
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double tw = tb.DesiredSize.Width, th = tb.DesiredSize.Height;
            double x = align == 1 ? (w - tw) * 0.5 : align == 2 ? (w - mPx - tw) : mPx;
            double y = isHeader ? mPx : (h - mPx - th);
            Canvas.SetLeft(tb, Math.Clamp(x, 2, Math.Max(2, w - tw - 2)));
            Canvas.SetTop(tb, Math.Clamp(y, 1, Math.Max(1, h - th - 1)));
            _previewOverlay.Children.Add(tb);
        }

        DrawSlot(hl, true, 0); DrawSlot(hc, true, 1); DrawSlot(hr, true, 2);
        DrawSlot(fl, false, 0); DrawSlot(fc, false, 1); DrawSlot(fr, false, 2);
    }

    private void Confirm()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_hdrLeft.Text) && string.IsNullOrWhiteSpace(_hdrCenter.Text) &&
                string.IsNullOrWhiteSpace(_hdrRight.Text) && string.IsNullOrWhiteSpace(_ftrLeft.Text) &&
                string.IsNullOrWhiteSpace(_ftrCenter.Text) && string.IsNullOrWhiteSpace(_ftrRight.Text))
            {
                throw new FormatException("Enter text or a token in at least one header or footer slot.");
            }

            List<int> pages = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
            if (!int.TryParse(_startPageBox.Text.Trim(), out int startPg) || startPg < 0)
                throw new FormatException("Enter a valid non-negative Start Page number.");
            if (!int.TryParse(_batesStartBox.Text.Trim(), out int batesStart) || batesStart < 0)
                throw new FormatException("Enter a valid non-negative Bates start number.");
            if (!int.TryParse(_batesDigitsBox.Text.Trim(), out int batesDigits) || batesDigits < 2 || batesDigits > 10)
                throw new FormatException("Bates digits must be between 2 and 10.");
            if (!float.TryParse(_fontSizeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fontSz) || fontSz < 6f || fontSz > 20f)
                throw new FormatException("Font size must be between 6 and 20 pt.");
            if (!double.TryParse(_marginBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double margin) || margin < 10.0 || margin > 96.0)
                throw new FormatException("Margin must be between 10 and 96 pt.");

            ResultOptions = new HeaderFooterOptions(
                _hdrLeft.Text, _hdrCenter.Text, _hdrRight.Text,
                _ftrLeft.Text, _ftrCenter.Text, _ftrRight.Text,
                pages, startPg, _batesPrefixBox.Text, batesStart, batesDigits, "",
                fontSz, margin, GetSelectedColor(), _fileName);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Headers & Footers", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

// ===========================================================================
// 3. Text Watermark Dialog (with Live Visual Preview)
// ===========================================================================
public sealed class WatermarkDialog : FluentWindow
{
    private readonly int _totalPages;
    private readonly BitmapSource? _baseThumb;
    private readonly Image _previewImage;
    private readonly TextBox _textBox;
    private readonly ComboBox _angleCombo;
    private readonly Slider _opacitySlider;
    private readonly TextBlock _opacityValText;
    private readonly TextBox _sizeBox;
    private readonly ComboBox _colorCombo;
    private readonly TextBox _rangeBox;

    public WatermarkOptions? ResultOptions { get; private set; }

    public WatermarkDialog(PdfEngine engine, int currentPageIndex = 0)
    {
        _totalPages = engine.PageCount;
        Grid body = DialogChrome.CreateShell(this, "Add Text Watermark", 620);

        var mainGrid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var prevBorder = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(100, 128, 128, 128)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            Height = 290
        };
        if (engine.PageCount > 0)
        {
            int pIdx = Math.Clamp(currentPageIndex, 0, engine.PageCount - 1);
            PdfPageSize sz = engine.PageSizes[pIdx];
            double ratio = Math.Clamp(sz.WidthPt / Math.Max(1.0, sz.HeightPt), 0.35, 3.0);
            int rw = ratio >= (220.0 / 290.0) ? 580 : Math.Max(220, (int)Math.Round(760.0 * ratio));
            int rh = ratio >= (220.0 / 290.0) ? Math.Max(220, (int)Math.Round(580.0 / ratio)) : 760;
            _baseThumb = engine.RenderPage(pIdx, rw, rh, 0, 220, forPrint: false, lcdText: false);
        }
        _previewImage = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(_previewImage, BitmapScalingMode.HighQuality);
        prevBorder.Child = _previewImage;
        Grid.SetColumn(prevBorder, 0);
        mainGrid.Children.Add(prevBorder);

        var stack = new StackPanel();
        var presets = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        stack.Children.Add(presets);

        stack.Children.Add(DialogChrome.SectionLabel("Watermark Text:"));
        _textBox = new TextBox { Text = "CONFIDENTIAL", Margin = new Thickness(0, 0, 0, 8) };
        stack.Children.Add(_textBox);

        foreach (string p in new[] { "CONFIDENTIAL", "DRAFT", "COPY", "AUDIT USE ONLY" })
        {
            string cap = p;
            var btn = new Button { Content = cap, Padding = new Thickness(7, 3, 7, 3), FontSize = 11, Margin = new Thickness(0, 0, 5, 4) };
            btn.Click += (_, _) => _textBox.Text = cap;
            presets.Children.Add(btn);
        }

        var row1 = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var angSp = new StackPanel();
        angSp.Children.Add(new TextBlock { Text = "Rotation:", FontSize = 11.5, Opacity = 0.82, Margin = new Thickness(0, 0, 0, 3) });
        _angleCombo = new ComboBox();
        _angleCombo.Items.Add("Diagonal (45°)");
        _angleCombo.Items.Add("Horizontal (0°)");
        _angleCombo.Items.Add("Diagonal (-45°)");
        _angleCombo.SelectedIndex = 0;
        angSp.Children.Add(_angleCombo);
        Grid.SetColumn(angSp, 0);
        row1.Children.Add(angSp);

        var colSp = new StackPanel();
        colSp.Children.Add(new TextBlock { Text = "Color:", FontSize = 11.5, Opacity = 0.82, Margin = new Thickness(0, 0, 0, 3) });
        _colorCombo = new ComboBox();
        _colorCombo.Items.Add("Red");
        _colorCombo.Items.Add("Slate Gray");
        _colorCombo.Items.Add("Navy Blue");
        _colorCombo.Items.Add("Forest Green");
        _colorCombo.SelectedIndex = 0;
        colSp.Children.Add(_colorCombo);
        Grid.SetColumn(colSp, 2);
        row1.Children.Add(colSp);
        stack.Children.Add(row1);

        var opHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        opHeader.Children.Add(new TextBlock { Text = "Opacity:", FontSize = 11.5, Opacity = 0.82 });
        _opacityValText = new TextBlock { Text = "28%", FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Right, Opacity = 0.82 };
        opHeader.Children.Add(_opacityValText);
        stack.Children.Add(opHeader);
        _opacitySlider = new Slider { Minimum = 10, Maximum = 80, Value = 28, TickFrequency = 5, IsSnapToTickEnabled = true, Margin = new Thickness(0, 0, 0, 8) };
        stack.Children.Add(_opacitySlider);

        var row2 = new Grid();
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var szSp = new StackPanel();
        szSp.Children.Add(new TextBlock { Text = "Font Size (pt):", FontSize = 11.5, Opacity = 0.82, Margin = new Thickness(0, 0, 0, 3) });
        _sizeBox = new TextBox { Text = "52" };
        szSp.Children.Add(_sizeBox);
        Grid.SetColumn(szSp, 0);
        row2.Children.Add(szSp);

        var pgSp = new StackPanel();
        pgSp.Children.Add(new TextBlock { Text = "Pages (All or 1-5):", FontSize = 11.5, Opacity = 0.82, Margin = new Thickness(0, 0, 0, 3) });
        _rangeBox = new TextBox { Text = "All" };
        pgSp.Children.Add(_rangeBox);
        Grid.SetColumn(pgSp, 2);
        row2.Children.Add(pgSp);
        stack.Children.Add(row2);

        Grid.SetColumn(stack, 2);
        mainGrid.Children.Add(stack);

        var rootStack = new StackPanel();
        rootStack.Children.Add(mainGrid);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var okBtn = new Button { Content = "Apply Watermark", IsDefault = true, Padding = new Thickness(18, 6, 18, 6), FontWeight = FontWeights.SemiBold };
        okBtn.Click += (_, _) => Confirm();
        footer.Children.Add(cancelBtn);
        footer.Children.Add(okBtn);
        rootStack.Children.Add(footer);

        body.Children.Add(rootStack);

        _textBox.TextChanged += (_, _) => UpdatePreview();
        _angleCombo.SelectionChanged += (_, _) => UpdatePreview();
        _colorCombo.SelectionChanged += (_, _) => UpdatePreview();
        _opacitySlider.ValueChanged += (_, _) => UpdatePreview();
        _sizeBox.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();
    }

    private Color SelectedColor() => _colorCombo.SelectedIndex switch
    {
        1 => Color.FromRgb(100, 108, 120),
        2 => Color.FromRgb(28, 72, 148),
        3 => Color.FromRgb(24, 130, 68),
        _ => Color.FromRgb(190, 38, 38)
    };

    private double SelectedAnglePdf() => _angleCombo.SelectedIndex switch
    {
        1 => 0.0,
        2 => -45.0,
        _ => 45.0
    };

    private void UpdatePreview()
    {
        _opacityValText.Text = $"{_opacitySlider.Value:0}%";
        const int w = 220, h = 290;
        string txt = string.IsNullOrWhiteSpace(_textBox.Text) ? "WATERMARK" : _textBox.Text.Trim();
        float sz = float.TryParse(_sizeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) ? parsed : 52f;
        double fontPx = Math.Clamp(sz * 0.42, 10.0, 34.0);
        Color c = SelectedColor();
        byte a = (byte)Math.Clamp(Math.Round(_opacitySlider.Value / 100.0 * 255.0), 20, 240);

        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
            if (_baseThumb is not null)
            {
                double bw = Math.Max(1.0, _baseThumb.PixelWidth);
                double bh = Math.Max(1.0, _baseThumb.PixelHeight);
                double sc = Math.Min(w / bw, h / bh);
                double dw = bw * sc;
                double dh = bh * sc;
                dc.DrawImage(_baseThumb, new Rect((w - dw) * 0.5, (h - dh) * 0.5, dw, dh));
            }

            var ft = new FormattedText(
                txt,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                fontPx,
                new SolidColorBrush(Color.FromArgb(a, c.R, c.G, c.B)),
                1.0);
            double fitScale = ft.Width > w * 0.92 ? (w * 0.92 / Math.Max(1.0, ft.Width)) : 1.0;

            dc.PushTransform(new TranslateTransform(w * 0.5, h * 0.5));
            dc.PushTransform(new RotateTransform(-SelectedAnglePdf()));
            dc.PushTransform(new ScaleTransform(fitScale, fitScale));
            dc.DrawText(ft, new Point(-ft.Width * 0.5, -ft.Height * 0.5));
            dc.Pop();
            dc.Pop();
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        _previewImage.Source = rtb;
    }

    private void Confirm()
    {
        try
        {
            string txt = _textBox.Text.Trim();
            if (string.IsNullOrEmpty(txt)) throw new FormatException("Enter watermark text.");
            if (!float.TryParse(_sizeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float sz) || sz < 14f || sz > 144f)
                throw new FormatException("Font size must be between 14 and 144 pt.");
            List<int> pages = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
            ResultOptions = new WatermarkOptions(txt, pages, sz, SelectedAnglePdf(), _opacitySlider.Value / 100.0, SelectedColor());
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Add Watermark", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

// ===========================================================================
// 4. Page Crop / Trim Margins Dialog (Live Interactive Crop Overlay)
// ===========================================================================
public sealed class CropPagesDialog : FluentWindow
{
    private readonly PdfPageSize _pageSize;
    private readonly int _totalPages;
    private readonly int _currentPageIndex;

    private readonly TextBox _topBox, _bottomBox, _leftBox, _rightBox;
    private readonly RadioButton _rbCurrent, _rbAll, _rbCustom;
    private readonly TextBox _rangeBox;
    private readonly Canvas _cropCanvas;
    private readonly Rectangle _cropFrame;
    private readonly TextBlock _dimPreviewText;
    private readonly double _previewW, _previewH;

    public List<int> TargetPages { get; private set; } = [];
    public double TrimLeftPt { get; private set; }
    public double TrimTopPt { get; private set; }
    public double TrimRightPt { get; private set; }
    public double TrimBottomPt { get; private set; }
    public bool ResetCropRequested { get; private set; }

    public CropPagesDialog(PdfEngine engine, int currentPageIndex)
    {
        _totalPages = engine.PageCount;
        _currentPageIndex = Math.Clamp(currentPageIndex, 0, Math.Max(0, engine.PageCount - 1));
        _pageSize = engine.PageCount > 0 ? engine.PageSizes[_currentPageIndex] : new PdfPageSize(595, 842);

        double aspect = _pageSize.WidthPt / Math.Max(1.0, _pageSize.HeightPt);
        _previewH = 290.0;
        _previewW = Math.Clamp(_previewH * aspect, 140.0, 230.0);
        if (_previewW >= 230.0) _previewH = _previewW / Math.Max(0.2, aspect);

        Grid body = DialogChrome.CreateShell(this, "Crop Pages / Trim Margins", 620);

        var mainGrid = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(244) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var previewStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var frameHost = new Border
        {
            Width = _previewW,
            Height = _previewH,
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 128, 128, 128)),
            BorderThickness = new Thickness(1)
        };
        var layerGrid = new Grid();
        var thumb = new Image { Width = _previewW, Height = _previewH, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(thumb, BitmapScalingMode.HighQuality);
        if (engine.PageCount > 0)
            thumb.Source = engine.RenderPage(_currentPageIndex, (int)_previewW * 3, (int)_previewH * 3, 0, 220, forPrint: false, lcdText: false);
        layerGrid.Children.Add(thumb);

        _cropCanvas = new Canvas { Width = _previewW, Height = _previewH, IsHitTestVisible = false };
        _cropFrame = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(229, 57, 53)),
            StrokeThickness = 2.0,
            StrokeDashArray = new DoubleCollection([4, 2]),
            Fill = Brushes.Transparent
        };
        _cropCanvas.Children.Add(_cropFrame);
        layerGrid.Children.Add(_cropCanvas);
        frameHost.Child = layerGrid;
        previewStack.Children.Add(frameHost);

        _dimPreviewText = new TextBlock
        {
            FontSize = 11.5,
            Opacity = 0.78,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0)
        };
        previewStack.Children.Add(_dimPreviewText);
        Grid.SetColumn(previewStack, 0);
        mainGrid.Children.Add(previewStack);

        var stack = new StackPanel();
        var presets = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        stack.Children.Add(presets);

        stack.Children.Add(DialogChrome.SectionLabel("Trim Margins (points, 72 pt = 1 inch):"));
        var mg = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        mg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        mg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mg.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        mg.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        TextBox MakeMarginBox(string lbl, int r, int c)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            sp.Children.Add(new TextBlock { Text = lbl, FontSize = 11.5, Opacity = 0.82, Margin = new Thickness(0, 0, 0, 3) });
            var tb = new TextBox { Text = "18" };
            tb.TextChanged += (_, _) => UpdateCropPreview();
            sp.Children.Add(tb);
            Grid.SetRow(sp, r);
            Grid.SetColumn(sp, c);
            mg.Children.Add(sp);
            return tb;
        }

        _topBox = MakeMarginBox("Top (pt):", 0, 0);
        _bottomBox = MakeMarginBox("Bottom (pt):", 0, 2);
        _leftBox = MakeMarginBox("Left (pt):", 1, 0);
        _rightBox = MakeMarginBox("Right (pt):", 1, 2);
        stack.Children.Add(mg);

        void AddPreset(string lbl, double pts)
        {
            var b = new Button { Content = lbl, Padding = new Thickness(8, 3, 8, 3), FontSize = 11.5, Margin = new Thickness(0, 0, 5, 4) };
            b.Click += (_, _) =>
            {
                string s = pts.ToString("0", CultureInfo.InvariantCulture);
                _topBox.Text = s; _bottomBox.Text = s; _leftBox.Text = s; _rightBox.Text = s;
            };
            presets.Children.Add(b);
        }
        AddPreset("0 pt", 0);
        AddPreset("0.25\" (18 pt)", 18);
        AddPreset("0.5\" (36 pt)", 36);
        AddPreset("0.75\" (54 pt)", 54);

        stack.Children.Add(DialogChrome.SectionLabel("Apply Crop To:"));
        _rbCurrent = new RadioButton { Content = $"Current Page ({_currentPageIndex + 1})", IsChecked = true, Margin = new Thickness(0, 0, 0, 5) };
        _rbAll = new RadioButton { Content = $"All Pages (1-{_totalPages})", Margin = new Thickness(0, 0, 0, 5) };
        _rbCustom = new RadioButton { Content = "Custom Page Range:", Margin = new Thickness(0, 0, 0, 5) };
        _rangeBox = new TextBox { Text = $"1-{_totalPages}", Margin = new Thickness(22, 0, 0, 0) };
        _rangeBox.GotKeyboardFocus += (_, _) => _rbCustom.IsChecked = true;
        stack.Children.Add(_rbCurrent);
        stack.Children.Add(_rbAll);
        stack.Children.Add(_rbCustom);
        stack.Children.Add(_rangeBox);

        Grid.SetColumn(stack, 2);
        mainGrid.Children.Add(stack);

        var rootStack = new StackPanel();
        rootStack.Children.Add(mainGrid);

        var footer = new DockPanel { LastChildFill = false };
        var resetBtn = new Button { Content = "Reset Crop to Original", Padding = new Thickness(12, 6, 12, 6) };
        resetBtn.Click += (_, _) => Confirm(reset: true);
        DockPanel.SetDock(resetBtn, Dock.Left);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var applyBtn = new Button { Content = "Crop Pages", IsDefault = true, Padding = new Thickness(18, 6, 18, 6), FontWeight = FontWeights.SemiBold };
        applyBtn.Click += (_, _) => Confirm(reset: false);
        rightBtns.Children.Add(cancelBtn);
        rightBtns.Children.Add(applyBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);

        footer.Children.Add(resetBtn);
        footer.Children.Add(rightBtns);
        rootStack.Children.Add(footer);

        body.Children.Add(rootStack);
        UpdateCropPreview();
    }

    private static double ParseNonNeg(string s)
        => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v >= 0 ? v : 0;

    private void UpdateCropPreview()
    {
        double tl = ParseNonNeg(_leftBox.Text);
        double tr = ParseNonNeg(_rightBox.Text);
        double tt = ParseNonNeg(_topBox.Text);
        double tb = ParseNonNeg(_bottomBox.Text);

        double remW = Math.Max(0, _pageSize.WidthPt - tl - tr);
        double remH = Math.Max(0, _pageSize.HeightPt - tt - tb);
        double sx = _previewW / Math.Max(1.0, _pageSize.WidthPt);
        double sy = _previewH / Math.Max(1.0, _pageSize.HeightPt);

        double x = Math.Clamp(tl * sx, 0, _previewW - 4);
        double y = Math.Clamp(tt * sy, 0, _previewH - 4);
        double w = Math.Clamp(remW * sx, 4, _previewW - x);
        double h = Math.Clamp(remH * sy, 4, _previewH - y);

        Canvas.SetLeft(_cropFrame, x);
        Canvas.SetTop(_cropFrame, y);
        _cropFrame.Width = w;
        _cropFrame.Height = h;

        _dimPreviewText.Text = remW < 72 || remH < 72
            ? "Trim too large (min 72x72 pt)"
            : $"Result: {remW:0} x {remH:0} pt ({remW / 72.0:0.00}\" x {remH / 72.0:0.00}\")";
    }

    private void Confirm(bool reset)
    {
        try
        {
            TargetPages = _rbCurrent.IsChecked == true ? [_currentPageIndex]
                        : _rbAll.IsChecked == true ? Enumerable.Range(0, _totalPages).ToList()
                        : PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
            ResetCropRequested = reset;
            if (!reset)
            {
                TrimLeftPt = ParseNonNeg(_leftBox.Text);
                TrimTopPt = ParseNonNeg(_topBox.Text);
                TrimRightPt = ParseNonNeg(_rightBox.Text);
                TrimBottomPt = ParseNonNeg(_bottomBox.Text);
                if (_pageSize.WidthPt - TrimLeftPt - TrimRightPt < 72.0 ||
                    _pageSize.HeightPt - TrimTopPt - TrimBottomPt < 72.0)
                    throw new FormatException("Crop margins are too large — keep at least 72 pt (1 inch) of page content.");
            }
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Crop Pages", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

// ===========================================================================
// 5. Metadata Sanitizer & Cleanup Dialog
// ===========================================================================
public sealed class SanitizeDialog : FluentWindow
{
    private readonly CheckBox _chkMetadata;
    private readonly CheckBox _chkBookmarks;
    private readonly CheckBox _chkFlatten;

    public bool StripMetadata { get; private set; }
    public bool RemoveBookmarks { get; private set; }
    public bool FlattenAnnotations { get; private set; }

    public SanitizeDialog(string fileName, PdfMetadataInfo meta, int annotCount, int bookmarkCount)
    {
        Grid body = DialogChrome.CreateShell(this, "Sanitize & Clean Metadata", 540);
        var stack = new StackPanel();

        stack.Children.Add(new TextBlock
        {
            Text = $"Inspect and strip hidden metadata from \"{fileName}\" before sharing with clients or portals:",
            Opacity = 0.82,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });

        var infoCard = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 12)
        };
        infoCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        infoCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

        var infoStack = new StackPanel();
        void AddMetaLine(string k, string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return;
            infoStack.Children.Add(new TextBlock
            {
                Text = $"{k}: {v}",
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 0, 2)
            });
        }

        AddMetaLine("Title", meta.Title);
        AddMetaLine("Author", meta.Author);
        AddMetaLine("Subject", meta.Subject);
        AddMetaLine("Keywords", meta.Keywords);
        AddMetaLine("Creator", meta.Creator);
        AddMetaLine("Producer", meta.Producer);
        if (meta.PopulatedFieldCount == 0)
            infoStack.Children.Add(new TextBlock { Text = "No document Info metadata fields detected.", FontSize = 11.5, Opacity = 0.72 });

        infoStack.Children.Add(new TextBlock
        {
            Text = $"Interactive annotations: {annotCount}   •   Bookmarks: {bookmarkCount}",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 0)
        });
        infoCard.Child = infoStack;
        stack.Children.Add(infoCard);

        _chkMetadata = new CheckBox { Content = "Strip PDF Metadata, XMP, Thumbnails & Bookmarks (clean vector copy)", IsChecked = true, Margin = new Thickness(0, 0, 0, 8) };
        _chkBookmarks = _chkMetadata;
        _chkFlatten = new CheckBox { Content = "Flatten All Annotations (permanently lock highlights, notes & stamps)", IsChecked = false, Margin = new Thickness(0, 0, 0, 16) };

        stack.Children.Add(_chkMetadata);
        stack.Children.Add(_chkFlatten);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var okBtn = new Button { Content = "Sanitize PDF", IsDefault = true, Padding = new Thickness(18, 6, 18, 6), FontWeight = FontWeights.SemiBold };
        okBtn.Click += (_, _) =>
        {
            StripMetadata = _chkMetadata.IsChecked == true;
            RemoveBookmarks = _chkBookmarks.IsChecked == true;
            FlattenAnnotations = _chkFlatten.IsChecked == true;
            if (!StripMetadata && !RemoveBookmarks && !FlattenAnnotations)
            {
                MessageBox.Show(this, "Select at least one cleanup option.", "Sanitize PDF", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            DialogResult = true;
        };
        footer.Children.Add(cancelBtn);
        footer.Children.Add(okBtn);
        stack.Children.Add(footer);

        body.Children.Add(stack);
    }
}

// ===========================================================================
// 6. Keyboard Shortcuts Reference Dialog (F1)
// ===========================================================================
public sealed class KeyboardShortcutsDialog : FluentWindow
{
    public KeyboardShortcutsDialog()
    {
        Grid body = DialogChrome.CreateShell(this, "Keyboard Shortcuts", 560, 500, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12) };
        var stack = new StackPanel();

        void AddSection(string title, (string Key, string Desc)[] items)
        {
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 6, 0, 5)
            });

            foreach (var (k, d) in items)
            {
                var row = new DockPanel { Margin = new Thickness(4, 2, 4, 2) };
                var badge = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(7, 2, 7, 2),
                    MinWidth = 112
                };
                badge.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
                badge.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
                badge.Child = new TextBlock { Text = k, FontFamily = new FontFamily("Consolas"), FontSize = 11.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
                DockPanel.SetDock(badge, Dock.Left);

                row.Children.Add(badge);
                row.Children.Add(new TextBlock { Text = d, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) });
                stack.Children.Add(row);
            }
        }

        AddSection("File & Tabs", [
            ("Ctrl + O", "Open PDF file"),
            ("Ctrl + S", "Save (choose Custom Location or Overwrite Original)"),
            ("Ctrl + Shift + S", "Save As (direct file picker)"),
            ("Ctrl + P", "Pro Print Preview dialog"),
            ("Ctrl + W", "Close current tab"),
            ("Ctrl + Tab / Ctrl + PgUp/PgDn", "Switch to next / previous tab (wraps around)"),
            ("Ctrl + Shift + PgUp / PgDn", "Move active tab left / right"),
            ("Ctrl + 9 / Alt + 1..9", "Jump to Last tab / Tab 1..8"),
            ("Ctrl + Shift + T", "Reopen last closed PDF tab"),
            ("Ctrl + Shift + N", "Open a new KoraKagaz window")
        ]);

        AddSection("Navigation & View", [
            ("PgUp / PgDn", "Scroll smoothly up / down"),
            ("Home / End", "Jump to First / Last page"),
            ("Ctrl + Left / Right", "Previous / Next page"),
            ("Ctrl + G", "Go to Page (focus page number box)"),
            ("Ctrl + F / F3", "Find in document / Next match (+Shift = Prev)"),
            ("Ctrl + Shift + F", "Power Search across all open tabs with snippet results list"),
            ("Ctrl + Alt + T / S", "Table Snip (Word & Excel) / Quick-Sum Tally Snip"),
            ("Ctrl + + / - / 0", "Zoom In / Zoom Out / 100%"),
            ("Ctrl + 1 / 2", "Fit Width / Fit Page"),
            ("Ctrl + R / Shift+R", "Rotate Clockwise / Counter-Clockwise"),
            ("Ctrl + B", "Toggle Pages & Bookmarks sidebar"),
            ("F2", "Toggle All Tools sidebar"),
            ("Ctrl + K", "Quick Command Palette (tools, tabs, bookmarks, :page)"),
            ("Ctrl + Hover / Click", "Preview & follow PDF hyperlinks (external warning / page jump)"),
            ("Ctrl + Shift + A", "Toggle Opt-In AI Assistant & Privacy Firewall sidebar")
        ]);

        AddSection("Editing, Markup & Precision Controls", [
            ("Delete / Backspace", "Delete selected markup, redaction box, or Organize pages"),
            ("Ctrl + Delete", "Delete current page from PDF"),
            ("Arrow Keys (+Shift)", "Nudge selected markup, redaction, DSC, or image (2 / 10 pt)"),
            ("Enter", "Confirm active DSC signature or custom image placement"),
            ("Escape", "Cancel active tool, placement, search, selection, sidebar, grid, or dialog"),
            ("Ctrl + Z / Y", "Undo / Redo (also Ctrl + Shift + Z)"),
            ("Ctrl + H", "Highlight selected text"),
            ("V / H / T / N / S", "Select / Hand / Typewriter / Sticky Note / Stamp"),
            ("Ctrl + M / Shift+C", "Toggle Markup toolbar / Comments sidebar"),
            ("Ctrl + Shift + E", "Edit PDF text in-place (vector & scanned)"),
            ("Ctrl + Alt + T", "Copy table region to Excel (TSV snip)"),
            ("Ctrl + Shift + O", "Toggle Organize Pages grid (A, D, R, L, Del)")
        ]);

        scroll.Content = stack;
        Grid.SetRow(scroll, 0);
        body.Children.Add(scroll);

        var closeBtn = new Button { Content = "Close", IsDefault = true, IsCancel = true, Padding = new Thickness(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetRow(closeBtn, 1);
        body.Children.Add(closeBtn);
    }
}


// ===========================================================================
// 7. In-Place PDF Text Block Editor Dialog
// ===========================================================================
public sealed class InlineTextEditDialog : FluentWindow
{
    private readonly TextBox _textBox;
    private readonly ComboBox _fontFamilyCombo;
    private readonly ToggleButton _boldToggle;
    private readonly ToggleButton _italicToggle;
    private readonly TextBox _sizeBox;
    private readonly CheckBox _chkCamouflage;
    private readonly Border _livePreviewStage;
    private readonly TextBlock _livePreviewText;
    private readonly Button _applyBtn;
    private readonly Color _originalColor;
    private readonly Color _sampledBgColor;
    private Color _selectedColor;
    private readonly List<(Button Btn, Color Col)> _colorButtons = [];

    public string EditedText => _textBox.Text;
    public string SelectedFontChoice => PdfOperations.BuildEditFontChoice(
        _fontFamilyCombo.SelectedItem?.ToString() ?? "Helvetica",
        _boldToggle.IsChecked == true,
        _italicToggle.IsChecked == true,
        _textBox.Text);
    public float SelectedFontSizePt => float.TryParse(_sizeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float sz) ? Math.Clamp(sz, 5f, 96f) : 11f;
    public Color SelectedColor => _selectedColor;
    public Color? SelectedCamouflageBgColor => _chkCamouflage.IsChecked == true ? _sampledBgColor : null;
    public bool DeleteRequested { get; private set; }

    public InlineTextEditDialog(EditableTextBlock block)
    {
        _originalColor = block.FillColor;
        _selectedColor = block.FillColor;
        _sampledBgColor = block.SampledBackgroundColor ?? Colors.White;

        bool isMultiLine = block.Text.Contains('\n') || (block.SelectionLineRects?.Count ?? 0) > 1;
        Grid body = DialogChrome.CreateShell(this, block.IsScannedFallback ? "Insert / Camouflage Text on Page" : "Edit PDF Text (In-Place)", 580);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        string detectedChoice = PdfOperations.BuildEditFontChoice(block.DetectedFontFamily, block.DetectedBold, block.DetectedItalic, block.Text);
        string detectedInfo = $"{detectedChoice}, {Math.Round(block.FontSizePt, 1).ToString(CultureInfo.InvariantCulture)} pt";
        int lineCnt = Math.Max(1, block.SelectionLineRects?.Count ?? block.Text.Split('\n').Length);
        var hintRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        Border editBeta = DialogChrome.CreateBetaBadge(compact: true, margin: new Thickness(0, 1, 8, 0));
        editBeta.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(editBeta, Dock.Left);
        hintRow.Children.Add(editBeta);
        hintRow.Children.Add(new TextBlock
        {
            Text = block.IsScannedFallback
                ? $"Detected: {detectedInfo} ({lineCnt} line(s), auto-matched background) — clear all text to delete."
                : $"Detected: {detectedInfo} — editing Page {block.PageIndex + 1} ({lineCnt} line(s), {block.ObjectIndices.Length} run(s)). Clear text to remove line.",
            FontSize = 11.6,
            Opacity = 0.80,
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetRow(hintRow, 0);
        body.Children.Add(hintRow);

        _textBox = new TextBox
        {
            Text = block.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = isMultiLine ? 106 : 74,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(_textBox, 1);
        body.Children.Add(_textBox);

        var styleGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        styleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.45, GridUnitType.Star) });
        styleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        styleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        styleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        styleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
        styleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        styleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var fontStack = new StackPanel();
        fontStack.Children.Add(new TextBlock { Text = "Font Family:", FontSize = 11.2, Opacity = 0.78, Margin = new Thickness(0, 0, 0, 3) });
        _fontFamilyCombo = new ComboBox { FontSize = 12 };
        var families = new List<string>
        {
            "Helvetica", "Arial", "Times New Roman", "Calibri", "Cambria",
            "Georgia", "Verdana", "Segoe UI", "Tahoma", "Trebuchet MS",
            "Garamond", "Palatino Linotype", "Book Antiqua", "Century Gothic",
            "Aptos", "Courier New", "Consolas", "Hindi / Unicode (Nirmala UI)"
        };
        string detectedFam = PdfOperations.ContainsIndic(block.Text) || block.DetectedFontFamily.Equals("Nirmala UI", StringComparison.OrdinalIgnoreCase)
            ? "Hindi / Unicode (Nirmala UI)"
            : (string.IsNullOrWhiteSpace(block.DetectedFontFamily) ? "Helvetica" : block.DetectedFontFamily.Trim());
        int famIdx = families.FindIndex(f => f.Equals(detectedFam, StringComparison.OrdinalIgnoreCase));
        if (famIdx < 0)
        {
            families.Insert(0, detectedFam);
            famIdx = 0;
        }
        foreach (string f in families) _fontFamilyCombo.Items.Add(f);
        _fontFamilyCombo.SelectedIndex = famIdx;
        fontStack.Children.Add(_fontFamilyCombo);
        Grid.SetColumn(fontStack, 0);

        var biStack = new StackPanel();
        biStack.Children.Add(new TextBlock { Text = "Style:", FontSize = 11.2, Opacity = 0.78, Margin = new Thickness(0, 0, 0, 3) });
        var biRow = new StackPanel { Orientation = Orientation.Horizontal };
        _boldToggle = new ToggleButton { Content = "B", FontWeight = FontWeights.Bold, Width = 32, Height = 30, IsChecked = block.DetectedBold, Margin = new Thickness(0, 0, 4, 0), ToolTip = "Bold" };
        _italicToggle = new ToggleButton { Content = "I", FontStyle = FontStyles.Italic, FontFamily = new FontFamily("Georgia"), Width = 32, Height = 30, IsChecked = block.DetectedItalic, ToolTip = "Italic" };
        biRow.Children.Add(_boldToggle);
        biRow.Children.Add(_italicToggle);
        biStack.Children.Add(biRow);
        Grid.SetColumn(biStack, 2);

        var sizeStack = new StackPanel();
        sizeStack.Children.Add(new TextBlock { Text = "Size (pt):", FontSize = 11.2, Opacity = 0.78, Margin = new Thickness(0, 0, 0, 3) });
        _sizeBox = new TextBox { Text = Math.Round(block.FontSizePt, 1).ToString(CultureInfo.InvariantCulture), FontSize = 12 };
        sizeStack.Children.Add(_sizeBox);
        Grid.SetColumn(sizeStack, 4);

        var colStack = new StackPanel();
        colStack.Children.Add(new TextBlock { Text = "Color:", FontSize = 11.2, Opacity = 0.78, Margin = new Thickness(0, 0, 0, 3) });
        var swatchRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (lbl, col) in new[]
        {
            ("Original", _originalColor),
            ("Black", Colors.Black),
            ("Navy", Color.FromRgb(22, 54, 114)),
            ("Slate", Color.FromRgb(64, 74, 88)),
            ("Red", Color.FromRgb(185, 28, 28))
        })
        {
            Color c = col;
            var swBtn = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = lbl,
                Content = new Border
                {
                    Width = 14,
                    Height = 14,
                    CornerRadius = new CornerRadius(7),
                    Background = new SolidColorBrush(c),
                    BorderBrush = Brushes.Gray,
                    BorderThickness = new Thickness(0.8)
                }
            };
            swBtn.Click += (_, _) => SelectColor(c);
            _colorButtons.Add((swBtn, c));
            swatchRow.Children.Add(swBtn);
        }
        colStack.Children.Add(swatchRow);
        Grid.SetColumn(colStack, 6);

        styleGrid.Children.Add(fontStack);
        styleGrid.Children.Add(biStack);
        styleGrid.Children.Add(sizeStack);
        styleGrid.Children.Add(colStack);
        Grid.SetRow(styleGrid, 2);
        body.Children.Add(styleGrid);

        _livePreviewStage = new Border
        {
            Background = new SolidColorBrush(_sampledBgColor),
            BorderBrush = new SolidColorBrush(Color.FromRgb(180, 186, 198)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
            MinHeight = 46,
            MaxHeight = 96,
            Margin = new Thickness(0, 0, 0, 10)
        };
        _livePreviewText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        _livePreviewStage.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _livePreviewText };
        Grid.SetRow(_livePreviewStage, 3);
        body.Children.Add(_livePreviewStage);

        var bgRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12), VerticalAlignment = VerticalAlignment.Center };
        _chkCamouflage = new CheckBox
        {
            Content = $"Camouflage patch background (auto-matched #{_sampledBgColor.R:X2}{_sampledBgColor.G:X2}{_sampledBgColor.B:X2})",
            IsChecked = block.IsScannedFallback,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Fills behind the edited text using the exact sampled color of the document's paper/table background so edits blend invisibly."
        };
        var bgSwatch = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(3),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(_sampledBgColor),
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1)
        };
        bgRow.Children.Add(_chkCamouflage);
        bgRow.Children.Add(bgSwatch);
        Grid.SetRow(bgRow, 4);
        body.Children.Add(bgRow);

        var footer = new DockPanel { LastChildFill = false };
        var delBtn = new Button
        {
            Content = "Delete Text",
            Padding = new Thickness(12, 6, 12, 6),
            Foreground = new SolidColorBrush(Color.FromRgb(239, 68, 68)),
            IsEnabled = !block.IsScannedFallback || !string.IsNullOrEmpty(block.Text)
        };
        delBtn.Click += (_, _) => { DeleteRequested = true; DialogResult = true; };
        DockPanel.SetDock(delBtn, Dock.Left);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        _applyBtn = new Button { Content = "Apply Edit", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        _applyBtn.Click += (_, _) =>
        {
            DeleteRequested = string.IsNullOrWhiteSpace(_textBox.Text);
            DialogResult = true;
        };
        _textBox.PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == System.Windows.Input.Key.Enter && (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == System.Windows.Input.ModifierKeys.Control)
            {
                ke.Handled = true;
                DeleteRequested = string.IsNullOrWhiteSpace(_textBox.Text);
                DialogResult = true;
            }
        };
        rightBtns.Children.Add(cancelBtn);
        rightBtns.Children.Add(_applyBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);

        footer.Children.Add(delBtn);
        footer.Children.Add(rightBtns);
        Grid.SetRow(footer, 5);
        body.Children.Add(footer);

        _textBox.TextChanged += (_, _) => UpdateLivePreview();
        _fontFamilyCombo.SelectionChanged += (_, _) => UpdateLivePreview();
        _boldToggle.Click += (_, _) => UpdateLivePreview();
        _italicToggle.Click += (_, _) => UpdateLivePreview();
        _sizeBox.TextChanged += (_, _) => UpdateLivePreview();

        SelectColor(_originalColor);
        UpdateLivePreview();
        Loaded += (_, _) =>
        {
            _textBox.Focus();
            if (!string.IsNullOrEmpty(block.SelectedSubtext) && !isMultiLine)
            {
                int pos = _textBox.Text.IndexOf(block.SelectedSubtext, StringComparison.OrdinalIgnoreCase);
                if (pos >= 0) { _textBox.Select(pos, block.SelectedSubtext.Length); return; }
            }
            _textBox.SelectAll();
        };
    }

    private void UpdateLivePreview()
    {
        bool empty = string.IsNullOrWhiteSpace(_textBox.Text);
        _applyBtn.Content = empty ? "Delete Text" : "Apply Edit";
        if (empty)
        {
            _livePreviewText.Text = "(Empty — clicking 'Delete Text' will cleanly remove this line/block)";
            _livePreviewText.FontSize = 11.5;
            _livePreviewText.FontWeight = FontWeights.Normal;
            _livePreviewText.FontStyle = FontStyles.Italic;
            _livePreviewText.Foreground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
            return;
        }

        string famRaw = _fontFamilyCombo.SelectedItem?.ToString() ?? "Helvetica";
        string wpfFam = famRaw.Contains("Nirmala", StringComparison.OrdinalIgnoreCase) ? "Nirmala UI"
                      : famRaw.Equals("Helvetica", StringComparison.OrdinalIgnoreCase) ? "Arial"
                      : famRaw;
        _livePreviewText.Text = _textBox.Text;
        _livePreviewText.FontFamily = new FontFamily(wpfFam);
        _livePreviewText.FontWeight = _boldToggle.IsChecked == true ? FontWeights.Bold : FontWeights.Normal;
        _livePreviewText.FontStyle = _italicToggle.IsChecked == true ? FontStyles.Italic : FontStyles.Normal;
        _livePreviewText.FontSize = Math.Clamp(SelectedFontSizePt * 1.25, 9.0, 34.0);
        _livePreviewText.Foreground = new SolidColorBrush(_selectedColor);
    }

    private void SelectColor(Color c)
    {
        _selectedColor = c;
        foreach (var (btn, col) in _colorButtons)
        {
            btn.BorderThickness = new Thickness(col == c ? 2.0 : 1.0);
            if (col == c) btn.BorderBrush = new SolidColorBrush(Color.FromRgb(224, 82, 82));
            else btn.ClearValue(Button.BorderBrushProperty);
        }
        UpdateLivePreview();
    }
}

// ===========================================================================
// 8. Manage PDF Bookmarks (TOC Editor) Dialog
// ===========================================================================
public sealed class ManageBookmarksDialog : FluentWindow
{
    private readonly int _totalPages;
    private readonly List<EditableBookmark> _items = [];
    private readonly ListBox _listBox;
    private readonly TextBox _titleBox;
    private readonly TextBox _pageBox;
    private readonly Button _updateBtn;
    private readonly Button _upBtn;
    private readonly Button _downBtn;
    private readonly Button _delBtn;

    public List<EditableBookmark> ResultBookmarks => [.. _items];

    public ManageBookmarksDialog(string fileName, int totalPages, int currentPage1Based, IReadOnlyList<BookmarkItem> existing)
    {
        _totalPages = Math.Max(1, totalPages);
        void AddBookmarkTree(IReadOnlyList<BookmarkItem> nodes, int depth)
        {
            string indent = depth > 0 ? new string(' ', depth * 2) : string.Empty;
            foreach (BookmarkItem b in nodes)
            {
                _items.Add(new EditableBookmark(indent + b.Title, Math.Clamp(b.PageIndex, 0, _totalPages - 1)));
                if (b.Children.Count > 0)
                    AddBookmarkTree(b.Children, depth + 1);
            }
        }
        AddBookmarkTree(existing, 0);

        Grid body = DialogChrome.CreateShell(this, $"Manage Bookmarks — {fileName}", 580, 490, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var addRow = new Grid();
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _titleBox = new TextBox { Text = $"Section {_items.Count + 1}", FontSize = 12.2 };
        _pageBox = new TextBox { Text = Math.Clamp(currentPage1Based, 1, _totalPages).ToString(CultureInfo.InvariantCulture), FontSize = 12.2 };
        var addBtn = new Button { Content = "+ Add", Padding = new Thickness(12, 5, 12, 5), FontWeight = FontWeights.SemiBold };
        addBtn.Click += (_, _) => AddBookmark();

        Grid.SetColumn(_titleBox, 0);
        Grid.SetColumn(_pageBox, 2);
        Grid.SetColumn(addBtn, 4);
        addRow.Children.Add(_titleBox);
        addRow.Children.Add(_pageBox);
        addRow.Children.Add(addBtn);
        Border addCard = DialogChrome.SectionCard("Add or Edit Bookmark", "Enter section title and destination page number", addRow);
        Grid.SetRow(addCard, 0);
        body.Children.Add(addCard);

        var listGrid = new Grid();
        listGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        listGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _listBox = new ListBox { Tag = "No bookmarks yet — add a section above" };
        _listBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Delete) { e.Handled = true; RemoveSelected(); } };
        _listBox.SelectionChanged += (_, _) =>
        {
            if (_listBox.SelectedIndex >= 0 && _listBox.SelectedIndex < _items.Count)
            {
                _titleBox.Text = _items[_listBox.SelectedIndex].Title;
                _pageBox.Text = (_items[_listBox.SelectedIndex].PageIndex + 1).ToString(CultureInfo.InvariantCulture);
            }
            SyncSelectionButtons();
        };
        Grid.SetRow(_listBox, 0);
        listGrid.Children.Add(_listBox);

        var toolsRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        _updateBtn = new Button { Content = "Update Selected", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
        _updateBtn.Click += (_, _) => UpdateSelected();
        _upBtn = new Button { Content = "Move Up", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
        _upBtn.Click += (_, _) => MoveSelected(-1);
        _downBtn = new Button { Content = "Move Down", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
        _downBtn.Click += (_, _) => MoveSelected(+1);
        _delBtn = new Button { Content = "Remove", Padding = new Thickness(10, 4, 10, 4) };
        _delBtn.Click += (_, _) => RemoveSelected();
        toolsRow.Children.Add(_updateBtn);
        toolsRow.Children.Add(_upBtn);
        toolsRow.Children.Add(_downBtn);
        toolsRow.Children.Add(_delBtn);
        Grid.SetRow(toolsRow, 1);
        listGrid.Children.Add(toolsRow);

        Border listCard = DialogChrome.SectionCard("Document Outline", null, listGrid, margin: new Thickness(0, 0, 0, 2));
        Grid.SetRow(listCard, 1);
        body.Children.Add(listCard);

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        var saveBtn = new Button { Content = "Save Bookmarks", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        saveBtn.Click += (_, _) => { DialogResult = true; };
        Border actionBar = DialogChrome.CreateActionBar(null, [cancelBtn, saveBtn]);
        Grid.SetRow(actionBar, 2);
        body.Children.Add(actionBar);

        RefreshList();
    }

    private void RefreshList(int selectIdx = -1)
    {
        _listBox.Items.Clear();
        foreach (EditableBookmark b in _items)
            _listBox.Items.Add($"p. {b.PageIndex + 1}  —  {b.Title}");
        if (selectIdx >= 0 && selectIdx < _items.Count)
            _listBox.SelectedIndex = selectIdx;
        SyncSelectionButtons();
    }

    private void SyncSelectionButtons()
    {
        int idx = _listBox.SelectedIndex;
        bool hasSel = idx >= 0 && idx < _items.Count;
        _updateBtn.IsEnabled = hasSel;
        _upBtn.IsEnabled = hasSel && idx > 0;
        _downBtn.IsEnabled = hasSel && idx < _items.Count - 1;
        _delBtn.IsEnabled = hasSel;
    }

    private bool TryReadInputs(out string title, out int pageIdx)
    {
        title = _titleBox.Text.Trim();
        pageIdx = 0;
        if (string.IsNullOrWhiteSpace(title))
        {
            MessageBox.Show(this, "Enter a bookmark title.", "Bookmarks", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!int.TryParse(_pageBox.Text.Trim(), out int p) || p < 1 || p > _totalPages)
        {
            MessageBox.Show(this, $"Enter a page number between 1 and {_totalPages}.", "Bookmarks", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        pageIdx = p - 1;
        return true;
    }

    private void AddBookmark()
    {
        if (!TryReadInputs(out string title, out int pageIdx)) return;
        _items.Add(new EditableBookmark(title, pageIdx));
        RefreshList(_items.Count - 1);
    }

    private void UpdateSelected()
    {
        int idx = _listBox.SelectedIndex;
        if (idx < 0 || idx >= _items.Count) return;
        if (!TryReadInputs(out string title, out int pageIdx)) return;
        _items[idx] = new EditableBookmark(title, pageIdx);
        RefreshList(idx);
    }

    private void MoveSelected(int delta)
    {
        int idx = _listBox.SelectedIndex;
        int next = idx + delta;
        if (idx < 0 || next < 0 || next >= _items.Count) return;
        (_items[idx], _items[next]) = (_items[next], _items[idx]);
        RefreshList(next);
    }

    private void RemoveSelected()
    {
        int idx = _listBox.SelectedIndex;
        if (idx < 0 || idx >= _items.Count) return;
        _items.RemoveAt(idx);
        RefreshList(Math.Min(idx, _items.Count - 1));
    }
}

// ===========================================================================
// 9. Deskew Scans & Normalize Pages to Uniform A4 Dialog
// ===========================================================================
public sealed class NormalizeDeskewDialog : FluentWindow
{
    private readonly int _totalPages;
    private readonly PdfEngine? _engine;
    private int _previewPageIndex;
    private readonly CheckBox _chkA4;
    private readonly CheckBox _chkDeskew;
    private readonly CheckBox _chkContrast;
    private readonly TextBox _rangeBox;
    private readonly Image? _beforeImg;
    private readonly Image? _afterImg;
    private readonly TextBlock? _previewInfoText;
    private readonly TextBlock? _previewPageLabel;
    private CancellationTokenSource? _prevCts;
    private bool _isClosed;

    public bool NormalizeToA4 => _chkA4.IsChecked == true;
    public bool AutoDeskewScans => _chkDeskew.IsChecked == true;
    public bool EnhanceScanContrast => _chkContrast.IsChecked == true;
    public List<int> TargetPageIndices { get; private set; } = [];

    public NormalizeDeskewDialog(string fileName, int totalPages, PdfEngine? engine = null, int previewPageIndex = 0)
    {
        _totalPages = Math.Max(1, totalPages);
        _engine = engine;
        _previewPageIndex = Math.Clamp(previewPageIndex, 0, Math.Max(0, _totalPages - 1));

        Grid body = DialogChrome.CreateShell(this, "Deskew Scans & Normalize to A4", engine is not null ? 740 : 570);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hdr = new TextBlock
        {
            Text = $"{fileName} — {_totalPages} page(s)\nStandardizes mixed-size annexures to crisp A4 and straightens tilted scans.",
            FontSize = 12.2,
            Opacity = 0.82,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(hdr, 0);
        body.Children.Add(hdr);

        var optStack = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        _chkA4 = new CheckBox { Content = "Normalize pages to uniform ISO A4 (100% vector, auto Portrait / Landscape)", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        _chkDeskew = new CheckBox { Content = "Auto-deskew crooked scanned pages (-6° to +6°; straight pages stay vector)", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        _chkContrast = new CheckBox { Content = "Boost scan contrast & whiten gray phone-photo backgrounds", IsChecked = false };
        optStack.Children.Add(_chkA4);
        optStack.Children.Add(_chkDeskew);
        optStack.Children.Add(_chkContrast);
        Grid.SetRow(optStack, 1);
        body.Children.Add(optStack);

        if (_engine is not null && _engine.PageCount > 0)
        {
            var prevPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            var pHdr = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            _previewPageLabel = new TextBlock { Text = $"Live Before / After Preview (Page {_previewPageIndex + 1} / {_engine.PageCount})", FontWeight = FontWeights.SemiBold, FontSize = 11.8, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(_previewPageLabel, Dock.Left);
            if (_engine.PageCount > 1)
            {
                var nav = new StackPanel { Orientation = Orientation.Horizontal };
                var bPrev = new Button { Content = "Prev", Padding = new Thickness(8, 2, 8, 2), FontSize = 11.2, Margin = new Thickness(0, 0, 4, 0) };
                var bNext = new Button { Content = "Next", Padding = new Thickness(8, 2, 8, 2), FontSize = 11.2 };
                bPrev.Click += (_, _) => { _previewPageIndex = (_previewPageIndex - 1 + _engine.PageCount) % _engine.PageCount; TriggerDeskewPreview(); };
                bNext.Click += (_, _) => { _previewPageIndex = (_previewPageIndex + 1) % _engine.PageCount; TriggerDeskewPreview(); };
                nav.Children.Add(bPrev);
                nav.Children.Add(bNext);
                DockPanel.SetDock(nav, Dock.Right);
                pHdr.Children.Add(nav);
            }
            pHdr.Children.Add(_previewPageLabel);
            prevPanel.Children.Add(pHdr);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _beforeImg = new Image { Height = 195, Stretch = Stretch.Uniform };
            _afterImg = new Image { Height = 195, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(_beforeImg, BitmapScalingMode.HighQuality);
            RenderOptions.SetBitmapScalingMode(_afterImg, BitmapScalingMode.HighQuality);

            Border MakeBox(string cap, Image im)
            {
                var b = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(7) };
                b.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
                b.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock { Text = cap, FontSize = 11.2, FontWeight = FontWeights.SemiBold, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 4) });
                sp.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(235, 237, 242)), CornerRadius = new CornerRadius(4), Padding = new Thickness(4), Child = im });
                b.Child = sp;
                return b;
            }
            Border c1 = MakeBox("Before (Original)", _beforeImg);
            Border c2 = MakeBox("After (Cleaned Preview)", _afterImg);
            Grid.SetColumn(c1, 0); Grid.SetColumn(c2, 2);
            grid.Children.Add(c1); grid.Children.Add(c2);
            prevPanel.Children.Add(grid);

            _previewInfoText = new TextBlock { Text = "Analyzing page...", FontSize = 11.3, Opacity = 0.80, Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap };
            prevPanel.Children.Add(_previewInfoText);

            Grid.SetRow(prevPanel, 2);
            body.Children.Add(prevPanel);

            _chkA4.Click += (_, _) => TriggerDeskewPreview();
            _chkDeskew.Click += (_, _) => TriggerDeskewPreview();
            _chkContrast.Click += (_, _) => TriggerDeskewPreview();
            Loaded += (_, _) => TriggerDeskewPreview();
            Closed += (_, _) => { _isClosed = true; _prevCts?.Cancel(); _prevCts?.Dispose(); _prevCts = null; };
        }

        var rngStack = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        rngStack.Children.Add(new TextBlock { Text = $"Pages to process (All or e.g. 1-{Math.Min(5, _totalPages)}):", FontSize = 11.8, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 4) });
        _rangeBox = new TextBox { Text = "All", FontSize = 12.2 };
        rngStack.Children.Add(_rangeBox);
        Grid.SetRow(rngStack, 3);
        body.Children.Add(rngStack);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        footer.Children.Add(new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) });
        var applyBtn = new Button { Content = "Apply & Clean Pages", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        applyBtn.Click += (_, _) =>
        {
            if (!NormalizeToA4 && !AutoDeskewScans && !EnhanceScanContrast)
            {
                MessageBox.Show(this, "Select at least one cleanup option.", "Deskew & Normalize", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                string raw = _rangeBox.Text.Trim();
                TargetPageIndices = string.IsNullOrEmpty(raw) || raw.Equals("All", StringComparison.OrdinalIgnoreCase)
                    ? Enumerable.Range(0, _totalPages).ToList()
                    : PdfOperations.ParsePageRanges(raw, _totalPages);
                DialogResult = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Invalid Page Range", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        footer.Children.Add(applyBtn);
        Grid.SetRow(footer, 4);
        body.Children.Add(footer);
    }

    private async void TriggerDeskewPreview()
    {
        if (_engine is null || _beforeImg is null || _afterImg is null) return;
        _prevCts?.Cancel();
        _prevCts?.Dispose();
        _prevCts = new CancellationTokenSource();
        CancellationToken ct = _prevCts.Token;

        int pIdx = _previewPageIndex;
        bool doA4 = NormalizeToA4, doDeskew = AutoDeskewScans, doContrast = EnhanceScanContrast;
        if (_previewPageLabel is not null)
            _previewPageLabel.Text = $"Live Before / After Preview (Page {pIdx + 1} / {_engine.PageCount})";
        if (_previewInfoText is not null) _previewInfoText.Text = "Analyzing tilt & contrast...";

        try
        {
            var res = await Task.Run(() =>
            {
                PdfPageSize sz = _engine.PageSizes[pIdx];
                double scDk = Math.Min(560.0 / Math.Max(1.0, sz.WidthPt), 720.0 / Math.Max(1.0, sz.HeightPt));
                int pxW = Math.Max(64, (int)Math.Round(sz.WidthPt * scDk));
                int pxH = Math.Max(64, (int)Math.Round(sz.HeightPt * scDk));
                BitmapSource orig = _engine.RenderPage(pIdx, pxW, pxH, rotationSteps: 0, dpi: 96, forPrint: true, lcdText: false);
                bool isScan = _engine.GetPageText(pIdx).Trim().Length < 25;
                double skew = (doDeskew && isScan) ? PdfOperations.DetectPageSkewDegrees(_engine, pIdx) : 0.0;

                BitmapSource after = orig;
                if (doContrast && isScan)
                    after = PdfOperations.EnhanceScannedBitmapContrast(after);
                if (Math.Abs(skew) >= 0.5)
                {
                    var rot = new TransformedBitmap(after, new RotateTransform(-skew));
                    rot.Freeze();
                    after = rot;
                }
                string sizeStr = $"{sz.WidthPt / 72.0:0.0}×{sz.HeightPt / 72.0:0.0} in";
                string targetStr = doA4 ? (sz.WidthPt > sz.HeightPt ? "A4 Landscape" : "A4 Portrait") : "Original size";
                string scanStr = isScan
                    ? (Math.Abs(skew) >= 0.5 ? $"Scan detected • Tilt {skew:+0.0;-0.0}° -> 0.0°" : "Scan detected • Already straight (0.0°)")
                    : "Digital vector page • Stays 100% crisp vector";
                return (orig, after, $"{sizeStr} -> {targetStr}  •  {scanStr}{(doContrast && isScan ? " • Contrast boosted" : "")}");
            }, ct);
            if (_isClosed || ct.IsCancellationRequested) return;
            _beforeImg.Source = res.orig;
            _afterImg.Source = res.after;
            if (_previewInfoText is not null) _previewInfoText.Text = res.Item3;
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppLogger.Warn("PagePrep", "Deskew preview failed", ex.Message);
            if (!_isClosed && !ct.IsCancellationRequested && _previewInfoText is not null)
                _previewInfoText.Text = $"Preview unavailable: {ex.Message}";
        }
    }
}


// ===========================================================================
// 10. Manage Clickable Hyperlinks Dialog
// ===========================================================================
public sealed class ManageLinksDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly int _pageIndex;
    private readonly ListBox _linkList;
    private readonly RadioButton _rbUrl;
    private readonly RadioButton _rbPage;
    private readonly TextBox _urlBox;
    private readonly TextBox _targetPageBox;
    private readonly ComboBox _posCombo;
    private readonly CheckBox _chkBorder;
    private readonly Button _updateLinkBtn;
    private readonly Button _testLinkBtn;
    private readonly PdfRect? _selectedTextRect;
    private List<PdfPageLinkInfo> _links = [];

    public byte[]? UpdatedPdfBytes { get; private set; }
    public int? JumpToPageRequested { get; private set; }

    public ManageLinksDialog(PdfEngine engine, int pageIndex, PdfRect? selectedTextRect = null, string? selectedTextPreview = null)
    {
        _engine = engine;
        _pageIndex = Math.Clamp(pageIndex, 0, Math.Max(0, engine.PageCount - 1));
        _selectedTextRect = selectedTextRect;

        Grid body = DialogChrome.CreateShell(this, $"Hyperlinks — Page {_pageIndex + 1} of {engine.PageCount}", 640, 550, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _linkList = new ListBox { Tag = $"No clickable links on Page {_pageIndex + 1} yet" };
        _linkList.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Delete) { e.Handled = true; DeleteSelectedLink(); } };
        _linkList.SelectionChanged += (_, _) => PopulateFromSelectedLink();

        Border linksCard = DialogChrome.SectionCard($"Existing Clickable Links (Page {_pageIndex + 1})", null, _linkList);
        Grid.SetRow(linksCard, 0);
        body.Children.Add(linksCard);

        var form = new StackPanel();
        var typeRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        _rbUrl = new RadioButton { Content = "External Website URL", IsChecked = true, Margin = new Thickness(0, 0, 16, 0), FontSize = 12 };
        _rbPage = new RadioButton { Content = "Jump to Internal PDF Page", IsChecked = false, FontSize = 12 };
        typeRow.Children.Add(_rbUrl);
        typeRow.Children.Add(_rbPage);
        form.Children.Add(typeRow);

        var targetGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        targetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
        targetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        targetGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.7, GridUnitType.Star) });

        _urlBox = new TextBox { Text = "https://", FontSize = 12 };
        _targetPageBox = new TextBox { Text = "1", FontSize = 12, IsEnabled = false };
        Grid.SetColumn(_urlBox, 0);
        Grid.SetColumn(_targetPageBox, 2);
        targetGrid.Children.Add(_urlBox);
        targetGrid.Children.Add(_targetPageBox);
        form.Children.Add(targetGrid);

        var posRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        posRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        posRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        posRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _posCombo = new ComboBox { FontSize = 12 };
        if (_selectedTextRect is not null)
        {
            string snip = string.IsNullOrWhiteSpace(selectedTextPreview) ? "Selected Text" : selectedTextPreview.Trim();
            if (snip.Length > 26) snip = snip[..26] + "...";
            _posCombo.Items.Add($"Selected Text on Page (\"{snip}\")");
        }
        _posCombo.Items.Add("Top Header Strip");
        _posCombo.Items.Add("Center Banner Area");
        _posCombo.Items.Add("Bottom Footer Strip");
        _posCombo.Items.Add("Bottom Right Corner");
        _posCombo.SelectedIndex = _selectedTextRect is not null ? 0 : 2;
        Grid.SetColumn(_posCombo, 0);

        _chkBorder = new CheckBox { Content = "Show blue link border", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, FontSize = 11.8 };
        Grid.SetColumn(_chkBorder, 2);
        posRow.Children.Add(_posCombo);
        posRow.Children.Add(_chkBorder);
        form.Children.Add(posRow);

        var addBtnRow = new WrapPanel { Orientation = Orientation.Horizontal };
        var addLinkBtn = new Button { Content = "+ Add Link", Padding = new Thickness(12, 5, 12, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 4) };
        addLinkBtn.Click += (_, _) => AddLink();
        _updateLinkBtn = new Button { Content = "Update Selected", Padding = new Thickness(10, 5, 10, 5), IsEnabled = false, Margin = new Thickness(0, 0, 6, 4) };
        _updateLinkBtn.Click += (_, _) => UpdateSelectedLink();
        _testLinkBtn = new Button { Content = "Open / Jump", Padding = new Thickness(10, 5, 10, 5), IsEnabled = false, Margin = new Thickness(0, 0, 6, 4) };
        _testLinkBtn.Click += (_, _) => TestSelectedLink();
        var delLinkBtn = new Button { Content = "Delete Selected", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 4) };
        delLinkBtn.Click += (_, _) => DeleteSelectedLink();
        addBtnRow.Children.Add(addLinkBtn);
        addBtnRow.Children.Add(_updateLinkBtn);
        addBtnRow.Children.Add(_testLinkBtn);
        addBtnRow.Children.Add(delLinkBtn);
        form.Children.Add(addBtnRow);

        Border addCard = DialogChrome.SectionCard("Add or Edit Link", null, form, margin: new Thickness(0, 0, 0, 2));
        Grid.SetRow(addCard, 1);
        body.Children.Add(addCard);

        var closeBtn = new Button { Content = "Done", IsDefault = true, IsCancel = true, Padding = new Thickness(18, 6, 18, 6) };
        Border actionBar = DialogChrome.CreateActionBar(null, [closeBtn]);
        Grid.SetRow(actionBar, 2);
        body.Children.Add(actionBar);

        _rbUrl.Checked += (_, _) => SyncType();
        _rbPage.Checked += (_, _) => SyncType();

        RefreshLinks(_engine.RawBytes);
    }

    private void SyncType()
    {
        bool isUrl = _rbUrl.IsChecked == true;
        _urlBox.IsEnabled = isUrl;
        _targetPageBox.IsEnabled = !isUrl;
    }

    private void RefreshLinks(byte[] currentBytes)
    {
        _linkList.Items.Clear();
        try
        {
            _links = PdfOperations.ListPageLinks(currentBytes, _engine.OpenedPassword, _pageIndex);
            foreach (PdfPageLinkInfo l in _links)
                _linkList.Items.Add($"{(l.IsExternalUrl ? "[URL]" : "[Page]")}  {l.TargetLabel}   ({l.Rect.Left:0},{l.Rect.Bottom:0} -> {l.Rect.Right:0},{l.Rect.Top:0})");
        }
        catch (Exception ex)
        {
            _linkList.Items.Add($"(Could not list links: {ex.Message})");
        }
        PopulateFromSelectedLink();
    }

    private void PopulateFromSelectedLink()
    {
        int sel = _linkList.SelectedIndex;
        bool valid = sel >= 0 && sel < _links.Count;
        _updateLinkBtn.IsEnabled = valid;
        _testLinkBtn.IsEnabled = valid;
        if (!valid) return;
        PdfPageLinkInfo l = _links[sel];
        if (l.IsExternalUrl)
        {
            _rbUrl.IsChecked = true;
            _urlBox.Text = l.Url ?? l.TargetLabel;
        }
        else
        {
            _rbPage.IsChecked = true;
            _targetPageBox.Text = (l.TargetPageIndex >= 0 ? l.TargetPageIndex + 1 : 1).ToString();
        }
        SyncType();
    }

    private void AddLink()
    {
        try
        {
            byte[] src = UpdatedPdfBytes ?? _engine.RawBytes;
            PdfPageSize sz = _engine.PageSizes[_pageIndex];
            double mX = Math.Min(48.0, Math.Max(6.0, sz.WidthPt * 0.1));
            double mY = Math.Min(30.0, Math.Max(6.0, sz.HeightPt * 0.08));
            double stripH = Math.Min(26.0, Math.Max(14.0, sz.HeightPt - mY * 2.0));
            double brW = Math.Min(174.0, Math.Max(32.0, sz.WidthPt - mX * 2.0));
            int presetIdx = _selectedTextRect is not null ? _posCombo.SelectedIndex - 1 : _posCombo.SelectedIndex;
            PdfRect r = (_selectedTextRect is PdfRect selRect && _posCombo.SelectedIndex == 0)
                ? selRect
                : presetIdx switch
                {
                    0 => new PdfRect(mX, sz.HeightPt - mY, Math.Max(mX + 20.0, sz.WidthPt - mX), Math.Max(mY, sz.HeightPt - mY - stripH)),
                    1 => new PdfRect(sz.WidthPt * 0.25, sz.HeightPt * 0.54, sz.WidthPt * 0.75, sz.HeightPt * 0.48),
                    3 => new PdfRect(Math.Max(mX, sz.WidthPt - mX - brW), mY + stripH, Math.Max(mX + 20.0, sz.WidthPt - mX), mY),
                    _ => new PdfRect(mX, mY + stripH, Math.Max(mX + 20.0, sz.WidthPt - mX), mY)
                };

            byte[] next;
            if (_rbUrl.IsChecked == true)
            {
                string url = ValidateAndNormalizeExternalUrl(_urlBox.Text);
                next = PdfOperations.AddPageLink(src, _engine.OpenedPassword, _pageIndex, r, url, -1, _chkBorder.IsChecked == true);
            }
            else
            {
                if (!int.TryParse(_targetPageBox.Text.Trim(), out int tp) || tp < 1 || tp > _engine.PageCount)
                    throw new FormatException($"Enter a target page between 1 and {_engine.PageCount}.");
                next = PdfOperations.AddPageLink(src, _engine.OpenedPassword, _pageIndex, r, null, tp - 1, _chkBorder.IsChecked == true);
            }

            UpdatedPdfBytes = next;
            RefreshLinks(next);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Add Hyperlink", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    internal static string ValidateAndNormalizeExternalUrl(string rawInput)
    {
        string url = (rawInput ?? string.Empty).Trim();
        if (url.Length < 4 || url.Equals("https://", StringComparison.OrdinalIgnoreCase) || url.Equals("http://", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Enter a valid destination URL (e.g. https://incometax.gov.in).");
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? rawUri))
        {
            if (rawUri.Scheme != Uri.UriSchemeHttp && rawUri.Scheme != Uri.UriSchemeHttps && !rawUri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Only http://, https://, and mailto: links are allowed.");
        }
        else if (!url.Contains("://", StringComparison.Ordinal) && !url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps && !uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)) ||
            (uri.Scheme != "mailto" && string.IsNullOrWhiteSpace(uri.Host)))
        {
            throw new ArgumentException("Only http://, https://, and mailto: links are allowed.");
        }
        return uri.AbsoluteUri;
    }

    internal static bool ConfirmOpenExternalLink(Window? owner, string safeUrl)
    {
        string displayUrl = safeUrl.Length > 260 ? safeUrl[..257] + "..." : safeUrl;
        string msg =
            "This PDF is trying to open an external link:\n\n" +
            displayUrl + "\n\n" +
            "Opening links from untrusted documents may expose you to phishing or unsafe websites. Only proceed if you trust this destination.\n\n" +
            "Do you want to open this link?";
        const string caption = "Security Warning — Open External Link";
        MessageBoxResult res = owner is not null
            ? MessageBox.Show(owner, msg, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(msg, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        return res == MessageBoxResult.Yes;
    }

    private void UpdateSelectedLink()
    {
        int sel = _linkList.SelectedIndex;
        if (sel < 0 || sel >= _links.Count) return;
        try
        {
            byte[] src = UpdatedPdfBytes ?? _engine.RawBytes;
            byte[] next;
            if (_rbUrl.IsChecked == true)
            {
                string url = ValidateAndNormalizeExternalUrl(_urlBox.Text);
                next = PdfOperations.UpdatePageLink(src, _engine.OpenedPassword, _pageIndex, _links[sel].Index, url, -1, _chkBorder.IsChecked == true);
            }
            else
            {
                if (!int.TryParse(_targetPageBox.Text.Trim(), out int tp) || tp < 1 || tp > _engine.PageCount)
                    throw new FormatException($"Enter a target page between 1 and {_engine.PageCount}.");
                next = PdfOperations.UpdatePageLink(src, _engine.OpenedPassword, _pageIndex, _links[sel].Index, null, tp - 1, _chkBorder.IsChecked == true);
            }
            UpdatedPdfBytes = next;
            RefreshLinks(next);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Update Hyperlink", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void TestSelectedLink()
    {
        int sel = _linkList.SelectedIndex;
        if (sel < 0 || sel >= _links.Count) return;
        PdfPageLinkInfo l = _links[sel];
        try
        {
            if (l.IsExternalUrl && !string.IsNullOrWhiteSpace(l.Url))
            {
                string safeUrl = ValidateAndNormalizeExternalUrl(l.Url);
                if (!ConfirmOpenExternalLink(this, safeUrl))
                    return;
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(safeUrl) { UseShellExecute = true });
            }
            else if (l.TargetPageIndex >= 0 && l.TargetPageIndex < _engine.PageCount)
            {
                JumpToPageRequested = l.TargetPageIndex + 1;
                Close();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Open Hyperlink", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void DeleteSelectedLink()
    {
        int sel = _linkList.SelectedIndex;
        if (sel < 0 || sel >= _links.Count) return;
        try
        {
            byte[] src = UpdatedPdfBytes ?? _engine.RawBytes;
            byte[] next = PdfOperations.DeletePageLink(src, _engine.OpenedPassword, _pageIndex, _links[sel].Index);
            UpdatedPdfBytes = next;
            RefreshLinks(next);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Delete Hyperlink", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
