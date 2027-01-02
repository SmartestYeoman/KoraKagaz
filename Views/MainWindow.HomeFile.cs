using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace KoraKagaz;

// "Drop a file here, or click to choose one": the app looks at the file and offers what makes sense for exactly this one
public partial class MainWindow
{
    private CancellationTokenSource? _homeLook;
    private string[] _homeChosen = [];

    /// <summary>What was found in a file. <see cref="Smaller"/> is a real result, not a guess: the file was made smaller once to know it.</summary>
    internal sealed record FileFacts(int Pages, bool Locked, bool Protected, bool Signed, bool Scan, bool HasWords, long Size)
    {
        internal string Line => string.Join("  ·  ", new[]
        {
            Pages > 0 ? Pages == 1 ? "1 page" : $"{Pages} pages" : null,
            PdfOperations.FormatSizeShort(Size),
            Locked ? "needs a password to open" : null,
            Protected && !Locked ? "has restrictions" : null,
            Signed ? "signed with a certificate" : null,
            Scan ? HasWords ? "a scan with recognised text" : "a scan, its text cannot be searched yet" : null
        }.Where(s => s is not null));
    }

    internal static FileFacts LookAt(string path, CancellationToken ct = default)
    {
        long size = new FileInfo(path).Length;
        try
        {
            using PdfEngine e = PdfEngine.OpenFile(path);
            int sample = Math.Min(3, e.PageCount), scans = 0, words = 0;
            for (int i = 0; i < sample; i++)
            {
                ct.ThrowIfCancellationRequested();
                bool text = e.GetPageText(i).Trim().Length > 20;
                if (text) words++;
                if (e.IsScan(i) || (!text && e.ReadPictures(i).Covered > 0.4)) scans++;
            }
            return new(e.PageCount, false, e.IsEncrypted, e.SignatureCount > 0, sample > 0 && scans == sample, words > 0, size);
        }
        catch (PdfPasswordRequiredException) { return new(0, true, true, false, false, false, size); }
    }

