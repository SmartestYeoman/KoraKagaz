using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace KoraKagaz;

// Files dragged over the home screen: it shows what can be done with exactly these files, and the drop decides
public partial class MainWindow
{
    private sealed record DropChoice(string Icon, string Name, string Text, Func<Task> Run, bool Main = false);

    // A tool started by a drop works on the dropped file instead of asking for one
    private string? _droppedForTool;
    private string? _dropChoicesFor;
    private Border? _dropTarget;

    private List<DropChoice> DropChoicesFor(string[] files, FileFacts? facts = null)
    {
        files = files.Where(f => ClassifyDroppedFile(f) != DroppedFileCategory.Unsupported).ToArray();
        int Of(DroppedFileCategory c) => files.Count(f => ClassifyDroppedFile(f) == c);
        int n = files.Length, pdfs = Of(DroppedFileCategory.Pdf), images = Of(DroppedFileCategory.Image), zips = Of(DroppedFileCategory.ArchiveZip);
        var list = new List<DropChoice>();
        void Add(string icon, string name, string text, Action run) => list.Add(new(icon, name, text, () => { run(); return Task.CompletedTask; }));
        void WithFile(Action<object, RoutedEventArgs> tool)
        {
            _droppedForTool = files[0];
            try { tool(this, new RoutedEventArgs()); }
            finally { _droppedForTool = null; }
        }

        if (n == 0) return list;
        if (zips < n)
            list.Add(new("open",
                pdfs == n ? n == 1 ? "Open" : n == 2 ? "Open Both" : $"Open All {n}" : images == n ? n == 1 ? "Open as PDF" : "One PDF from the Pictures" : "Open as PDF",
                pdfs == n ? n == 1 ? "Read and edit it" : "Each in its own tab" : images == n && n > 1 ? "One picture on each page" : "The original stays as it is",
                () => HandleUniversalFileDropAsync(files, 0), Main: true));

        if (n == 1 && pdfs == 1)
        {
            void ThenIn(string icon, string name, string text, RoutedEventHandler tool) => list.Add(new(icon, name, text, () => OpenThenAsync(files[0], tool)));
            if (facts is null or { Scan: true, HasWords: false }) Add("ocr", "Read a Scan (OCR)", facts is null ? "Make scanned text searchable" : "Make its text searchable", () => WithFile(OcrPdf_Click));
            Add("compress", "Compress", facts is null or { Locked: true } or { Size: > 40L * 1024 * 1024 } ? "Make it smaller" : "Finding out how small it gets...", () => WithFile(CompressPdf_Click));
            if (facts is { Locked: false })
            {
                ThenIn("export", "To Word", "Looks the same, can be edited", ExportWord_Click);
                ThenIn("table", "To Excel", "Tables with real numbers", ExportExcel_Click);
            }
            if (facts is null or { Pages: > 1 }) Add("split", "Split", facts is null ? "Into several files" : $"Its {facts.Pages} pages into several files", () => WithFile(SplitPdf_Click));
            if (facts is { Protected: true }) ThenIn("lock", "Password", "Take the protection off or change it", Tool("password").Open);
        }
        if (n > 1 && pdfs == n)
        {
            Add("merge", "Merge", "Join them into one PDF", () => ShowMergeDialog(files));
            if (n == 2)
                list.Add(new("reconcile", "Reconcile", "Compare them entry by entry", async () =>
                {
                    await OpenPdfFilesAsync(files);
                    ReconcileDocuments_Click(this, new RoutedEventArgs());
                }));
        }
        if (n > 1 || zips > 0)
            Add("annexure", "Build a Pack", "One file with index and page numbers", () => OpenAnnexureCompilerDialog(files));
        if (images == 0)
            Add("redact", "Redact", "Black out private data for good", () => OpenBulkRedactZipDialog(files));
        return list;
    }

