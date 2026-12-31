using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using Image = System.Windows.Controls.Image;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;
using ToggleButton = System.Windows.Controls.Primitives.ToggleButton;
namespace KoraKagaz;

public sealed class ImageEditorDialog : FluentWindow
{
    private enum EditorTool { Crop, KeepSubject, RemoveBg, MagicWand, ManualEraser, ManualRestore }
    private enum CropDrag { None, Move, TL, TR, BL, BR }

    private readonly BitmapSource _rawSource;
    private readonly string _fileName;

    private readonly Image _previewImage;
    private readonly Border _canvasBackdrop;
    private readonly Canvas _overlayCanvas;
    private readonly TextBlock _hintText;
    private readonly TextBlock _dimText;

    private readonly ToggleButton _btnToolCrop, _btnToolKeep, _btnToolRemove, _btnToolWand, _btnToolErase, _btnToolRestore;
    private readonly ComboBox _bgModeCombo;
    private readonly Slider _tolSlider, _featherSlider, _brushSlider, _brightSlider, _contrastSlider, _sharpSlider, _opacitySlider;
    private readonly ComboBox _colorModeCombo;
    private readonly ComboBox _backdropCombo;
    private readonly Button _autoSubjectBtn;

    private EditorTool _tool = EditorTool.Crop;
    private Rect _cropNorm = new(0, 0, 1, 1);
    private int _rotSteps;
    private bool _flipH, _flipV;
    private bool _autoCenterSubject;
    private readonly List<MaskStroke> _strokes = [];
    private readonly List<WandSeed> _wands = [];
    private readonly List<bool> _actionHistoryIsWand = [];

    private MaskStroke? _activeStroke;
    private CropDrag _cropDrag = CropDrag.None;
    private Point _cropStartNorm;
    private Rect _cropOrigNorm;
    private CancellationTokenSource? _renderCts;
    private Task _activeRenderTask = Task.CompletedTask;
    private bool _isClosed;

    public BitmapSource? ResultImage { get; private set; }
    public ImageEditConfig? ResultConfig { get; private set; }

