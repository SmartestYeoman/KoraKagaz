using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

public enum ImagePdfPageMode { A4Fit, LetterFit, OriginalImageSize }

public static class ImagePdfService
{
    public static byte[] CreatePdfFromImageFiles(IReadOnlyList<string> imagePaths, ImagePdfPageMode mode = ImagePdfPageMode.A4Fit, double marginPt = 24.0, CancellationToken ct = default)
    {
        var bytesList = new List<byte[]>();
        foreach (string p in imagePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(p)) bytesList.Add(File.ReadAllBytes(p));
        }
        return CreatePdfFromImageBytes(bytesList, mode, marginPt, ct);
    }

    public static byte[] CreatePdfFromImageBytes(IReadOnlyList<byte[]> imageByteList, ImagePdfPageMode mode = ImagePdfPageMode.A4Fit, double marginPt = 24.0, CancellationToken ct = default)
    {
        if (imageByteList.Count == 0)
            throw new InvalidOperationException("No images provided.");

        using var doc = new PdfDocument();
        doc.Options.CompressContentStreams = true;
        doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
        doc.Options.Layout = PdfWriterLayout.Compact;
        doc.Info.Creator = $"KoraKagaz v{AppUpdaterService.CurrentVersion}";

        foreach (byte[] raw in imageByteList)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (encodedBytes, pxW, pxH) in DecodeImageFramesForPdf(raw))
            {
                ct.ThrowIfCancellationRequested();
                using var imgMs = new MemoryStream(encodedBytes, writable: false);
                using XImage ximg = XImage.FromStream(imgMs);

                double imgWpt = Math.Max(36.0, pxW * 72.0 / 96.0);
                double imgHpt = Math.Max(36.0, pxH * 72.0 / 96.0);

                PdfPage page = doc.AddPage();
                if (mode == ImagePdfPageMode.OriginalImageSize)
                {
                    page.Width = XUnit.FromPoint(imgWpt);
                    page.Height = XUnit.FromPoint(imgHpt);
                    using XGraphics gfx = XGraphics.FromPdfPage(page);
                    gfx.DrawImage(ximg, 0, 0, imgWpt, imgHpt);
                }
                else
                {
                    bool landscape = pxW > pxH * 1.15;
                    double pw = mode == ImagePdfPageMode.LetterFit ? 612.0 : 595.28;
                    double ph = mode == ImagePdfPageMode.LetterFit ? 792.0 : 841.89;
                    if (landscape) (pw, ph) = (ph, pw);

                    page.Width = XUnit.FromPoint(pw);
                    page.Height = XUnit.FromPoint(ph);
                    double m = Math.Clamp(marginPt, 0.0, 72.0);
                    double availW = Math.Max(36.0, pw - m * 2.0);
                    double availH = Math.Max(36.0, ph - m * 2.0);
                    double scale = Math.Min(availW / imgWpt, availH / imgHpt);
                    double drawW = imgWpt * scale;
                    double drawH = imgHpt * scale;
                    double ox = (pw - drawW) * 0.5;
                    double oy = (ph - drawH) * 0.5;

                    using XGraphics gfx = XGraphics.FromPdfPage(page);
                    gfx.DrawImage(ximg, ox, oy, drawW, drawH);
                }
            }
        }

        using var outMs = new MemoryStream();
        doc.Save(outMs, false);
        return outMs.ToArray();
    }

    public static async Task<List<string>> ExportPagesToImagesAsync(
        byte[] pdfBytes,
        string? password,
        IReadOnlyList<int> pageIndices,
        string outputFolder,
        string baseName,
        int dpi = 200,
        bool asJpeg = false,
        int jpegQuality = 90,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (pdfBytes is null || pdfBytes.Length == 0 || pageIndices.Count == 0) return [];
        Directory.CreateDirectory(outputFolder);
        int clampedDpi = Math.Clamp(dpi, 72, 600);
        var exported = new List<string>();

        using var eng = PdfEngine.OpenBytes(pdfBytes, "img_exp.pdf", "img_exp.pdf", password);
        string safeBase = string.IsNullOrWhiteSpace(baseName) ? "page" : baseName.Trim();
        foreach (char bad in Path.GetInvalidFileNameChars()) safeBase = safeBase.Replace(bad, '_');

        for (int i = 0; i < pageIndices.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            int p = pageIndices[i];
            if (p < 0 || p >= eng.PageCount) continue;
            progress?.Report($"Exporting page {p + 1} ({i + 1}/{pageIndices.Count}) at {clampedDpi} DPI...");

            PdfPageSize sz = eng.PageSizes[p];
            (int pxW, int pxH) = PdfOperations.ComputeUniformPixelSize(sz.WidthPt, sz.HeightPt, clampedDpi, minPx: 32, maxPx: 8000);

            string ext = asJpeg ? ".jpg" : ".png";
            string outPath = Path.Combine(outputFolder, $"{safeBase}_p{p + 1:D3}{ext}");

            await Task.Run(() =>
            {
                BitmapSource bmp = eng.RenderPage(p, pxW, pxH, rotationSteps: 0, dpi: clampedDpi, forPrint: true, lcdText: false);
                BitmapEncoder enc = asJpeg
                    ? new JpegBitmapEncoder { QualityLevel = Math.Clamp(jpegQuality, 60, 100) }
                    : new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                string tmpImg = $"{outPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var fs = File.Create(tmpImg))
                        enc.Save(fs);
                    File.Move(tmpImg, outPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmpImg)) { try { File.Delete(tmpImg); } catch (Exception) { /* Best-effort temp file cleanup */ } }
                }
            }, ct).ConfigureAwait(false);

            exported.Add(outPath);
        }

        AppLogger.Action("Convert", $"Exported {exported.Count} PDF page(s) as {(asJpeg ? "JPG" : "PNG")} @ {clampedDpi} DPI -> '{outputFolder}'");
        return exported;
    }

    private static List<(byte[] EncodedBytes, int PixelWidth, int PixelHeight)> DecodeImageFramesForPdf(byte[] raw)
    {
        var results = new List<(byte[], int, int)>();
        bool isRawJpeg = raw.Length >= 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF;

        using var ms = new MemoryStream(raw, writable: false);
        BitmapDecoder decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        int frameCount = Math.Max(1, decoder.Frames.Count);

        for (int fi = 0; fi < frameCount; fi++)
        {
            BitmapFrame frame = decoder.Frames[fi];
            ushort orient = ReadExifOrientation(frame);
            BitmapSource oriented = ApplyExifOrientation(frame, orient);

            if (isRawJpeg && frameCount == 1 && orient <= 1 && frame.Format != PixelFormats.Cmyk32)
            {
                results.Add((raw, oriented.PixelWidth, oriented.PixelHeight));
                continue;
            }

            using var outMs = new MemoryStream();
            if (isRawJpeg && frame.Format != PixelFormats.Cmyk32)
            {
                var jpgEnc = new JpegBitmapEncoder { QualityLevel = 92 };
                jpgEnc.Frames.Add(BitmapFrame.Create(oriented));
                jpgEnc.Save(outMs);
            }
            else
            {
                BitmapSource pngSrc = oriented;
                PixelFormat fmt = oriented.Format;
                if (fmt != PixelFormats.Bgra32 && fmt != PixelFormats.Pbgra32 &&
                    fmt != PixelFormats.Bgr32 && fmt != PixelFormats.Bgr24 &&
                    fmt != PixelFormats.Rgb24 && fmt != PixelFormats.Gray8 &&
                    fmt != PixelFormats.BlackWhite && fmt != PixelFormats.Indexed8)
                {
                    var converted = new FormatConvertedBitmap(oriented, PixelFormats.Bgra32, null, 0);
                    converted.Freeze();
                    pngSrc = converted;
                }
                var pngEnc = new PngBitmapEncoder();
                pngEnc.Frames.Add(BitmapFrame.Create(pngSrc));
                pngEnc.Save(outMs);
            }
            results.Add((outMs.ToArray(), oriented.PixelWidth, oriented.PixelHeight));
        }

        return results;
    }

    private static ushort ReadExifOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata meta)
            {
                object? val = meta.ContainsQuery("/app1/ifd/{ushort=274}")
                    ? meta.GetQuery("/app1/ifd/{ushort=274}")
                    : (meta.ContainsQuery("/ifd/{ushort=274}") ? meta.GetQuery("/ifd/{ushort=274}") : null);
                if (val is ushort u) return u;
                if (val is short s && s > 0) return (ushort)s;
            }
        }
        catch { /* Metadata absent or non-EXIF format */ }
        return 1;
    }

    private static BitmapSource ApplyExifOrientation(BitmapSource src, ushort orientation)
    {
        Transform? tx = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => new TransformGroup { Children = [new RotateTransform(90), new ScaleTransform(-1, 1)] },
            6 => new RotateTransform(90),
            7 => new TransformGroup { Children = [new RotateTransform(270), new ScaleTransform(-1, 1)] },
            8 => new RotateTransform(270),
            _ => null
        };
        if (tx is null) return src;
        var tb = new TransformedBitmap(src, tx);
        tb.Freeze();
        return tb;
    }
}