    private void HomeAsk_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindVisualAncestor<Button>(d) is not null) return;
        ChooseHomeFile();
    }

    private void HomeAsk_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) || !ReferenceEquals(e.OriginalSource, HomeAskPanel)) return;
        e.Handled = true;
        ChooseHomeFile();
    }

    private void ChooseHomeFile()
    {
        var pick = new OpenFileDialog
        {
            Title = "Choose a File",
            Multiselect = true,
            Filter = "All files KoraKagaz can use|*.pdf;*.docx;*.xlsx;*.pptx;*.html;*.htm;*.md;*.csv;*.txt;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.webp;*.zip|PDF|*.pdf|All files|*.*"
        };
        DialogPathMemory.ApplyOpenDirectory(pick);
        if (Outside.Choose(pick, this) != true || pick.FileNames.Length == 0) return;
        DialogPathMemory.RememberOpenPath(pick.FileNames[0]);
        ShowChosenFiles(pick.FileNames);
    }

    private void HomeChosenClose_Click(object sender, RoutedEventArgs e) => HideChosenFiles();

    private void HideChosenFiles()
    {
        _homeLook?.Cancel();
        _homeChosen = [];
        HomeChosenPanel.Visibility = Visibility.Collapsed;
        HomeAskPanel.Visibility = Visibility.Visible;
        HomeFileFrame.StrokeDashArray = new DoubleCollection([5, 4]);
    }

    private void ShowDamaged(string path)
    {
        HomeChosenFacts.Text = "This file is damaged and cannot be read as it is.";
        HomeChosenTiles.Children.Clear();
        Button tile = HomeTile("undo", "Repair", "Rebuild it from what can still be read", "KoraKagazAccentTextBrush", () =>
        {
            HideChosenFiles();
            RunUiAction("Home", "Repair", () => { if (RebuildDamaged(path, null) is { } repaired) OpenEngine(repaired); return Task.CompletedTask; });
        });
        tile.SetResourceReference(BorderBrushProperty, "KoraKagazAccentBrush");
        HomeChosenTiles.Children.Add(tile);
    }

    internal void ShowChosenFiles(string[] files)
    {
        _homeLook?.Cancel();
        _homeLook = new CancellationTokenSource();
        CancellationToken ct = _homeLook.Token;
        string[] usable = files.Where(f => ClassifyDroppedFile(f) != DroppedFileCategory.Unsupported && File.Exists(f)).ToArray();
        if (usable.Length == 0)
        {
            MessageBox.Show(this, "KoraKagaz cannot use this kind of file.", "Choose a File", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _homeChosen = usable;
        string first = usable[0];
        bool onePdf = usable.Length == 1 && ClassifyDroppedFile(first) == DroppedFileCategory.Pdf;
        HomeChosenName.Text = usable.Length == 1 ? Path.GetFileName(first) : $"{usable.Length} files";
        HomeChosenName.ToolTip = string.Join('\n', usable.Take(20));
        long size = usable.Sum(f => new FileInfo(f).Length);
        HomeChosenFacts.Text = usable.Length == 1 ? $"{PdfOperations.FormatSizeShort(size)}{(onePdf ? "  ·  looking at it..." : "")}" : $"{PdfOperations.FormatSizeShort(size)} together{(usable.Length < files.Length ? $"  ·  {files.Length - usable.Length} cannot be used here" : "")}";
        var sign = AtelierIcons.Create(onePdf ? "createPdf" : usable.Length > 1 ? "annexure" : ClassifyDroppedFile(first) == DroppedFileCategory.Image ? "image" : "createPdf", 34, "KoraKagazInk3Brush", 1.3);
        sign.HorizontalAlignment = HorizontalAlignment.Center;
        sign.VerticalAlignment = VerticalAlignment.Center;
        HomeChosenPage.Child = sign;
        ShowChoices(null);
        HomeAskPanel.Visibility = Visibility.Collapsed;
        HomeChosenPanel.Visibility = Visibility.Visible;
        HomeFileFrame.StrokeDashArray = null;
        MotionEffects.FadeSlideIn(HomeChosenPanel, 6);
        if (onePdf) _ = LookCloserAsync(first, ct);
    }

    private void ShowChoices(FileFacts? facts)
    {
        HomeChosenTiles.Children.Clear();
        foreach (DropChoice c in DropChoicesFor(_homeChosen, facts))
        {
            Button tile = HomeTile(c.Icon, c.Name, c.Text, c.Main ? "KoraKagazAccentTextBrush" : "KoraKagazInfoBrush", () =>
            {
                HideChosenFiles();
                RunUiAction("Home", c.Name, c.Run);
            });
            if (c.Main) tile.SetResourceReference(BorderBrushProperty, "KoraKagazAccentBrush");
            HomeChosenTiles.Children.Add(tile);
        }
        SizeHomeTiles();
    }

    private async Task LookCloserAsync(string path, CancellationToken ct)
    {
        bool read = false; // from then on the file itself is known to be good
        try
        {
            Task<PagePreviews.Preview> page = PagePreviews.GetAsync(path, (int)Math.Ceiling(118 * VisualTreeHelper.GetDpi(this).DpiScaleX), ct);
            FileFacts facts = await Task.Run(() => LookAt(path, ct), ct);
            if (ct.IsCancellationRequested) return;
            read = true;
            HomeChosenFacts.Text = facts.Line;
            ShowChoices(facts);
            if ((await page).Picture is { } picture && !ct.IsCancellationRequested)
            {
                var image = new Image { Source = picture, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                HomeChosenPage.Child = image;
            }
            // Making it smaller once is the only honest way to say how small it gets
            if (facts.Locked || facts.Size > 40L * 1024 * 1024) return;
            long small = await Task.Run(() => PdfOperations.CompressSmart(File.ReadAllBytes(path), null, targetDpi: 150, jpegQuality: 72, ct).CompressedBytes, ct);
            if (ct.IsCancellationRequested) return;
            string found = small >= facts.Size * 0.95 ? "Already about as small as it gets" : $"To about {PdfOperations.FormatSizeShort(small)} instead of {PdfOperations.FormatSizeShort(facts.Size)}";
            foreach (Button tile in HomeChosenTiles.Children.OfType<Button>())
                if (System.Windows.Automation.AutomationProperties.GetName(tile) == "Compress" && tile.Tag is TextBlock line) { line.Text = found; tile.ToolTip = found; }
        }
        catch (OperationCanceledException) { /* another file was chosen, or a tool was started */ }
        catch (Exception ex)
        {
            AppLogger.Warn("Home", "Could not look into the chosen file", ex.Message);
            if (ct.IsCancellationRequested || read) return;
            if (ex is InvalidDataException) ShowDamaged(path);
            else HomeChosenFacts.Text = ex is IOException or UnauthorizedAccessException ? "This file cannot be read right now. Another program may be using it, or it was moved." : ex.Plain();
        }
    }
}