    /// <summary>Shows the choices while files are held over the home screen. False if these files cannot be used.</summary>
    internal bool ShowDropChoices(string[] files)
    {
        string key = string.Join('|', files);
        if (_dropChoicesFor == key) return HomeDropCards.Children.Count > 0;
        _dropChoicesFor = key;
        _dropTarget = null;
        HomeDropCards.Children.Clear();
        List<DropChoice> choices = DropChoicesFor(files);
        if (choices.Count == 0) { HomeDropLayer.Visibility = Visibility.Collapsed; return false; }

        int usable = files.Count(f => ClassifyDroppedFile(f) != DroppedFileCategory.Unsupported);
        HomeDropTitle.Text = usable == 1 ? Path.GetFileName(files.First(f => ClassifyDroppedFile(f) != DroppedFileCategory.Unsupported)) : $"{usable} files";
        HomeDropHint.Text = usable < files.Length ? $"Let go on what you want to do. {files.Length - usable} of the files cannot be used here." : "Let go on what you want to do, or anywhere else to look at it first";
        HomeDropCards.Columns = choices.Count is 1 or 2 or 4 ? 2 : 3;
        foreach (DropChoice c in choices)
        {
            var sign = AtelierIcons.Create(c.Icon, 28, "KoraKagazAccentTextBrush", 1.4);
            sign.HorizontalAlignment = HorizontalAlignment.Center;
            TextBlock name = HomeText(c.Name, 14, "KoraKagazInkBrush", FontWeights.SemiBold);
            name.HorizontalAlignment = HorizontalAlignment.Center;
            name.Margin = new Thickness(0, 11, 0, 3);
            TextBlock text = HomeText(c.Text, 11.8, "KoraKagazInk2Brush");
            text.TextWrapping = TextWrapping.Wrap;
            text.TextAlignment = TextAlignment.Center;
            var card = new Border
            {
                Tag = c, Width = 206, MinHeight = 134, Margin = new Thickness(7), Padding = new Thickness(12, 16, 12, 16), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1.5),
                Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { sign, name, text } }
            };
            card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderStrongBrush");
            HomeDropCards.Children.Add(card);
        }
        HomeDropLayer.Visibility = Visibility.Visible;
        MotionEffects.FadeSlideIn(HomeDropCards, 6);
        return true;
    }

    // The card under the pointer lights up; next to the cards the file is looked at first
    private void PointAtDropChoice(DragEventArgs? e)
    {
        Border? at = null;
        if (e is not null)
            foreach (Border b in HomeDropCards.Children)
                if (new Rect(b.RenderSize).Contains(e.GetPosition(b))) at = b;
        if (at is not null && ReferenceEquals(at, _dropTarget)) return;
        foreach (Border b in HomeDropCards.Children)
        {
            b.SetResourceReference(Border.BackgroundProperty, ReferenceEquals(b, at) ? "KoraKagazAccentSoftBrush" : "KoraKagazSurfaceElevBrush");
            b.SetResourceReference(Border.BorderBrushProperty, ReferenceEquals(b, at) ? "KoraKagazAccentBrush" : "KoraKagazBorderStrongBrush");
        }
        _dropTarget = at;
    }

    internal void HideDropChoices()
    {
        HomeDropLayer.Visibility = Visibility.Collapsed;
        HomeDropCards.Children.Clear();
        _dropChoicesFor = null;
        _dropTarget = null;
    }

    private bool TakeDropOnHome(DragEventArgs e)
    {
        if (HomeDropLayer.Visibility != Visibility.Visible) return false;
        PointAtDropChoice(e);
        var choice = _dropTarget?.Tag as DropChoice;
        string[] files = _dropChoicesFor?.Split('|') ?? [];
        HideDropChoices();
        if (choice is null)
        {
            Dispatcher.BeginInvoke(() => ShowChosenFiles(files));
            return files.Length > 0;
        }
        // Explorer waits until the drop has been answered, so the tool opens afterwards
        Dispatcher.BeginInvoke(() => RunUiAction("DropIntake", choice.Name, choice.Run));
        return true;
    }
}
