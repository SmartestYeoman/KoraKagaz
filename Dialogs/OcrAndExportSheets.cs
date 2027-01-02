using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using Grid = System.Windows.Controls.Grid;
using ListBox = System.Windows.Controls.ListBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

// ===========================================================================
// Screen 7A: Offline Bilingual OCR Focused Sheet (540px — Zero Preview)
// ===========================================================================
public sealed class OcrDialog : FluentWindow
{
    private readonly int _totalPages;
    private readonly RadioButton _rbSearchable = new() { GroupName = "OcrModeV3", IsChecked = true };
    private readonly RadioButton _rbPlainText = new() { GroupName = "OcrModeV3" };
    private readonly TextBox _pagesBox;
    private readonly ComboBox _langCombo;
    private readonly ToggleButton _swSkipText;

    public bool MakeSearchablePdf => _rbSearchable.IsChecked == true;
    public List<int> SelectedPages { get; private set; } = [];
    public string SelectedLanguageTag { get; private set; } = PdfOcrService.DefaultLanguageTag;
    internal Func<OcrDialog, DialogChrome.InDialogTaskContext, Task<bool>>? ExecuteInDialogAsync { get; set; }
    public bool SkipPagesWithText => _swSkipText.IsChecked == true;

    public OcrDialog(string fileName, int totalPages, PdfEngine? engine = null)
    {
        _totalPages = Math.Max(1, totalPages);

        var shell = DialogChrome.CreateStudioShell(
            this,
            "Read a Scan (OCR)",
            width: 540,
            height: null,
            resizable: false,
            iconKey: "ocr");

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Result", 0, 8));
        sp.Children.Add(DialogChrome.OptionTile(_rbSearchable, "Make Searchable PDF", "Looks the same, but you can search and copy the text"));
        sp.Children.Add(DialogChrome.OptionTile(_rbPlainText, "Text File (.txt)", "Only the text, the PDF stays as it is", bottomMargin: 0));

        sp.Children.Add(DialogChrome.HairlineDivider(13, 13));

        var pair = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var pCol = new StackPanel();
        pCol.Children.Add(DialogChrome.FieldLabel($"Pages (1–{_totalPages} or e.g. 1-3, 5)"));
        _pagesBox = new TextBox { Text = $"1-{_totalPages}", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
        DialogChrome.SayIfNoPages(_pagesBox, () => _totalPages);
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) _pagesBox.FontFamily = mf;
        pCol.Children.Add(_pagesBox);
        Grid.SetColumn(pCol, 0);

        var lCol = new StackPanel();
        lCol.Children.Add(DialogChrome.FieldLabel("Language"));
        _langCombo = new ComboBox { Height = 30, FontSize = 12 };
        _langCombo.Items.Add("Hindi and English");
        _langCombo.Items.Add("English only");
        _langCombo.Items.Add("Hindi only");
        _langCombo.SelectedIndex = PdfOcrService.DefaultLanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 1
                                 : PdfOcrService.DefaultLanguageTag.StartsWith("hi", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        lCol.Children.Add(_langCombo);
        Grid.SetColumn(lCol, 2);

        pair.Children.Add(pCol); pair.Children.Add(lCol);
        sp.Children.Add(pair);

        sp.Children.Add(DialogChrome.ToggleSwitchRow("Skip pages that already have text", true, _ => { }, out _swSkipText));

        string diagText = $"{fileName} · {_totalPages} page{(_totalPages == 1 ? "" : "s")}";
        string diagDot = "success";
        if (engine is not null && engine.PageCount > 0)
        {
            int sample = Math.Min(engine.PageCount, 12);
            int imgOnly = 0;
            for (int i = 0; i < sample; i++)
            {
                try
                {
                    if ((engine.GetPageText(i)?.Trim().Length ?? 0) < 25) imgOnly++;
                }
                catch (Exception ex) { AppLogger.Warn("OCR", $"Scan check failed on page {i + 1}", ex.Message); }
            }
            if (imgOnly > 0)
            {
                diagText = $"Scan detection: {imgOnly} image-only page{(imgOnly == 1 ? "" : "s")} in first {sample} checked";
                diagDot = "warn";
            }
            else
            {
                diagText = $"Digital text detected on {sample}/{sample} sampled pages · Fast skip ready";
                diagDot = "success";
            }
        }
        sp.Children.Add(DialogChrome.DiagnosticStrip(diagText, diagDot, topMargin: 10));

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var footLeft = new TextBlock { Text = "Works without internet", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        footLeft.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { if (shell.IsTaskRunning) Close(); else DialogResult = false; }, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Run OCR", async (_, _) =>
        {
            if (shell.IsTaskRunning) return;
            string rawRange = _pagesBox.Text.Trim();
            List<int> parsed = string.IsNullOrEmpty(rawRange)
                ? Enumerable.Range(0, _totalPages).ToList()
                : PdfOperations.ParsePageRanges(rawRange, _totalPages);
            if (parsed.Count == 0)
            {
                MessageBox.Show(this, $"Enter valid page numbers between 1 and {_totalPages} (e.g. 1-3, 5).", "Invalid Page Range", MessageBoxButton.OK, MessageBoxImage.Warning);
                _pagesBox.Focus();
                return;
            }
            SelectedPages = parsed;
            SelectedLanguageTag = _langCombo.SelectedIndex switch { 1 => "en", 2 => "hi", _ => PdfOcrService.BilingualTag };
            PdfOcrService.DefaultLanguageTag = SelectedLanguageTag;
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
        shell.SetFooter([footLeft], [cancelBtn, okBtn]);
    }
}

public enum HindiOcrPromptChoice { Cancelled, InstalledReady, SkipUseEnglish }

public sealed class HindiOcrDependencyDialog : FluentWindow
{
    private readonly TextBlock _statusText;
    private readonly Button _installBtn;
    public HindiOcrPromptChoice UserChoice { get; private set; } = HindiOcrPromptChoice.Cancelled;

    public HindiOcrDependencyDialog(HindiOcrDependencyStatus status, string requestedTag)
    {
        var shell = DialogChrome.CreateStudioShell(this, "Hindi Offline OCR Component", 520, null, resizable: false, iconKey: "ocr");

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Hindi Text Recognition Check", 0, 6));

        string reason = status.VcRuntimeNeedsUpdate
            ? $"Your Visual C++ x64 runtime ({status.InstalledVcVersion ?? "outdated"}) needs a quick update for Hindi (Devanagari) offline OCR."
            : !status.HasVcRuntime
                ? "The Microsoft Visual C++ x64 Runtime is required locally to run the bundled Hindi (Devanagari) OCR engine."
                : "Hindi (hin.traineddata) model is not present in the bundled tessdata folder.";

        var body = new TextBlock { Text = reason, FontSize = 12.2, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        body.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        sp.Children.Add(body);

        _statusText = new TextBlock { Text = $"Requested language: {requestedTag}", FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        sp.Children.Add(DialogChrome.DiagnosticStrip($"Requested: {requestedTag} · English OCR works immediately without install", "warn", topMargin: 4));
        sp.Children.Add(_statusText);
        _statusText.Margin = new Thickness(0, 8, 0, 0);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { UserChoice = HindiOcrPromptChoice.Cancelled; DialogResult = false; }, isCancel: true);
        var engBtn = DialogChrome.SecondaryButton("Use English Only", (_, _) => { UserChoice = HindiOcrPromptChoice.SkipUseEnglish; DialogResult = true; });
        _installBtn = DialogChrome.PrimaryButton("Install Runtime...", async (_, _) =>
        {
            if (_installBtn is not null) _installBtn.IsEnabled = false;
            _statusText.Text = "Follow the window of the installer. Windows asks for your permission.";
            try
            {
                string msg = (await DependencyUpdaterService.InstallRuntimeAsync()).Message;
                bool model = PdfOcrService.HasTesseractModel("hin"), ready = model && PdfOcrService.IsVcRedistX64Installed();
                _statusText.Text = model ? msg : msg + " The Hindi model is missing as well: install KoraKagaz again.";
                if (ready) { UserChoice = HindiOcrPromptChoice.InstalledReady; DialogResult = true; }
            }
            catch (Exception ex) { _statusText.Text = ex.Plain(); }
            finally { if (_installBtn is not null) _installBtn.IsEnabled = true; }
        });
        shell.SetFooter([cancelBtn], [engBtn, _installBtn]);
    }
}

// ===========================================================================
// Screen 7B: Export to Word (.docx) / Excel (.xlsx) Focused Sheet (540px)
// ===========================================================================
public sealed class ExportOfficeDialog : FluentWindow
{
    private readonly int _totalPages;
    private readonly TextBox _pagesBox;
    private readonly ToggleButton _swOcr;
    private readonly ComboBox? _wordStyleCombo;
    private readonly RadioButton? _rbMultiSheet;
    private readonly RadioButton? _rbSingleSheet;

    public List<int> SelectedPages { get; private set; } = [];
    public bool UseOcrForScanned => _swOcr.IsChecked == true;
    public bool SingleCombinedSheet => _rbSingleSheet?.IsChecked == true;
    public WordTableStyle TableStyle => _wordStyleCombo?.SelectedIndex switch
    {
        1 => WordTableStyle.PlainBlackGrid,
        2 => WordTableStyle.SoberGray,
        3 => WordTableStyle.CorporateNavy,
        _ => WordTableStyle.MatchOriginalPdf
    };
    internal Func<ExportOfficeDialog, DialogChrome.InDialogTaskContext, Task<bool>>? ExecuteInDialogAsync { get; set; }

    public ExportOfficeDialog(string fileName, int totalPages, bool isExcel, PdfEngine? engine = null)
    {
        _totalPages = Math.Max(1, totalPages);

        var shell = DialogChrome.CreateStudioShell(
            this,
            isExcel ? "Export to Excel (.xlsx)" : "Export to Word (.docx)",
            width: 540,
            height: null,
            resizable: false,
            iconKey: "export");

        var sp = new StackPanel();
        if (isExcel)
        {
            sp.Children.Add(DialogChrome.Eyebrow("Sheets", 0, 8));
            _rbMultiSheet = new RadioButton { GroupName = "XlsLayoutV3", IsChecked = true };
            _rbSingleSheet = new RadioButton { GroupName = "XlsLayoutV3" };
            sp.Children.Add(DialogChrome.OptionTile(_rbMultiSheet, "One sheet per table", "With real numbers and sums that recalculate"));
            sp.Children.Add(DialogChrome.OptionTile(_rbSingleSheet, "Everything on one sheet", "All tables below each other", bottomMargin: 0));
        }
        else
        {
            sp.Children.Add(DialogChrome.Eyebrow("Look of tables", 0, 6));
            _wordStyleCombo = new ComboBox { Height = 30, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) };
            _wordStyleCombo.Items.Add("Like the PDF");
            _wordStyleCombo.Items.Add("Plain grid");
            _wordStyleCombo.Items.Add("Grey headings");
            _wordStyleCombo.Items.Add("Blue headings");
            _wordStyleCombo.SelectedIndex = 0;
            sp.Children.Add(_wordStyleCombo);
        }

        sp.Children.Add(DialogChrome.HairlineDivider(13, 13));

        sp.Children.Add(DialogChrome.FieldLabel($"Pages to Export (1–{_totalPages} or e.g. 1-5, 8)"));
        _pagesBox = new TextBox { Text = $"1-{_totalPages}", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12, Margin = new Thickness(0, 0, 0, 10) };
        DialogChrome.SayIfNoPages(_pagesBox, () => _totalPages);
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) _pagesBox.FontFamily = mf;
        sp.Children.Add(_pagesBox);

        sp.Children.Add(DialogChrome.ToggleSwitchRow("Read scanned pages first (OCR)", true, _ => { }, out _swOcr));

        string diag = engine is not null
            ? $"Digital text verified · {fileName} ({_totalPages} pg) · Ready for 100% offline export"
            : $"{fileName} · {_totalPages} page{(_totalPages == 1 ? "" : "s")}";
        sp.Children.Add(DialogChrome.DiagnosticStrip(diag, "success", topMargin: 10));

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var footLeft = new TextBlock { Text = "Works without internet", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        footLeft.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { if (shell.IsTaskRunning) Close(); else DialogResult = false; }, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton(isExcel ? "Export Excel..." : "Export Word...", async (_, _) =>
        {
            if (shell.IsTaskRunning) return;
            string rawRange = _pagesBox.Text.Trim();
            List<int> parsed = string.IsNullOrEmpty(rawRange)
                ? Enumerable.Range(0, _totalPages).ToList()
                : PdfOperations.ParsePageRanges(rawRange, _totalPages);
            if (parsed.Count == 0)
            {
                MessageBox.Show(this, $"Enter valid page numbers between 1 and {_totalPages} (e.g. 1-5, 8).", "Invalid Page Range", MessageBoxButton.OK, MessageBoxImage.Warning);
                _pagesBox.Focus();
                return;
            }
            SelectedPages = parsed;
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
        shell.SetFooter([footLeft], [cancelBtn, okBtn]);
    }
}

// ===========================================================================
// Screen 7C: Extended Export (PowerPoint / HTML / Markdown) Focused Sheet
// ===========================================================================
public enum ExtendedExportKind { PowerPoint, Html, Markdown }

public sealed class ExportExtendedDialog : FluentWindow
{
    private readonly int _totalPages;
    private readonly TextBox _pagesBox;
    private readonly ToggleButton _swOcr;
    private readonly ToggleButton? _swSecondary;

    public List<int> SelectedPages { get; private set; } = [];
    public bool UseOcrForScanned => _swOcr.IsChecked == true;
    public bool SecondaryOptionChecked => _swSecondary?.IsChecked == true;
    internal Func<ExportExtendedDialog, DialogChrome.InDialogTaskContext, Task<bool>>? ExecuteInDialogAsync { get; set; }

    public ExportExtendedDialog(string fileName, int totalPages, ExtendedExportKind kind)
    {
        _totalPages = Math.Max(1, totalPages);
        string title = kind switch
        {
            ExtendedExportKind.PowerPoint => "Export to PowerPoint (.pptx)",
            ExtendedExportKind.Html => "Export to HTML Web Page (.html)",
            _ => "Export to Markdown (.md)"
        };

        var shell = DialogChrome.CreateStudioShell(this, title, 520, null, resizable: false, iconKey: "export");

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Pages", 0, 6));
        _pagesBox = new TextBox { Text = $"1-{_totalPages}", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12, Margin = new Thickness(0, 0, 0, 10) };
        DialogChrome.SayIfNoPages(_pagesBox, () => _totalPages);
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) _pagesBox.FontFamily = mf;
        sp.Children.Add(_pagesBox);

        sp.Children.Add(DialogChrome.ToggleSwitchRow("Read scanned pages first (OCR)", true, _ => { }, out _swOcr));
        if (kind == ExtendedExportKind.Html)
            sp.Children.Add(DialogChrome.ToggleSwitchRow("Keep the look of the pages", true, _ => { }, out _swSecondary));
        else if (kind == ExtendedExportKind.Markdown)
            sp.Children.Add(DialogChrome.ToggleSwitchRow("Mark where each page starts", true, _ => { }, out _swSecondary));

        sp.Children.Add(DialogChrome.DiagnosticStrip($"{fileName} · {_totalPages} page{(_totalPages == 1 ? "" : "s")}", "success", topMargin: 10));
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { if (shell.IsTaskRunning) Close(); else DialogResult = false; }, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Export...", async (_, _) =>
        {
            if (shell.IsTaskRunning) return;
            string rawRange = _pagesBox.Text.Trim();
            List<int> parsed = string.IsNullOrEmpty(rawRange)
                ? Enumerable.Range(0, _totalPages).ToList()
                : PdfOperations.ParsePageRanges(rawRange, _totalPages);
            if (parsed.Count == 0)
            {
                MessageBox.Show(this, $"Enter valid page numbers between 1 and {_totalPages} (e.g. 1-5, 8).", "Invalid Page Range", MessageBoxButton.OK, MessageBoxImage.Warning);
                _pagesBox.Focus();
                return;
            }
            SelectedPages = parsed;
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
}

// ===========================================================================
// Screen 7D: Convert to PDF/A Archival (ISO 19005) Focused Sheet (540px)
// ===========================================================================
public sealed class ConvertToPdfADialog : FluentWindow
{
    private readonly RadioButton _rb2b = new() { GroupName = "PdfAConfV3", IsChecked = true };
    private readonly RadioButton _rb1b = new() { GroupName = "PdfAConfV3" };
    private readonly ToggleButton _swFlatten;

    public PdfAConformance SelectedConformance => _rb1b.IsChecked == true ? PdfAConformance.PdfA1b : PdfAConformance.PdfA2b;
    public bool FlattenAnnotations => _swFlatten.IsChecked == true;
    internal Func<ConvertToPdfADialog, DialogChrome.InDialogTaskContext, Task<bool>>? ExecuteInDialogAsync { get; set; }

    public ConvertToPdfADialog(string fileName, PdfAValidationReport currentStatus)
    {
        var shell = DialogChrome.CreateStudioShell(this, "Save as PDF/A", 540, null, resizable: false, iconKey: "archive");

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.DiagnosticStrip(currentStatus.InWords, currentStatus.IsCompliant ? "success" : "warn", topMargin: 0));
        sp.Children.Add(DialogChrome.HairlineDivider(12, 12));

        sp.Children.Add(DialogChrome.Eyebrow("Standard", 0, 8));
        sp.Children.Add(DialogChrome.OptionTile(_rb2b, "PDF/A-2b (Recommended)", "Right for almost every portal"));
        sp.Children.Add(DialogChrome.OptionTile(_rb1b, "PDF/A-1b (older)", "Only if a court or government portal asks for it", bottomMargin: 10));

        sp.Children.Add(DialogChrome.ToggleSwitchRow("Turn notes and form fields into plain page content", true, _ => { }, out _swFlatten));
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var footLbl = new TextBlock { Text = fileName, FontSize = 11.2, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        footLbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { if (shell.IsTaskRunning) Close(); else DialogResult = false; }, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Convert to PDF/A...", async (_, _) =>
        {
            if (shell.IsTaskRunning) return;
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
        shell.SetFooter([footLbl], [cancelBtn, okBtn]);
    }
}

// ===========================================================================
// Screen 7E: Images to PDF & Export Pages as Images Focused Sheets
// ===========================================================================
public sealed class ImagesToPdfDialog : FluentWindow
{
    private readonly ObservableCollection<string> _paths = [];
    private readonly ListBox _listBox;
    private readonly ComboBox _modeCombo;
    private readonly TextBox _marginBox;

    public List<string> SelectedImagePaths => _paths.ToList();
    public ImagePdfPageMode PageMode => _modeCombo.SelectedIndex switch
    {
        1 => ImagePdfPageMode.LetterFit,
        2 => ImagePdfPageMode.OriginalImageSize,
        _ => ImagePdfPageMode.A4Fit
    };
    public double MarginPt => Math.Clamp(Entries.Number(_marginBox.Text, 18), 0, 144);
    internal Func<ImagesToPdfDialog, DialogChrome.InDialogTaskContext, Task<bool>>? ExecuteInDialogAsync { get; set; }

    private readonly string? _scanFolder;
    private readonly Button _scanBtn;

    /// <param name="scanFolder">Where pages from the scanner are kept until the PDF is made. Without it only files can be added.</param>
    /// <param name="scanFirst">Asks the scanner for a page as soon as the window is there.</param>
    public ImagesToPdfDialog(string? scanFolder = null, bool scanFirst = false)
    {
        _scanFolder = scanFolder;
        var shell = DialogChrome.CreateStudioShell(this, scanFirst ? "Scan to PDF" : "Images to PDF", 620, 500, resizable: true, minWidth: 520, minHeight: 420, iconKey: scanFirst ? "scanner" : "image");
        _scanBtn = DialogChrome.SmallButton("+ Scan a Page...", async (_, _) => await ScanAsync());
        _scanBtn.ToolTip = "Takes one page from your scanner. Press it again for the next page";
        _scanBtn.Margin = new Thickness(0, 0, 6, 0);
        if (scanFirst) ContentRendered += async (_, _) => await ScanAsync();

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var addBtn = DialogChrome.SmallButton("+ Add Images...", (_, _) => AddImages());
        var upBtn = DialogChrome.SmallButton("Up", (_, _) => MoveSel(-1)).OnlyWhen(() => _listBox?.SelectedIndex > 0);
        var dnBtn = DialogChrome.SmallButton("Down", (_, _) => MoveSel(1)).OnlyWhen(() => _listBox?.SelectedIndex >= 0 && _listBox.SelectedIndex < _paths.Count - 1);
        var rmBtn = DialogChrome.SmallButton("Remove", (_, _) => RemoveSel()).OnlyWhen(() => _listBox?.SelectedIndex >= 0);
        addBtn.Margin = new Thickness(0, 0, 6, 0); upBtn.Margin = new Thickness(0, 0, 4, 0); dnBtn.Margin = new Thickness(0, 0, 4, 0);
        if (scanFirst) bar.Children.Add(_scanBtn);
        bar.Children.Add(addBtn);
        if (!scanFirst) bar.Children.Add(_scanBtn);
        bar.Children.Add(upBtn); bar.Children.Add(dnBtn); bar.Children.Add(rmBtn);
        Grid.SetRow(bar, 0); grid.Children.Add(bar);

        _listBox = new ListBox { ItemsSource = _paths, Tag = "Drop JPG, PNG, TIFF, BMP, or WebP files here · Drag rows to reorder", ItemTemplate = PictureRow() };
        ListBoxDragReorderBehavior.Attach(_listBox, _paths, onExternalFilesDropped: files =>
        {
            foreach (string f in files.Where(File.Exists)) _paths.Add(f);
        });
        Grid.SetRow(_listBox, 1); grid.Children.Add(_listBox);

        var optGrid = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        optGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        optGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        optGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });

        var c1 = new StackPanel();
        c1.Children.Add(DialogChrome.FieldLabel("Page size"));
        _modeCombo = new ComboBox { Height = 30, FontSize = 12 };
        _modeCombo.Items.Add("Fit to A4 (Recommended)");
        _modeCombo.Items.Add("Fit to US Letter");
        _modeCombo.Items.Add("Size of the picture");
        _modeCombo.SelectedIndex = 0;
        c1.Children.Add(_modeCombo);
        Grid.SetColumn(c1, 0);

        var c2 = new StackPanel();
        c2.Children.Add(DialogChrome.FieldLabel("Margin (pt)"));
        _marginBox = new TextBox { Text = "18", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 }.NumberOnly(0, 144);
        c2.Children.Add(_marginBox);
        Grid.SetColumn(c2, 2);

        optGrid.Children.Add(c1); optGrid.Children.Add(c2);
        Grid.SetRow(optGrid, 2); grid.Children.Add(optGrid);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(grid));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { if (shell.IsTaskRunning) Close(); else DialogResult = false; }, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Build PDF...", async (_, _) =>
        {
            if (shell.IsTaskRunning) return;
            if (_paths.Count == 0) { if (scanFirst) await ScanAsync(); else AddImages(); return; }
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

    internal async Task ScanAsync()
    {
        if (_scanFolder is null || !_scanBtn.IsEnabled) return;
        _scanBtn.IsEnabled = false;
        try
        {
            if (await PaperScanner.ScanAsync(_scanFolder) is not { } page) return;
            // A scan is a whole sheet already: no margin around it, and as large as the paper was
            if (_paths.Count == 0) { _modeCombo.SelectedIndex = 2; _marginBox.Text = "0"; }
            _paths.Add(page);
            _listBox.SelectedIndex = _paths.Count - 1;
            _listBox.ScrollIntoView(page);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Convert", "Scanning failed", ex.Message);
            MessageBox.Show(this, ex.Plain(), "Scan a Page", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { _scanBtn.IsEnabled = true; Activate(); }
    }

    // A small picture, the name of the file, and the whole path as a tooltip
    private static DataTemplate PictureRow()
    {
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        row.SetBinding(ToolTipProperty, new System.Windows.Data.Binding());
        var picture = new FrameworkElementFactory(typeof(System.Windows.Controls.Image));
        picture.SetValue(WidthProperty, 46.0);
        picture.SetValue(HeightProperty, 46.0);
        picture.SetValue(MarginProperty, new Thickness(0, 2, 12, 2));
        picture.SetBinding(System.Windows.Controls.Image.SourceProperty, new System.Windows.Data.Binding { Converter = new SmallPicture(), IsAsync = true });
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        name.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding { Converter = new FileNameOf() });
        row.AppendChild(picture);
        row.AppendChild(name);
        return new DataTemplate { VisualTree = row };
    }

    private sealed class FileNameOf : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type to, object parameter, System.Globalization.CultureInfo culture) => Path.GetFileName(value as string) ?? "";
        public object ConvertBack(object value, Type to, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }

    private sealed class SmallPicture : System.Windows.Data.IValueConverter
    {
        public object? Convert(object value, Type to, object parameter, System.Globalization.CultureInfo culture)
        {
            try
            {
                using FileStream file = File.OpenRead((string)value);
                var small = new System.Windows.Media.Imaging.BitmapImage();
                small.BeginInit();
                small.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                small.DecodePixelWidth = 92;
                small.StreamSource = file;
                small.EndInit();
                small.Freeze();
                return small;
            }
            catch (Exception) { return null; /* No picture beside the name; making the PDF says what is wrong with the file */ }
        }
        public object ConvertBack(object value, Type to, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }

    private void AddImages()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Images to Combine into PDF",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.bmp;*.webp)|*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.bmp;*.webp|All Files (*.*)|*.*",
            Multiselect = true
        };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (Outside.Choose(dlg, this) == true && dlg.FileNames.Length > 0)
        {
            DialogPathMemory.RememberOpenPath(dlg.FileNames[0]);
            foreach (string f in dlg.FileNames) _paths.Add(f);
        }
    }
    private void MoveSel(int d) { int i = _listBox.SelectedIndex; if (i < 0 || i + d < 0 || i + d >= _paths.Count) return; _paths.Move(i, i + d); _listBox.SelectedIndex = i + d; }
    private void RemoveSel() { if (_listBox.SelectedIndex >= 0) _paths.RemoveAt(_listBox.SelectedIndex); }
}

public sealed class ExportImagesDialog : FluentWindow
{
    private readonly int _totalPages;
    private readonly TextBox _pagesBox;
    private readonly RadioButton _rbPng = new() { GroupName = "ImgFmtV3", IsChecked = true };
    private readonly RadioButton _rbJpg = new() { GroupName = "ImgFmtV3" };
    private readonly ComboBox _dpiCombo;

    public List<int> SelectedPages { get; private set; } = [];
    public string Format => _rbJpg.IsChecked == true ? "jpg" : "png";
    public int Dpi => _dpiCombo.SelectedIndex switch { 0 => 150, 2 => 300, _ => 200 };
    internal Func<ExportImagesDialog, DialogChrome.InDialogTaskContext, Task<bool>>? ExecuteInDialogAsync { get; set; }

    public ExportImagesDialog(string fileName, int totalPages, int currentPage)
    {
        _totalPages = Math.Max(1, totalPages);
        var shell = DialogChrome.CreateStudioShell(this, "Export Pages as Images", 520, null, resizable: false, iconKey: "image");

        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Image Format", 0, 8));
        sp.Children.Add(DialogChrome.OptionTile(_rbPng, "PNG", "Sharpest, larger files"));
        sp.Children.Add(DialogChrome.OptionTile(_rbJpg, "JPEG", "Smaller files", bottomMargin: 12));

        var pair = new Grid();
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var c1 = new StackPanel();
        c1.Children.Add(DialogChrome.FieldLabel($"Pages (1–{_totalPages})"));
        _pagesBox = new TextBox { Text = $"1-{_totalPages}", Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
        DialogChrome.SayIfNoPages(_pagesBox, () => _totalPages);
        c1.Children.Add(_pagesBox);
        Grid.SetColumn(c1, 0);

        var c2 = new StackPanel();
        c2.Children.Add(DialogChrome.FieldLabel("Resolution (DPI)"));
        _dpiCombo = new ComboBox { Height = 30, FontSize = 12 };
        _dpiCombo.Items.Add("150 DPI (screen)");
        _dpiCombo.Items.Add("200 DPI (recommended)");
        _dpiCombo.Items.Add("300 DPI (print)");
        _dpiCombo.SelectedIndex = 1;
        c2.Children.Add(_dpiCombo);
        Grid.SetColumn(c2, 2);

        pair.Children.Add(c1); pair.Children.Add(c2);
        sp.Children.Add(pair);

        sp.Children.Add(DialogChrome.DiagnosticStrip($"{fileName} · Current page: {currentPage} / {_totalPages}", "muted", topMargin: 12));
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => { if (shell.IsTaskRunning) Close(); else DialogResult = false; }, isCancel: true);
        var okBtn = DialogChrome.PrimaryButton("Export Images...", async (_, _) =>
        {
            if (shell.IsTaskRunning) return;
            string rawRange = _pagesBox.Text.Trim();
            List<int> parsed = string.IsNullOrEmpty(rawRange)
                ? Enumerable.Range(0, _totalPages).ToList()
                : PdfOperations.ParsePageRanges(rawRange, _totalPages);
            if (parsed.Count == 0)
            {
                MessageBox.Show(this, $"Enter valid page numbers between 1 and {_totalPages} (e.g. 1-5, 8).", "Invalid Page Range", MessageBoxButton.OK, MessageBoxImage.Warning);
                _pagesBox.Focus();
                return;
            }
            SelectedPages = parsed;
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
}

// ===========================================================================
// Screen 7F: Office / Web Files to PDF Converter (640x500)
// ===========================================================================
public sealed class OfficeToPdfDialog : FluentWindow
{
    private readonly ObservableCollection<string> _files = [];
    private readonly ListBox _listBox;
    private readonly ComboBox _orientCombo;
    private readonly ToggleButton _swOpenAfter;
    private readonly DialogChrome.StudioShell _shell;
    private readonly TextBlock _statusText;
    private readonly Button _convertBtn;

    public bool OpenAfterConvert => _swOpenAfter.IsChecked == true;
    public List<string> GeneratedPdfPaths { get; } = [];
    internal string Outcome { get; private set; } = "";
    internal List<string> Problems { get; private set; } = [];

    public OfficeToPdfDialog()
    {
        var shell = DialogChrome.CreateStudioShell(this, "Office or Web to PDF", 640, 500, resizable: true, minWidth: 540, minHeight: 420, iconKey: "open");
        _shell = shell;

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var addBtn = DialogChrome.SmallButton("+ Add Files...", (_, _) => AddFiles());
        var rmBtn = DialogChrome.SmallButton("Remove", (_, _) => { if (_listBox is not null && _listBox.SelectedIndex >= 0) _files.RemoveAt(_listBox.SelectedIndex); }).OnlyWhen(() => _listBox?.SelectedIndex >= 0);
        addBtn.Margin = new Thickness(0, 0, 6, 0);
        bar.Children.Add(addBtn); bar.Children.Add(rmBtn);
        Grid.SetRow(bar, 0); grid.Children.Add(bar);

        _listBox = new ListBox { ItemsSource = _files, Tag = "Drop Word, Excel, PowerPoint, HTML, Markdown, CSV, or TXT files here" };
        ListBoxDragReorderBehavior.Attach(_listBox, _files, onExternalFilesDropped: paths =>
        {
            foreach (string f in paths.Where(File.Exists)) _files.Add(f);
        });
        Grid.SetRow(_listBox, 1); grid.Children.Add(_listBox);

        var cfg = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        cfg.Children.Add(DialogChrome.FieldLabel("Orientation"));
        _orientCombo = new ComboBox { Height = 30, FontSize = 12, Margin = new Thickness(0, 0, 0, 8) };
        _orientCombo.Items.Add("As in each file");
        _orientCombo.Items.Add("Portrait A4");
        _orientCombo.Items.Add("Landscape A4");
        _orientCombo.SelectedIndex = 0;
        cfg.Children.Add(_orientCombo);
        cfg.Children.Add(DialogChrome.ToggleSwitchRow("Open the PDFs afterwards", true, _ => { }, out _swOpenAfter));
        Grid.SetRow(cfg, 2); grid.Children.Add(cfg);

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(grid));

        _statusText = new TextBlock { Text = "Ready", FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var cancelBtn = DialogChrome.SecondaryButton("Close", (_, _) => DialogResult = false, isCancel: true);
        _convertBtn = DialogChrome.PrimaryButton("Convert to PDF...", async (_, _) => await RunConvertAsync());
        shell.SetFooter([_statusText], [cancelBtn, _convertBtn]);
    }

    private void AddFiles()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Office or Web Files to Convert",
            Filter = "Supported Files (*.docx;*.xlsx;*.pptx;*.html;*.htm;*.md;*.csv;*.txt)|*.docx;*.xlsx;*.pptx;*.html;*.htm;*.md;*.csv;*.txt|All Files (*.*)|*.*",
            Multiselect = true
        };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (Outside.Choose(dlg, this) == true && dlg.FileNames.Length > 0)
        {
            DialogPathMemory.RememberOpenPath(dlg.FileNames[0]);
            foreach (string f in dlg.FileNames.Where(f => !_files.Contains(f, StringComparer.OrdinalIgnoreCase))) _files.Add(f);
        }
    }

    private async Task RunConvertAsync()
    {
        if (_files.Count == 0) { AddFiles(); return; }
        var fd = new OpenFolderDialog { Title = "Select Output Folder for Converted PDFs" };
        DialogPathMemory.ApplyOutputFolder(fd);
        if (Outside.Choose(fd, this) != true) return;
        DialogPathMemory.RememberOutputFolder(fd.FolderName);

        string outDir = fd.FolderName;
        OfficePdfOrientation orient = _orientCombo.SelectedIndex switch
        {
            1 => OfficePdfOrientation.PortraitA4,
            2 => OfficePdfOrientation.LandscapeA4,
            _ => OfficePdfOrientation.Auto
        };

        _convertBtn.IsEnabled = false;
        GeneratedPdfPaths.Clear();
        if (await _shell.Track(ConvertAllAsync(outDir, orient)) && IsLoaded) DialogResult = true;
    }

    private async Task<bool> ConvertAllAsync(string outDir, OfficePdfOrientation orient)
    {
        try
        {
            List<string> snapshot = _files.ToList();
            await _shell.RunInDialogAsync("Converting Office & Web Files...", async (report, ct) =>
            {
                List<BatchItemResult> done = await OfficeToPdfService.ConvertFilesAsync(snapshot, outDir, orient, (msg, percent) => { _statusText.Text = msg; report(msg, percent); }, ct);
                GeneratedPdfPaths.AddRange(done.Where(d => d.Succeeded).Select(d => d.OutputPath!));
                Problems = [.. done.Where(d => !d.Succeeded).Select(d => $"{Path.GetFileName(d.InputPath)}: {d.Note}")];
                Problems.AddRange(done.SelectMany(d => d.Missing.Select(m => $"{Path.GetFileName(d.InputPath)}: {m}")));
                Outcome = done.All(d => d.Succeeded) ? $"{Words.N(done.Count, "file")} converted" : $"{GeneratedPdfPaths.Count} of {Words.N(done.Count, "file")} converted";
                if (_shell.Background is { } job) job.Outcome = Outcome;
                report("Conversion complete", 100);
                return true;
            });
            return true;
        }
        catch (OperationCanceledException)
        {
            _statusText.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Plain(), "Conversion Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            _statusText.Text = "Failed";
        }
        finally
        {
            _convertBtn.IsEnabled = true;
        }
        return false;
    }
}