public sealed class ImagesToPdfDialog : FluentWindow
{
    private readonly ObservableCollection<string> _paths = [];
    private readonly ListBox _listBox;
    private readonly ComboBox _pageModeCombo;
    private readonly TextBox _marginBox;
    private readonly Button _createBtn;

    public List<string> SelectedImagePaths => [.. _paths];
    public ImagePdfPageMode PageMode => _pageModeCombo.SelectedIndex switch
    {
        1 => ImagePdfPageMode.LetterFit,
        2 => ImagePdfPageMode.OriginalImageSize,
        _ => ImagePdfPageMode.A4Fit
    };
    public double MarginPt => double.TryParse(_marginBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double m) ? Math.Clamp(m, 0, 72) : 24.0;

    public ImagesToPdfDialog()
    {
        Grid body = DialogChrome.CreateShell(this, "Create PDF from Images", 720, 560, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var addBtn = new Button { Content = "+ Add Images...", Padding = new Thickness(12, 5, 12, 5), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) };
        var upBtn = new Button { Content = "Move Up", Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(0, 0, 6, 0) };
        var downBtn = new Button { Content = "Move Down", Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(0, 0, 6, 0) };
        var remBtn = new Button { Content = "Remove", Padding = new Thickness(9, 5, 9, 5) };
        addBtn.Click += (_, _) => AddImages();
        upBtn.Click += (_, _) => Move(-1);
        downBtn.Click += (_, _) => Move(1);
        foreach (Button b in new[] { addBtn, upBtn, downBtn, remBtn }) topBar.Children.Add(b);
        Grid.SetRow(topBar, 0);
        body.Children.Add(topBar);

        _listBox = new ListBox
        {
            ItemsSource = _paths,
            MinHeight = 220,
            Margin = new Thickness(0, 0, 0, 10),
            Tag = "Drop images here or click '+ Add Images...' • Drag rows up/down to reorder"
        };
        ListBoxDragReorderBehavior.Attach(
            _listBox,
            _paths,
            onExternalFilesDropped: files =>
            {
                foreach (string f in files)
                {
                    if (MainWindow.ClassifyDroppedFile(f) == DroppedFileCategory.Image)
                        _paths.Add(f);
                }
                if (_createBtn is not null) _createBtn.IsEnabled = _paths.Count > 0;
            });
        Grid.SetRow(_listBox, 1);
        body.Children.Add(_listBox);

        var optRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
        optRow.Children.Add(new TextBlock { Text = "Page Fit:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        _pageModeCombo = new ComboBox { Width = 258, Margin = new Thickness(0, 0, 16, 0) };
        _pageModeCombo.Items.Add("A4 Fit (Auto Portrait / Landscape)");
        _pageModeCombo.Items.Add("US Letter Fit");
        _pageModeCombo.Items.Add("Original Image Size (No Margins)");
        _pageModeCombo.SelectedIndex = 0;
        optRow.Children.Add(_pageModeCombo);

        optRow.Children.Add(new TextBlock { Text = "Margin (pt):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        _marginBox = new TextBox { Text = "24", Width = 56 };
        optRow.Children.Add(_marginBox);
        Grid.SetRow(optRow, 2);
        body.Children.Add(optRow);

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        _createBtn = new Button { Content = "Create PDF...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold, IsEnabled = false };
        _createBtn.Click += (_, _) => { if (_paths.Count > 0) DialogResult = true; };
        remBtn.Click += (_, _) => { if (_listBox.SelectedIndex >= 0) { _paths.RemoveAt(_listBox.SelectedIndex); _createBtn.IsEnabled = _paths.Count > 0; } };
        _listBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Delete && _listBox.SelectedIndex >= 0) { e.Handled = true; _paths.RemoveAt(_listBox.SelectedIndex); _createBtn.IsEnabled = _paths.Count > 0; } };
        Border actionBar = DialogChrome.CreateActionBar(null, [cancelBtn, _createBtn]);
        Grid.SetRow(actionBar, 3);
        body.Children.Add(actionBar);
    }

    private void AddImages()
    {
        var d = new OpenFileDialog
        {
            Title = "Select Images to Combine into PDF",
            Multiselect = true,
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.webp|All Files (*.*)|*.*"
        };
        DialogPathMemory.ApplyOpenDirectory(d);
        if (d.ShowDialog(this) == true)
        {
            if (d.FileNames.Length > 0) DialogPathMemory.RememberOpenPath(d.FileNames[0]);
            foreach (string f in d.FileNames) _paths.Add(f);
            _createBtn.IsEnabled = _paths.Count > 0;
        }
    }

    private void Move(int delta)
    {
        int i = _listBox.SelectedIndex, n = i + delta;
        if (i < 0 || n < 0 || n >= _paths.Count) return;
        _paths.Move(i, n);
        _listBox.SelectedIndex = n;
    }
}

public sealed class ExportImagesDialog : FluentWindow
{
    private readonly TextBox _rangeBox;
    private readonly RadioButton _rbPng;
    private readonly RadioButton _rbJpg;
    private readonly ComboBox _dpiCombo;
    private readonly int _totalPages;

    public List<int> SelectedPages { get; private set; } = [];
    public bool ExportAsJpeg => _rbJpg.IsChecked == true;
    public int SelectedDpi => _dpiCombo.SelectedIndex switch { 0 => 150, 2 => 600, _ => 300 };

    public ExportImagesDialog(string fileName, int totalPages, int currentPage)
    {
        _totalPages = totalPages;
        Grid body = DialogChrome.CreateShell(this, "Export PDF Pages as Images", 500);
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = $"{fileName} — {totalPages} page(s)",
            Opacity = 0.78,
            Margin = new Thickness(0, 0, 0, 12),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        stack.Children.Add(DialogChrome.SectionLabel("Pages to export (All or e.g. 1-5, 8):"));
        _rangeBox = new TextBox { Text = totalPages <= 25 ? "All" : currentPage.ToString(), Margin = new Thickness(0, 0, 0, 12) };
        stack.Children.Add(_rangeBox);

        stack.Children.Add(DialogChrome.SectionLabel("Image Format:"));
        var fmtRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        _rbPng = new RadioButton { Content = "PNG (Lossless sharp text)", IsChecked = true, Margin = new Thickness(0, 0, 18, 0) };
        _rbJpg = new RadioButton { Content = "JPEG (Smaller file size)" };
        fmtRow.Children.Add(_rbPng);
        fmtRow.Children.Add(_rbJpg);
        stack.Children.Add(fmtRow);

        stack.Children.Add(DialogChrome.SectionLabel("Resolution (DPI):"));
        _dpiCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 16) };
        _dpiCombo.Items.Add("150 DPI — Fast / Screen Sharing");
        _dpiCombo.Items.Add("300 DPI — Crisp Print & Filing (Recommended)");
        _dpiCombo.Items.Add("600 DPI — Ultra High Resolution");
        _dpiCombo.SelectedIndex = 1;
        stack.Children.Add(_dpiCombo);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var exportBtn = new Button { Content = "Choose Folder & Export...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        exportBtn.Click += (_, _) =>
        {
            try
            {
                SelectedPages = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
                DialogResult = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Export Images", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        footer.Children.Add(cancelBtn);
        footer.Children.Add(exportBtn);
        stack.Children.Add(footer);
        body.Children.Add(stack);
    }
}
