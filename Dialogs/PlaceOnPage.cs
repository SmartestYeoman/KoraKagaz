using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace KoraKagaz;

/// <summary>The page with a frame where something will go. The frame can be drawn on the page with the mouse.</summary>
internal sealed class PlaceOnPage : Grid
{
    private readonly PdfEngine _engine;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly Canvas _canvas = new() { Background = Brushes.Transparent, Cursor = Cursors.Cross, ClipToBounds = true };
    private readonly Border _frame = new() { BorderThickness = new Thickness(1.6), CornerRadius = new CornerRadius(2), IsHitTestVisible = false };
    private readonly ResultPreview _preview;
    private int _page;
    private Rect _marked;
    private Point? _from;

    /// <summary>A frame was drawn, in points as the page is seen, from its upper left corner.</summary>
    internal event Action<Rect>? Drawn;

    internal PlaceOnPage(PdfEngine engine)
    {
        _engine = engine;
        _preview = new ResultPreview(engine, _image);
        var fill = new Border { Opacity = 0.1 };
        fill.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentBrush");
        _frame.Child = fill;
        _frame.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBrush");
        _canvas.Children.Add(_frame);
        AutomationProperties.SetName(this, "The page. Draw a frame where it should go");
        var sheet = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        sheet.Children.Add(_image);
        sheet.Children.Add(_canvas);
        Children.Add(sheet);
        _canvas.SizeChanged += (_, _) => Move(_marked);
        _canvas.MouseLeftButtonDown += (_, e) => { _from = e.GetPosition(_canvas); _canvas.CaptureMouse(); };
        _canvas.MouseMove += (_, e) => { if (_from is { } a) Move(Seen(a, e.GetPosition(_canvas))); };
        _canvas.MouseLeftButtonUp += (_, e) =>
        {
            if (_from is not { } a) return;
            Rect r = Seen(a, e.GetPosition(_canvas));
            _from = null;
            _canvas.ReleaseMouseCapture();
            if (r.Width >= 6 && r.Height >= 6) Drawn?.Invoke(r); else Move(_marked);
        };
        _canvas.LostMouseCapture += (_, _) => { if (_from is null) return; _from = null; Move(_marked); };
    }

    /// <param name="place">In points as seen, from the upper left corner of the page.</param>
    /// <param name="change">What is already on the page by now, see <see cref="ResultPreview.Show"/>.</param>
    internal void Show(int page, Rect place, Func<byte[], byte[]>? change)
    {
        (_page, _marked) = (page, place);
        Move(place);
        _preview.Show(page, change);
    }

    private void Move(Rect place)
    {
        PdfPageSize size = _engine.PageSizes[_page];
        double x = _canvas.ActualWidth / size.WidthPt, y = _canvas.ActualHeight / size.HeightPt;
        // A little outside, so that the border of what is placed stays in sight
        Canvas.SetLeft(_frame, place.X * x - 3);
        Canvas.SetTop(_frame, place.Y * y - 3);
        (_frame.Width, _frame.Height) = (place.Width * x + 6, place.Height * y + 6);
    }

    private Rect Seen(Point a, Point b)
    {
        PdfPageSize size = _engine.PageSizes[_page];
        double x = size.WidthPt / Math.Max(1, _canvas.ActualWidth), y = size.HeightPt / Math.Max(1, _canvas.ActualHeight);
        Rect r = new(new Point(a.X * x, a.Y * y), new Point(b.X * x, b.Y * y));
        r.Intersect(new Rect(0, 0, size.WidthPt, size.HeightPt));
        return r.IsEmpty ? new Rect() : r;
    }
}
