using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace KoraKagaz;

/// <summary>
/// A preview made by the tool itself: the page is taken out of the document, the real tool runs on it, and the outcome is shown.
/// So the preview cannot differ from the result. Works in the background, the last request wins.
/// </summary>
internal sealed class ResultPreview
{
    private readonly Func<int, byte[]> _pageAlone;
    private readonly Image _target;
    private readonly DispatcherTimer _wait = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private (int Page, byte[] Bytes)? _single;
    private int _request;
    private int _page;
    private Func<byte[], byte[]>? _change;

    /// <summary>Only this part of the page, as seen, in points. Null shows the whole page.</summary>
    internal System.Windows.Rect? Part { get; set; }

    /// <summary>The picture for the last request is on screen.</summary>
    internal event Action? Shown;

    internal BitmapSource? Picture => _target.Source as BitmapSource;

    internal ResultPreview(PdfEngine engine, Image target)
        : this(page => PdfOperations.ExtractPages(engine.RawBytes, engine.OpenedPassword, [page]), target) { }

    /// <summary>For tools that are not shown on a page of the document: an empty sheet of this size, in points.</summary>
    internal ResultPreview(int width, int height, Image target) : this(_ => EmptySheet(width, height), target) { }

    private ResultPreview(Func<int, byte[]> pageAlone, Image target)
    {
        _pageAlone = pageAlone;
        _target = target;
        _wait.Tick += (_, _) => { _wait.Stop(); AsyncSafe.FireAndForget(DrawAsync, "Preview", "Draw the result"); };
        target.Unloaded += (_, _) => { _wait.Stop(); _request++; };
    }

    /// <param name="change">Runs on a PDF that has only this page. Null shows the page as it is.</param>
    internal void Show(int page, Func<byte[], byte[]>? change)
    {
        (_page, _change) = (page, change);
        _request++;
        _wait.Stop();
        _wait.Start();
    }

    private async Task DrawAsync()
    {
        (int request, int page, Func<byte[], byte[]>? change) = (_request, _page, _change);
        System.Windows.Rect? part = Part;
        try
        {
            byte[]? single = _single is { } s && s.Page == page ? s.Bytes : null;
            (BitmapSource picture, byte[] bytes) = await Task.Run(() =>
            {
                byte[] one = single ?? _pageAlone(page);
                return (Draw(one, change, part), one);
            });
            if (request != _request) return;
            _single = (page, bytes);
            _target.Source = picture;
            Shown?.Invoke();
        }
        catch (ObjectDisposedException) { /* Document closed while this was running */ }
        catch (Exception ex) { AppLogger.Warn("Preview", "The result could not be drawn", ex.Message); }
    }

    internal static BitmapSource Draw(byte[] onePage, Func<byte[], byte[]>? change, System.Windows.Rect? part = null)
    {
        using var engine = PdfEngine.OpenBytes(change is null ? onePage : change(onePage), "preview.pdf", "preview.pdf");
        if (part is not { } seen) return engine.RenderThumbnail(0, 900);
        const double Sharp = 2.5;
        PdfPageSize size = engine.PageSizes[0];
        seen.Intersect(new System.Windows.Rect(0, 0, size.WidthPt, size.HeightPt));
        if (seen.IsEmpty) return engine.RenderThumbnail(0, 900);
        return engine.RenderPageClipped(0, (int)(size.WidthPt * Sharp), (int)(size.HeightPt * Sharp), (int)(seen.X * Sharp), (int)(seen.Y * Sharp),
            Math.Max(8, (int)(seen.Width * Sharp)), Math.Max(8, (int)(seen.Height * Sharp)), 0, 72 * Sharp, forPrint: false, lcdText: false);
    }

    private static byte[] EmptySheet(int width, int height)
    {
        using var pdf = new PdfSharp.Pdf.PdfDocument();
        PdfSharp.Pdf.PdfPage page = pdf.AddPage();
        (page.Width, page.Height) = (PdfSharp.Drawing.XUnit.FromPoint(width), PdfSharp.Drawing.XUnit.FromPoint(height));
        using var data = new System.IO.MemoryStream();
        pdf.Save(data);
        return data.ToArray();
    }
}