    public ImageEditorDialog(BitmapSource rawSource, string fileName, ImageEditConfig? initialConfig = null)
    {
        _rawSource = rawSource;
        _fileName = string.IsNullOrWhiteSpace(fileName) ? "Image" : fileName;

        if (initialConfig is not null)
        {
            _cropNorm = initialConfig.CropNorm;
            _rotSteps = initialConfig.RotationSteps;
            _flipH = initialConfig.FlipH;
            _flipV = initialConfig.FlipV;
            _autoCenterSubject = initialConfig.AutoCenterSubject;
            if (initialConfig.Strokes is not null)
            {
                _strokes.AddRange(initialConfig.Strokes);
                for (int i = 0; i < initialConfig.Strokes.Count; i++) _actionHistoryIsWand.Add(false);
            }
            if (initialConfig.WandSeeds is not null)
            {
                _wands.AddRange(initialConfig.WandSeeds);
                for (int i = 0; i < initialConfig.WandSeeds.Count; i++) _actionHistoryIsWand.Add(true);
            }
        }

        Grid body = DialogChrome.CreateShell(this, $"Edit Photo or Stamp — {_fileName}", 980, 650, resizable: true, iconKey: "image");
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var mainGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });

        // --- LEFT PANE: Interactive Canvas + Tool Strip ---
        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var toolBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        ToggleButton MakeToolBtn(string label, string tip, EditorTool t)
        {
            var tb = new ToggleButton
            {
                Content = label,
                ToolTip = tip,
                Margin = new Thickness(0, 0, 4, 4),
                Style = DialogChrome.ButtonLook("AtelierPillToggle")
            };
            tb.Click += (_, _) => SelectTool(t);
            toolBar.Children.Add(tb);
            return tb;
        }
        _btnToolCrop = MakeToolBtn("Crop", "Drag corners to crop the photo", EditorTool.Crop);
        _btnToolKeep = MakeToolBtn("Keep", "Paint over what should stay", EditorTool.KeepSubject);
        _btnToolRemove = MakeToolBtn("Remove", "Paint over background that should go", EditorTool.RemoveBg);
        _btnToolWand = MakeToolBtn("Magic Wand", "Click a leftover piece of background to remove it", EditorTool.MagicWand);
        _btnToolErase = MakeToolBtn("Eraser", "Rub out by hand", EditorTool.ManualEraser);
        _btnToolRestore = MakeToolBtn("Restore", "Paint the original back", EditorTool.ManualRestore);

        var undoStrokeBtn = new Button { Content = "Undo", Margin = new Thickness(6, 0, 4, 4), ToolTip = "Undo last brush/wand stroke", Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        undoStrokeBtn.Click += (_, _) => UndoLastMaskAction();
        undoStrokeBtn.OnlyWhen(() => _actionHistoryIsWand.Count > 0);
        var clearMaskBtn = new Button { Content = "Clear Mask", Margin = new Thickness(0, 0, 4, 4), ToolTip = "Clear all keep/remove/wand strokes", Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        clearMaskBtn.Click += (_, _) => { _strokes.Clear(); _wands.Clear(); _actionHistoryIsWand.Clear(); _autoCenterSubject = false; TriggerRender(); };
        var autoTrimBtn = new Button { Content = "Auto-Trim", Margin = new Thickness(0, 0, 0, 4), ToolTip = "Tightly crop away transparent margins", Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
        autoTrimBtn.Click += (_, _) => AutoTrimTransparentMargins();
        toolBar.Children.Add(undoStrokeBtn);
        toolBar.Children.Add(clearMaskBtn);
        toolBar.Children.Add(autoTrimBtn);

        Grid.SetRow(toolBar, 0);
        leftGrid.Children.Add(toolBar);

        var stageHost = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
            ClipToBounds = true
        };
        stageHost.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        stageHost.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        var centerBox = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _canvasBackdrop = new Border
        {
            Background = BuildCheckerboardBrush(),
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 128, 128, 128)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true
        };
        var imgLayer = new Grid();
        _previewImage = new Image { Stretch = Stretch.Uniform, MaxWidth = 520, MaxHeight = 415 };
        RenderOptions.SetBitmapScalingMode(_previewImage, BitmapScalingMode.HighQuality);
        _overlayCanvas = new Canvas { Background = Brushes.Transparent, ClipToBounds = true };
        _overlayCanvas.MouseLeftButtonDown += Overlay_MouseDown;
        _overlayCanvas.MouseMove += Overlay_MouseMove;
        _overlayCanvas.MouseLeftButtonUp += Overlay_MouseUp;
        _overlayCanvas.LostMouseCapture += (_, _) => { _cropDrag = CropDrag.None; _activeStroke = null; };
        _previewImage.SizeChanged += (_, _) => RedrawOverlay();

        imgLayer.Children.Add(_previewImage);
        imgLayer.Children.Add(_overlayCanvas);
        _canvasBackdrop.Child = imgLayer;
        centerBox.Children.Add(_canvasBackdrop);
        stageHost.Child = centerBox;
        Grid.SetRow(stageHost, 1);
        leftGrid.Children.Add(stageHost);

        var statusRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        _hintText = new TextBlock { FontSize = 11.5, Opacity = 0.80, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _dimText = new TextBlock { FontSize = 11.5, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        DockPanel.SetDock(_dimText, Dock.Right);
        statusRow.Children.Add(_dimText);
        statusRow.Children.Add(_hintText);
        Grid.SetRow(statusRow, 2);
        leftGrid.Children.Add(statusRow);

        Grid.SetColumn(leftGrid, 0);
        mainGrid.Children.Add(leftGrid);

        // --- RIGHT PANE: Background Removal & Photo Adjustments ---
        var controlsScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var rStack = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        rStack.Children.Add(DialogChrome.SectionLabel("Background:"));
        _bgModeCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        _bgModeCombo.Items.Add("None");
        _bgModeCombo.Items.Add("Automatic");
        _bgModeCombo.Items.Add("For scans with shadows");
        _bgModeCombo.Items.Add("By hand with the brushes");
        _bgModeCombo.SelectedIndex = initialConfig is not null ? (int)initialConfig.BgMode : 0;
        rStack.Children.Add(_bgModeCombo);

        _autoSubjectBtn = new Button
        {
            Content = "Find the Object by Itself",
            Padding = new Thickness(10, 5, 10, 5),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 5),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _autoSubjectBtn.Click += (_, _) =>
        {
            _bgModeCombo.SelectedIndex = (int)BgRemovalMode.SubjectSelection;
            _autoCenterSubject = true;
            SelectTool(EditorTool.KeepSubject);
            TriggerRender();
        };
        rStack.Children.Add(_autoSubjectBtn);

        Slider AddSlider(string label, double min, double max, double val, string suffix)
        {
            var hdr = new DockPanel { Margin = new Thickness(0, 1, 0, 0) };
            hdr.Children.Add(new TextBlock { Text = label, FontSize = 11.5, Opacity = 0.84 });
            var valTxt = new TextBlock { Text = $"{val:0}{suffix}", FontSize = 11.5, Opacity = 0.80, HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(valTxt, Dock.Right);
            hdr.Children.Add(valTxt);
            rStack.Children.Add(hdr);

            var sl = new Slider { Minimum = min, Maximum = max, Value = val, Margin = new Thickness(0, 0, 0, 2) };
            sl.ValueChanged += (_, _) => { valTxt.Text = $"{sl.Value:0}{suffix}"; TriggerRender(); };
            rStack.Children.Add(sl);
            return sl;
        }

        _tolSlider = AddSlider("Strength:", 5, 90, initialConfig?.BgTolerance ?? 32, "");
        _featherSlider = AddSlider("Edge Smooth / Feather:", 0, 3, initialConfig?.FeatherPx ?? 1, " px");
        _brushSlider = AddSlider("Brush Size:", 2, 14, 5, "%");

        rStack.Children.Add(DialogChrome.SectionLabel("Transform & Crop:"));
        var transRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        void AddMiniBtn(string txt, Action act, Func<bool>? when = null)
        {
            var b = new Button { Content = txt, Margin = new Thickness(0, 0, 5, 4), Style = DialogChrome.ButtonLook("AtelierSmallBtn") };
            b.Click += (_, _) => { act(); TriggerRender(); };
            if (when is not null) b.OnlyWhen(when);
            transRow.Children.Add(b);
        }
        AddMiniBtn("Rotate L", () => _rotSteps = (_rotSteps + 3) % 4);
        AddMiniBtn("Rotate R", () => _rotSteps = (_rotSteps + 1) % 4);
        AddMiniBtn("Flip H", () => _flipH = !_flipH);
        AddMiniBtn("Flip V", () => _flipV = !_flipV);
        AddMiniBtn("Reset Crop", () => _cropNorm = new Rect(0, 0, 1, 1), () => _cropNorm != new Rect(0, 0, 1, 1));
        rStack.Children.Add(transRow);

        rStack.Children.Add(DialogChrome.SectionLabel("Photo Adjustments:"));
        _brightSlider = AddSlider("Brightness:", -50, 50, initialConfig?.Brightness ?? 0, "");
        _contrastSlider = AddSlider("Contrast:", -50, 50, initialConfig?.Contrast ?? 0, "");
        _sharpSlider = AddSlider("Sharpness / Ink Crispness:", 0, 100, initialConfig?.Sharpness ?? 0, "%");
        _opacitySlider = AddSlider("Opacity:", 15, 100, (initialConfig?.Opacity ?? 1.0) * 100.0, "%");

        var rowMode = new Grid { Margin = new Thickness(0, 2, 0, 4) };
        rowMode.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowMode.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        rowMode.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cmSp = new StackPanel();
        cmSp.Children.Add(new TextBlock { Text = "Colours:", FontSize = 11.5, Opacity = 0.82, Margin = new Thickness(0, 0, 0, 3) });
        _colorModeCombo = new ComboBox();
        _colorModeCombo.Items.Add("Original");
        _colorModeCombo.Items.Add("Grayscale");
        _colorModeCombo.Items.Add("Black ink only");
        _colorModeCombo.SelectedIndex = initialConfig is not null ? (int)initialConfig.ColorMode : 0;
        cmSp.Children.Add(_colorModeCombo);
        Grid.SetColumn(cmSp, 0);
        rowMode.Children.Add(cmSp);

        var bdSp = new StackPanel();
        bdSp.Children.Add(new TextBlock { Text = "Preview Backdrop:", FontSize = 11.5, Opacity = 0.82, Margin = new Thickness(0, 0, 0, 3) });
        _backdropCombo = new ComboBox();
        _backdropCombo.Items.Add("Squares");
        _backdropCombo.Items.Add("White");
        _backdropCombo.Items.Add("Dark");
        _backdropCombo.SelectedIndex = 0;
        bdSp.Children.Add(_backdropCombo);
        Grid.SetColumn(bdSp, 2);
        rowMode.Children.Add(bdSp);
        rStack.Children.Add(rowMode);

        controlsScroll.Content = rStack;
        Grid.SetColumn(controlsScroll, 2);
        mainGrid.Children.Add(controlsScroll);

        Grid.SetRow(mainGrid, 0);
        body.Children.Add(mainGrid);

        var footer = new DockPanel { LastChildFill = false };
        var leftBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var resetAllBtn = new Button { Content = "Reset All Edits", Margin = new Thickness(0, 0, 8, 0), Style = DialogChrome.ButtonLook("AtelierBtn") };
        resetAllBtn.Click += (_, _) => ResetAll();
        var saveLibBtn = new Button { Content = "Save to Library", ToolTip = "Keeps this picture for the next time", Style = DialogChrome.ButtonLook("AtelierBtn") };
        int saved = -1; // until something is changed, saving again would only make a second copy
        saveLibBtn.OnlyWhen(() => { bool same = saved == _edits; if (!same) saveLibBtn.Content = "Save to Library"; return !same; });
        saveLibBtn.Click += (_, _) =>
        {
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                BitmapSource processed = ImageStudioEngine.RenderEdited(_rawSource, BuildCurrentConfig(includeCrop: true), maxPreviewSide: 0);
                string label = System.IO.Path.GetFileNameWithoutExtension(_fileName);
                SavedImageLibrary.SaveImage(processed, string.IsNullOrWhiteSpace(label) ? "Saved Image" : label);
                saveLibBtn.Content = "Saved ✓";
                saved = _edits;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not save image to library: {ex.Plain()}", "Saved Image Library", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }
        };
        leftBtns.Children.Add(resetAllBtn);
        leftBtns.Children.Add(saveLibBtn);
        DockPanel.SetDock(leftBtns, Dock.Left);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        cancelBtn.Margin = new Thickness(0, 0, 8, 0);
        var applyBtn = DialogChrome.PrimaryButton("Place on PDF", (_, _) => ConfirmApply());
        rightBtns.Children.Add(cancelBtn);
        rightBtns.Children.Add(applyBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);

        footer.Children.Add(leftBtns);
        footer.Children.Add(rightBtns);
        Grid.SetRow(footer, 1);
        body.Children.Add(footer);

        _bgModeCombo.SelectionChanged += (_, _) =>
        {
            if (_bgModeCombo.SelectedIndex == (int)BgRemovalMode.SubjectSelection && _strokes.Count == 0)
                _autoCenterSubject = true;
            TriggerRender();
        };
        _colorModeCombo.SelectionChanged += (_, _) => TriggerRender();
        _backdropCombo.SelectionChanged += (_, _) => UpdateBackdrop();

        SelectTool(EditorTool.Crop);
        Loaded += (_, _) => TriggerRender();
        Closed += (_, _) => { _isClosed = true; _renderCts?.Cancel(); _renderCts?.Dispose(); _renderCts = null; };
    }

    private void SelectTool(EditorTool t)
    {
        _tool = t;
        _btnToolCrop.IsChecked = t == EditorTool.Crop;
        _btnToolKeep.IsChecked = t == EditorTool.KeepSubject;
        _btnToolRemove.IsChecked = t == EditorTool.RemoveBg;
        _btnToolWand.IsChecked = t == EditorTool.MagicWand;
        _btnToolErase.IsChecked = t == EditorTool.ManualEraser;
        _btnToolRestore.IsChecked = t == EditorTool.ManualRestore;

        if (t is EditorTool.KeepSubject or EditorTool.RemoveBg && _bgModeCombo.SelectedIndex != (int)BgRemovalMode.SubjectSelection)
            _bgModeCombo.SelectedIndex = (int)BgRemovalMode.SubjectSelection;

        _hintText.Text = t switch
        {
            EditorTool.Crop => "Drag the blue corners to crop. Keep and Remove cut the object out.",
            EditorTool.KeepSubject => "Keep: Paint green strokes on the object to keep (auto-isolates from background).",
            EditorTool.RemoveBg => "- Remove Background: Paint red strokes on tough background regions to remove.",
            EditorTool.MagicWand => "Magic Wand: Click inside trapped background pockets (e.g. inside letters) to flood-remove.",
            EditorTool.ManualEraser => "Manual Eraser: Paint directly to erase stray pixels to transparent.",
            _ => "Manual Restore: Paint directly to bring back original foreground pixels."
        };
        _overlayCanvas.Cursor = t == EditorTool.Crop ? Cursors.Cross : Cursors.Pen;
        TriggerRender();
    }

    private void UpdateBackdrop()
    {
        _canvasBackdrop.Background = _backdropCombo.SelectedIndex switch
        {
            1 => Brushes.White,
            2 => new SolidColorBrush(Color.FromRgb(32, 34, 40)),
            _ => BuildCheckerboardBrush()
        };
    }

    private static Brush BuildCheckerboardBrush()
    {
        var grp = new DrawingGroup();
        grp.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(228, 230, 234)), null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        var dark = new SolidColorBrush(Color.FromRgb(196, 200, 208));
        grp.Children.Add(new GeometryDrawing(dark, null, new RectangleGeometry(new Rect(0, 0, 8, 8))));
        grp.Children.Add(new GeometryDrawing(dark, null, new RectangleGeometry(new Rect(8, 8, 8, 8))));
        var brush = new DrawingBrush(grp) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute };
        brush.Freeze();
        return brush;
    }

    private ImageEditConfig BuildCurrentConfig(bool includeCrop)
        => new(
            CropNorm: includeCrop ? _cropNorm : new Rect(0, 0, 1, 1),
            RotationSteps: _rotSteps,
            FlipH: _flipH,
            FlipV: _flipV,
            Brightness: (int)Math.Round(_brightSlider.Value),
            Contrast: (int)Math.Round(_contrastSlider.Value),
            Sharpness: (int)Math.Round(_sharpSlider.Value),
            ColorMode: (PhotoColorMode)Math.Clamp(_colorModeCombo.SelectedIndex, 0, 2),
            BgMode: (BgRemovalMode)Math.Clamp(_bgModeCombo.SelectedIndex, 0, 3),
            BgTolerance: (int)Math.Round(_tolSlider.Value),
            FeatherPx: (int)Math.Round(_featherSlider.Value),
            AutoCenterSubject: _autoCenterSubject,
            Opacity: _opacitySlider.Value / 100.0,
            Strokes: _strokes.ToList(),
            WandSeeds: _wands.ToList());

    private int _edits;

    private void TriggerRender()
    {
        _edits++;
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = new CancellationTokenSource();
        CancellationToken ct = _renderCts.Token;

        bool applyCropNow = _tool != EditorTool.Crop;
        ImageEditConfig cfg = BuildCurrentConfig(includeCrop: applyCropNow);
        _activeRenderTask = RenderPreviewAsync(cfg, ct);
    }

    private async Task RenderPreviewAsync(ImageEditConfig cfg, CancellationToken ct)
    {
        try
        {
            BitmapSource bmp = await Task.Run(() => ImageStudioEngine.RenderEdited(_rawSource, cfg, maxPreviewSide: 640), ct);
            if (_isClosed || ct.IsCancellationRequested) return;
            _previewImage.Source = bmp;
            int outW = Math.Max(1, (int)Math.Round((_rotSteps % 2 == 1 ? _rawSource.PixelHeight : _rawSource.PixelWidth) * _cropNorm.Width));
            int outH = Math.Max(1, (int)Math.Round((_rotSteps % 2 == 1 ? _rawSource.PixelWidth : _rawSource.PixelHeight) * _cropNorm.Height));
            _dimText.Text = $"Output: {outW} \u00d7 {outH} px";
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => { if (!_isClosed) RedrawOverlay(); });
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex)
        {
            if (!_isClosed && !ct.IsCancellationRequested)
                _hintText.Text = $"Preview error: {ex.Plain()}";
        }
    }

    internal async Task WaitForPreviewAsync()
    {
        if (_activeRenderTask.IsCompleted && _previewImage.Source is null)
            TriggerRender();
        try { await _activeRenderTask; } catch (OperationCanceledException) { /* Expected cancellation during teardown */ } catch (Exception) { /* Superseded preview task */ }
    }

    private void RedrawOverlay()
    {
        _overlayCanvas.Children.Clear();
        double w = _previewImage.ActualWidth;
        double h = _previewImage.ActualHeight;
        if (w < 10 || h < 10) return;
        _overlayCanvas.Width = w;
        _overlayCanvas.Height = h;

        if (_tool == EditorTool.Crop)
        {
            double x = _cropNorm.Left * w;
            double y = _cropNorm.Top * h;
            double cw = _cropNorm.Width * w;
            double ch = _cropNorm.Height * h;

            var shade = new SolidColorBrush(Color.FromArgb(125, 0, 0, 0));
            void AddShade(double sx, double sy, double sw, double sh)
            {
                if (sw <= 0.5 || sh <= 0.5) return;
                var r = new Rectangle { Width = sw, Height = sh, Fill = shade, IsHitTestVisible = false };
                Canvas.SetLeft(r, sx); Canvas.SetTop(r, sy);
                _overlayCanvas.Children.Add(r);
            }
            AddShade(0, 0, w, y);
            AddShade(0, y + ch, w, h - (y + ch));
            AddShade(0, y, x, ch);
            AddShade(x + cw, y, w - (x + cw), ch);

            var frame = new Rectangle
            {
                Width = Math.Max(4, cw),
                Height = Math.Max(4, ch),
                Stroke = new SolidColorBrush(Color.FromRgb(42, 132, 255)),
                StrokeThickness = 2.0,
                Fill = Brushes.Transparent,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(frame, x); Canvas.SetTop(frame, y);
            _overlayCanvas.Children.Add(frame);

            foreach (Point pt in new[] { new Point(x, y), new Point(x + cw, y), new Point(x, y + ch), new Point(x + cw, y + ch) })
            {
                var handle = new Rectangle
                {
                    Width = 10, Height = 10,
                    Fill = Brushes.White,
                    Stroke = new SolidColorBrush(Color.FromRgb(42, 132, 255)),
                    StrokeThickness = 2.0,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(handle, pt.X - 5);
                Canvas.SetTop(handle, pt.Y - 5);
                _overlayCanvas.Children.Add(handle);
            }
        }
        else if (_tool is EditorTool.KeepSubject or EditorTool.RemoveBg)
        {
            double minSide = Math.Min(w, h);
            foreach (MaskStroke st in _strokes)
            {
                if (st.IsHardManual || st.PointsNorm.Count == 0) continue;
                var pl = new Polyline
                {
                    Stroke = new SolidColorBrush(st.IsKeep ? Color.FromArgb(145, 34, 197, 94) : Color.FromArgb(145, 239, 68, 68)),
                    StrokeThickness = Math.Max(3.0, st.RadiusNorm * minSide * 2.0),
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    IsHitTestVisible = false
                };
                foreach (Point p in st.PointsNorm)
                    pl.Points.Add(new Point(p.X * w, p.Y * h));
                if (pl.Points.Count == 1)
                    pl.Points.Add(new Point(pl.Points[0].X + 0.5, pl.Points[0].Y + 0.5));
                _overlayCanvas.Children.Add(pl);
            }
        }
    }

    private Rect? _cropBefore;

    private void Overlay_MouseDown(object sender, MouseButtonEventArgs e)
    {
        double w = _overlayCanvas.ActualWidth, h = _overlayCanvas.ActualHeight;
        if (w < 10 || h < 10) return;
        Point pos = e.GetPosition(_overlayCanvas);
        Point norm = new(Math.Clamp(pos.X / w, 0, 1), Math.Clamp(pos.Y / h, 0, 1));

        if (_tool == EditorTool.Crop)
        {
            Rect rDip = new(_cropNorm.Left * w, _cropNorm.Top * h, _cropNorm.Width * w, _cropNorm.Height * h);
            const double hit = 14.0;
            if ((pos - rDip.TopLeft).Length <= hit) _cropDrag = CropDrag.TL;
            else if ((pos - rDip.TopRight).Length <= hit) _cropDrag = CropDrag.TR;
            else if ((pos - rDip.BottomLeft).Length <= hit) _cropDrag = CropDrag.BL;
            else if ((pos - rDip.BottomRight).Length <= hit) _cropDrag = CropDrag.BR;
            else if (rDip.Contains(pos)) _cropDrag = CropDrag.Move;
            else
            {
                _cropBefore = _cropNorm;
                _cropNorm = new Rect(norm.X, norm.Y, 0.04, 0.04);
                _cropDrag = CropDrag.BR;
            }
            _cropStartNorm = norm;
            _cropOrigNorm = _cropNorm;
            _overlayCanvas.CaptureMouse();
            RedrawOverlay();
            return;
        }

        if (_tool == EditorTool.MagicWand)
        {
            _wands.Add(new WandSeed(norm.X, norm.Y, (int)Math.Round(_tolSlider.Value)));
            _actionHistoryIsWand.Add(true);
            TriggerRender();
            return;
        }

        bool isKeep = _tool is EditorTool.KeepSubject or EditorTool.ManualRestore;
        bool isHard = _tool is EditorTool.ManualEraser or EditorTool.ManualRestore;
        _activeStroke = new MaskStroke(isKeep, isHard, _brushSlider.Value / 100.0 * 0.5, [norm]);
        _strokes.Add(_activeStroke);
        _actionHistoryIsWand.Add(false);
        _overlayCanvas.CaptureMouse();
        RedrawOverlay();
    }

    private void Overlay_MouseMove(object sender, MouseEventArgs e)
    {
        double w = _overlayCanvas.ActualWidth, h = _overlayCanvas.ActualHeight;
        if (w < 10 || h < 10) return;
        Point pos = e.GetPosition(_overlayCanvas);
        Point norm = new(Math.Clamp(pos.X / w, 0, 1), Math.Clamp(pos.Y / h, 0, 1));

        if (_cropDrag != CropDrag.None)
        {
            double dx = norm.X - _cropStartNorm.X;
            double dy = norm.Y - _cropStartNorm.Y;
            double l = _cropOrigNorm.Left, t = _cropOrigNorm.Top, r = _cropOrigNorm.Right, b = _cropOrigNorm.Bottom;
            const double minSpan = 0.06;
            switch (_cropDrag)
            {
                case CropDrag.Move:
                    double cw = r - l, ch = b - t;
                    l = Math.Clamp(l + dx, 0, 1 - cw);
                    t = Math.Clamp(t + dy, 0, 1 - ch);
                    r = l + cw; b = t + ch;
                    break;
                case CropDrag.TL: l = Math.Clamp(l + dx, 0, r - minSpan); t = Math.Clamp(t + dy, 0, b - minSpan); break;
                case CropDrag.TR: r = Math.Clamp(r + dx, l + minSpan, 1); t = Math.Clamp(t + dy, 0, b - minSpan); break;
                case CropDrag.BL: l = Math.Clamp(l + dx, 0, r - minSpan); b = Math.Clamp(b + dy, t + minSpan, 1); break;
                case CropDrag.BR: r = Math.Clamp(r + dx, l + minSpan, 1); b = Math.Clamp(b + dy, t + minSpan, 1); break;
            }
            _cropNorm = new Rect(l, t, r - l, b - t);
            RedrawOverlay();
            return;
        }

        if (_activeStroke is not null)
        {
            Point last = _activeStroke.PointsNorm[^1];
            if ((norm - last).Length >= 0.008)
            {
                _activeStroke.PointsNorm.Add(norm);
                RedrawOverlay();
            }
        }
    }

    private void Overlay_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_cropDrag != CropDrag.None)
        {
            _cropDrag = CropDrag.None;
            if (_cropBefore is { } before && _cropNorm.Width <= 0.0601 && _cropNorm.Height <= 0.0601) _cropNorm = before; // a click beside the frame, not a new one
            _cropBefore = null;
            if (_overlayCanvas.IsMouseCaptured) _overlayCanvas.ReleaseMouseCapture();
            TriggerRender();
            return;
        }
        if (_activeStroke is not null)
        {
            _activeStroke = null;
            if (_overlayCanvas.IsMouseCaptured) _overlayCanvas.ReleaseMouseCapture();
            TriggerRender();
        }
    }

    private void UndoLastMaskAction()
    {
        if (_actionHistoryIsWand.Count == 0) return;
        bool wasWand = _actionHistoryIsWand[^1];
        _actionHistoryIsWand.RemoveAt(_actionHistoryIsWand.Count - 1);
        if (wasWand && _wands.Count > 0) _wands.RemoveAt(_wands.Count - 1);
        else if (!wasWand && _strokes.Count > 0) _strokes.RemoveAt(_strokes.Count - 1);
        TriggerRender();
    }

    private void AutoTrimTransparentMargins()
    {
        try
        {
            BitmapSource cur = ImageStudioEngine.RenderEdited(_rawSource, BuildCurrentConfig(includeCrop: true), maxPreviewSide: 640);
            Rect trimmed = ImageStudioEngine.ComputeAutoTrimCropNorm(cur, _cropNorm);
            if (trimmed == _cropNorm) { _hintText.Text = "There is no see-through margin to trim. Remove the background first, or drag the corners."; return; }
            _cropNorm = trimmed;
            TriggerRender();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ImageStudio", "Auto-trim skipped", ex.Message);
            _hintText.Text = "The margin could not be found. Drag the corners instead.";
        }
    }

    private void ResetAll()
    {
        _cropNorm = new Rect(0, 0, 1, 1);
        _rotSteps = 0; _flipH = false; _flipV = false;
        _autoCenterSubject = false;
        _strokes.Clear(); _wands.Clear(); _actionHistoryIsWand.Clear();
        _bgModeCombo.SelectedIndex = 0;
        _tolSlider.Value = 32;
        _featherSlider.Value = 1;
        _brightSlider.Value = 0;
        _contrastSlider.Value = 0;
        _sharpSlider.Value = 0;
        _opacitySlider.Value = 100;
        _colorModeCombo.SelectedIndex = 0;
        TriggerRender();
    }

    private void ConfirmApply()
    {
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            ImageEditConfig finalCfg = BuildCurrentConfig(includeCrop: true);
            ResultConfig = finalCfg;
            ResultImage = ImageStudioEngine.RenderEdited(_rawSource, finalCfg, maxPreviewSide: 0);
            Mouse.OverrideCursor = null;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            MessageBox.Show(this, $"Could not process photo: {ex.Plain()}", "Edit Photo", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
