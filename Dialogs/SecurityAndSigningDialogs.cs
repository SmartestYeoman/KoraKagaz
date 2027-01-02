using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Grid = System.Windows.Controls.Grid;
using Image = System.Windows.Controls.Image;
using ListBox = System.Windows.Controls.ListBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using PasswordBox = System.Windows.Controls.PasswordBox;
using Path = System.IO.Path;
using RadioButton = System.Windows.Controls.RadioButton;
using Rectangle = System.Windows.Shapes.Rectangle;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

// ===========================================================================
// 1. Permanent PII & Keyword Redaction Studio (Profiles + Live Page Preview)
// ===========================================================================
public sealed class RedactPiiSessionState
{
    public string DocumentHash { get; init; } = string.Empty;
    public bool Pan { get; set; } = true;
    public bool Aadhaar { get; set; } = true;
    public bool Gstin { get; set; } = true;
    public bool Tan { get; set; } = true;
    public bool DinCin { get; set; } = true;
    public bool Mobile { get; set; } = true;
    public bool Email { get; set; } = true;
    public bool Ifsc { get; set; }
    public bool Bank { get; set; } = true;
    public bool Names { get; set; } = true;
    public bool Qr { get; set; } = true;
    public bool AutoOcr { get; set; } = true;
    public string CustomKeywordsCsv { get; set; } = string.Empty;
    public string OcrLanguageTag { get; set; } = PdfOcrService.DefaultLanguageTag;
    public List<PiiCandidate> Candidates { get; } = [];
    public List<int> FailedOcrPages { get; } = [];
    public string SummaryText { get; set; } = string.Empty;
    public string AuditText { get; set; } = "";
}

public sealed class RedactPiiDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly CheckBox _chkPan, _chkAadhaar, _chkGstin, _chkTan, _chkDin, _chkMobile, _chkEmail, _chkIfsc, _chkBank, _chkNames, _chkQr, _chkAutoOcr;
    private readonly TextBox _customKwBox;
    private readonly ComboBox _ocrLangCombo;
    private readonly List<(string Tag, string DisplayName)> _ocrLangChoices;
    private readonly ListBox _matchList;
    private readonly Image _previewPageImg;
    private readonly Canvas _previewOverlay;
    private readonly TextBlock _previewCaption;
    private int _previewRenderedPage = -1;
    private readonly TextBlock _summaryText;
    private readonly TextBlock _auditText;
    private readonly Button _scanBtn;
    private readonly Button _stageBtn;
    private readonly Button _burnBtn;
    private readonly ObservableCollection<PiiCandidate> _candidates = [];
    internal ListBox FoundList => _matchList;
    internal ObservableCollection<PiiCandidate> Found => _candidates;
    private readonly CancellationTokenSource _cts = new();
    private bool _isClosed;
    private bool _isScanning;

    public bool StageOnPageRequested { get; private set; }
    public List<RedactionRegion> SelectedRedactions { get; } = [];
    public List<string> SelectedTerms { get; } = [];
    public List<int> FailedOcrPages { get; } = [];

    public RedactPiiDialog(PdfEngine engine, RedactPiiSessionState? initialSession = null)
    {
        _engine = engine;
        bool hasMatchingSession = initialSession is not null &&
            string.Equals(initialSession.DocumentHash, engine.ContentHash, StringComparison.Ordinal);
        var st = hasMatchingSession ? initialSession! : new RedactPiiSessionState { DocumentHash = engine.ContentHash };

        var shell = DialogChrome.CreateStudioShell(this, "Redact", 1040, 640, resizable: true, minWidth: 840, minHeight: 520, iconKey: "redact");
        var panes = DialogChrome.CreateSplitInspector(leftWidth: 336);
        shell.Workspace.Children.Add(panes.Root);

        // ==================== LEFT RAIL: Profiles, Detectors, Keywords & OCR Language ====================
        var sp = new StackPanel();

        // Saved Profiles row
        sp.Children.Add(DialogChrome.Eyebrow("Saved choice", 0, 6));
        var profRow = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var delProfBtn = DialogChrome.SmallButton("Delete", (_, _) => { });
        delProfBtn.Padding = new Thickness(7, 0, 7, 0);
        delProfBtn.Margin = new Thickness(4, 0, 0, 0);
        var saveProfBtn = DialogChrome.SmallButton("Save", (_, _) => { });
        saveProfBtn.Padding = new Thickness(8, 0, 8, 0);
        saveProfBtn.Margin = new Thickness(4, 0, 0, 0);
        DockPanel.SetDock(delProfBtn, Dock.Right);
        DockPanel.SetDock(saveProfBtn, Dock.Right);
        var profCombo = new ComboBox { Height = 26, FontSize = 11.4, ItemsSource = RedactionProfileStore.LoadAll() };
        if (profCombo.Items.Count > 0) profCombo.SelectedIndex = 0;
        delProfBtn.OnlyWhen(() => profCombo.SelectedItem is RedactionProfile { IsBuiltIn: false });
        profRow.Children.Add(delProfBtn);
        profRow.Children.Add(saveProfBtn);
        profRow.Children.Add(profCombo);
        sp.Children.Add(profRow);

        sp.Children.Add(DialogChrome.Eyebrow("Find automatically", 0, 6));
        CheckBox Mk(string lbl, bool init) => new() { Content = lbl, IsChecked = init, FontSize = 11.5, Margin = new Thickness(0, 0, 8, 5) };
        _chkPan = Mk("PAN / Tax ID", st.Pan);
        _chkAadhaar = Mk("Aadhaar", st.Aadhaar);
        _chkGstin = Mk("GSTIN / VAT", st.Gstin);
        _chkTan = Mk("TAN", st.Tan);
        _chkDin = Mk("DIN / UDIN / CIN", st.DinCin);
        _chkMobile = Mk("Phone / Mobile", st.Mobile);
        _chkEmail = Mk("Email", st.Email);
        _chkIfsc = Mk("IFSC Code", st.Ifsc);
        _chkBank = Mk("Bank A/C & UPI", st.Bank);
        _chkNames = Mk("Names & Addresses", st.Names);
        _chkQr = Mk("QR Codes", st.Qr);
        _chkAutoOcr = Mk("Read scanned pages (OCR)", st.AutoOcr);

        var catGrid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 4) };
        foreach (CheckBox cb in new[] { _chkPan, _chkAadhaar, _chkGstin, _chkTan, _chkDin, _chkMobile, _chkEmail, _chkIfsc, _chkBank, _chkNames, _chkQr })
            catGrid.Children.Add(cb);
        sp.Children.Add(catGrid);
        sp.Children.Add(_chkAutoOcr);

        sp.Children.Add(DialogChrome.HairlineDivider(8, 8));
        sp.Children.Add(DialogChrome.FieldLabel("Also these words or names (separate with commas)"));
        _customKwBox = new TextBox { Text = st.CustomKeywordsCsv, Height = 50, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(8, 5, 8, 5), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(_customKwBox);

        sp.Children.Add(DialogChrome.FieldLabel("Language of scanned pages"));
        _ocrLangChoices = PdfOcrService.GetAllAvailableMultilingualPacks();
        _ocrLangCombo = new ComboBox { Height = 28, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 10) };
        string wantLang = st.OcrLanguageTag;
        int selLangIdx = 0;
        for (int li = 0; li < _ocrLangChoices.Count; li++)
        {
            _ocrLangCombo.Items.Add(_ocrLangChoices[li].DisplayName);
            if (_ocrLangChoices[li].Tag.Equals(wantLang, StringComparison.OrdinalIgnoreCase))
                selLangIdx = li;
        }
        if (_ocrLangCombo.Items.Count > 0) _ocrLangCombo.SelectedIndex = selLangIdx;
        _ocrLangCombo.SelectionChanged += (_, _) =>
        {
            if (_ocrLangCombo.SelectedIndex >= 0 && _ocrLangCombo.SelectedIndex < _ocrLangChoices.Count)
                PdfOcrService.DefaultLanguageTag = _ocrLangChoices[_ocrLangCombo.SelectedIndex].Tag;
        };
        sp.Children.Add(_ocrLangCombo);

        profCombo.SelectionChanged += (_, _) =>
        {
            if (profCombo.SelectedItem is not RedactionProfile rp) return;
            _chkPan.IsChecked = rp.Pan; _chkAadhaar.IsChecked = rp.Aadhaar; _chkGstin.IsChecked = rp.Gstin;
            _chkTan.IsChecked = rp.Tan; _chkDin.IsChecked = rp.DinUdinCin; _chkMobile.IsChecked = rp.Mobile;
            _chkEmail.IsChecked = rp.Email; _chkIfsc.IsChecked = rp.Ifsc; _chkBank.IsChecked = rp.BankAndUpi;
            _chkNames.IsChecked = rp.ClientNamesAddresses; _chkQr.IsChecked = rp.QrCodes; _chkAutoOcr.IsChecked = rp.AutoOcr;
            if (!rp.IsBuiltIn) _customKwBox.Text = rp.CustomKeywordsCsv;
        };
        saveProfBtn.Click += (_, _) =>
        {
            var dlgName = new NoteInputDialog { Owner = this, Title = "Save Redaction Profile Name" };
            if (dlgName.ShowDialog() != true || string.IsNullOrWhiteSpace(dlgName.NoteText)) return;
            string name = dlgName.NoteText.Trim().Split('\n')[0];
            try
            {
                RedactionProfileStore.SaveUserProfile(new RedactionProfile(
                    name, _chkPan.IsChecked == true, _chkAadhaar.IsChecked == true, _chkGstin.IsChecked == true,
                    _chkTan.IsChecked == true, _chkDin.IsChecked == true, _chkMobile.IsChecked == true,
                    _chkEmail.IsChecked == true, _chkIfsc.IsChecked == true, _chkBank.IsChecked == true,
                    _chkNames.IsChecked == true, _chkQr.IsChecked == true, _chkAutoOcr.IsChecked == true,
                    true, _customKwBox.Text.Trim()));
                profCombo.ItemsSource = RedactionProfileStore.LoadAll();
                profCombo.SelectedIndex = profCombo.Items.Count - 1;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Plain(), "Save", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        delProfBtn.Click += (_, _) =>
        {
            if (profCombo.SelectedItem is RedactionProfile rp && !rp.IsBuiltIn)
            {
                try
                {
                    if (RedactionProfileStore.DeleteUserProfile(rp.Name))
                    {
                        profCombo.ItemsSource = RedactionProfileStore.LoadAll();
                        if (profCombo.Items.Count > 0) profCombo.SelectedIndex = 0;
                    }
                }
                catch (Exception ex) { MessageBox.Show(this, ex.Plain(), "Delete Profile", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
        };

        _scanBtn = DialogChrome.PrimaryButton("Find Private Data", async (_, _) => await RunScanAsync(), isDefault: false);
        _scanBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        sp.Children.Add(_scanBtn);
        foreach (CheckBox cb in catGrid.Children.OfType<CheckBox>().Append(_chkAutoOcr)) { cb.Checked += (_, _) => ChoiceChanged(); cb.Unchecked += (_, _) => ChoiceChanged(); }
        _customKwBox.TextChanged += (_, _) => ChoiceChanged();
        _ocrLangCombo.SelectionChanged += (_, _) => ChoiceChanged();
        _searched = st.Candidates.Count > 0;
        _searchAgain.Tick += async (_, _) => { _searchAgain.Stop(); if (_isScanning) _changedMeanwhile = true; else await RunScanAsync(); };
        panes.LeftPane.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = sp };

        // ==================== RIGHT STAGE: Detected Matches + Live Page Overlay Preview ====================
        var rightGrid = new Grid { Margin = new Thickness(12) };
        rightGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.08, GridUnitType.Star), MinWidth = 240 });
        rightGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        rightGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.92, GridUnitType.Star), MinWidth = 200 });

        // Sub-column 0: Detected matches list
        var matchDock = new DockPanel();
        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var toggleAllBtn = DialogChrome.SmallButton("Select All / None", (_, _) =>
        {
            bool target = _candidates.Any(c => !c.Selected);
            SetAllSelected(target);
        }).OnlyWhen(() => _candidates.Count > 0);
        DockPanel.SetDock(toggleAllBtn, Dock.Right);
        topDock.Children.Add(toggleAllBtn);
        topDock.Children.Add(DialogChrome.Eyebrow("Found", 4, 0));
        DockPanel.SetDock(topDock, Dock.Top);
        matchDock.Children.Add(topDock);

        _matchList = new ListBox
        {
            ItemsSource = _candidates,
            Tag = "Click 'Find Private Data' to search every page",
            ItemTemplate = BuildCandidateTemplate()
        };
        _matchList.SelectionChanged += (_, _) => RefreshPiiPagePreview(_matchList.SelectedItem as PiiCandidate);
        _matchList.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, _) =>
        {
            SyncButtons();
            RefreshPiiPagePreview(_matchList.SelectedItem as PiiCandidate);
        }));
        matchDock.Children.Add(_matchList);
        Grid.SetColumn(matchDock, 0);
        rightGrid.Children.Add(matchDock);

        // Sub-column 2: Live Page Match Preview with redaction boxes
        var previewCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 10),
            SnapsToDevicePixels = true
        };
        previewCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        previewCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        var prevDock = new DockPanel();
        _previewCaption = new TextBlock
        {
            Text = "Preview: click an entry to see it on its page",
            FontSize = 11.2,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _previewCaption.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        DockPanel.SetDock(_previewCaption, Dock.Top);
        prevDock.Children.Add(_previewCaption);

        _previewPageImg = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(_previewPageImg, BitmapScalingMode.HighQuality);
        _previewOverlay = new Canvas { IsHitTestVisible = false };
        var imgOverlayGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        imgOverlayGrid.Children.Add(_previewPageImg);
        imgOverlayGrid.Children.Add(_previewOverlay);
        var stageBorder = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6),
            ClipToBounds = true,
            Child = imgOverlayGrid
        };
        stageBorder.SetResourceReference(Border.BackgroundProperty, "KoraKagazCanvasBrush");
        _previewPageImg.SizeChanged += (_, _) => RedrawPiiPreviewBoxes(_matchList.SelectedItem as PiiCandidate);
        prevDock.Children.Add(stageBorder);
        previewCard.Child = prevDock;
        Grid.SetColumn(previewCard, 2);
        rightGrid.Children.Add(previewCard);

        panes.RightPane.Child = rightGrid;

        // Footer: Summary + Audit Status + Actions
        int warmOcrPages = DocumentOcrIndexService.GetCachedOcrPageCount(engine.ContentHash, PdfOcrService.DefaultLanguageTag);
        string defaultSummary = warmOcrPages > 0
            ? $"{engine.FileName} · {warmOcrPages} scanned pages already read"
            : engine.FileName;
        _summaryText = new TextBlock { Text = string.IsNullOrWhiteSpace(st.SummaryText) ? defaultSummary : st.SummaryText, FontSize = 11.4, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 360 };
        _summaryText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        _auditText = new TextBlock { Text = string.IsNullOrWhiteSpace(st.AuditText) ? "" : st.AuditText, FontSize = 11.2, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 260 };
        _auditText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");

        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        _burnBtn = DialogChrome.SecondaryButton("Redact Now", (_, _) => CommitSelection(stage: false));
        _stageBtn = DialogChrome.PrimaryButton("Check on the Page First", (_, _) => CommitSelection(stage: true));
        shell.SetFooter([_summaryText, _auditText], [cancelBtn, _burnBtn, _stageBtn]);

        foreach (PiiCandidate c in st.Candidates) _candidates.Add(c);
        FailedOcrPages.AddRange(st.FailedOcrPages);
        SyncButtons();

        Loaded += (_, _) =>
        {
            DocumentOcrIndexService.SchedulePreIndex(_engine, focusPageIndex: 0, forcePriority: true);
            if (_candidates.Count > 0)
            {
                _matchList.SelectedIndex = 0;
                RefreshPiiPagePreview(_candidates[0]);
            }
            else
            {
                RefreshPiiPagePreview(null);
            }
        };
        Closed += (_, _) => { _isClosed = true; _cts.Cancel(); _cts.Dispose(); };
    }

    private DataTemplate BuildCandidateTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetBinding(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding(nameof(PiiCandidate.DisplayLine)));
        var c0 = new FrameworkElementFactory(typeof(ColumnDefinition)); c0.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c1 = new FrameworkElementFactory(typeof(ColumnDefinition)); c1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c2 = new FrameworkElementFactory(typeof(ColumnDefinition)); c2.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        var c3 = new FrameworkElementFactory(typeof(ColumnDefinition)); c3.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        grid.AppendChild(c0); grid.AppendChild(c1); grid.AppendChild(c2); grid.AppendChild(c3);

        var chk = new FrameworkElementFactory(typeof(CheckBox));
        chk.SetBinding(ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding(nameof(PiiCandidate.Selected)) { Mode = System.Windows.Data.BindingMode.TwoWay });
        chk.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        chk.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 6, 0));
        chk.SetValue(Grid.ColumnProperty, 0);
        grid.AppendChild(chk);

        var catPill = new FrameworkElementFactory(typeof(Border));
        catPill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        catPill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        catPill.SetValue(Border.PaddingProperty, new Thickness(5, 1, 5, 1));
        catPill.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 7, 0));
        catPill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        catPill.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBrush");
        catPill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBorderBrush");
        catPill.SetValue(Grid.ColumnProperty, 1);

        var catTxt = new FrameworkElementFactory(typeof(TextBlock));
        catTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(PiiCandidate.Category)));
        catTxt.SetValue(TextBlock.FontSizeProperty, 10.2);
        catTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        catTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazAccentTextBrush");
        catPill.AppendChild(catTxt);
        grid.AppendChild(catPill);

        var valTxt = new FrameworkElementFactory(typeof(TextBlock));
        valTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(PiiCandidate.MatchedText)));
        valTxt.SetValue(TextBlock.FontSizeProperty, 11.8);
        valTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        valTxt.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        valTxt.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        valTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        valTxt.SetValue(Grid.ColumnProperty, 2);
        grid.AppendChild(valTxt);

        var pgTxt = new FrameworkElementFactory(typeof(TextBlock));
        pgTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(PiiCandidate.PageBadge)));
        pgTxt.SetValue(TextBlock.FontSizeProperty, 10.8);
        pgTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.Medium);
        pgTxt.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        pgTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        pgTxt.SetValue(Grid.ColumnProperty, 3);
        grid.AppendChild(pgTxt);

        return new DataTemplate(typeof(PiiCandidate)) { VisualTree = grid };
    }

    private void SetAllSelected(bool val)
    {
        foreach (PiiCandidate c in _candidates) c.Selected = val;
        _matchList.Items.Refresh();
        SyncButtons();
        RefreshPiiPagePreview(_matchList.SelectedItem as PiiCandidate);
    }

    private void SyncButtons()
    {
        int sel = _candidates.Count(c => c.Selected);
        _stageBtn.IsEnabled = sel > 0;
        _burnBtn.IsEnabled = sel > 0;
        if (_candidates.Count > 0)
            _summaryText.Text = $"{sel} of {_candidates.Count} selected";
    }

    private PiiScanOptions BuildOptions()
    {
        var kw = (_customKwBox.Text ?? "").Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(s => s.Length >= 2).ToList();
        return new PiiScanOptions(
            _chkPan.IsChecked == true, _chkAadhaar.IsChecked == true, _chkGstin.IsChecked == true,
            _chkMobile.IsChecked == true, _chkEmail.IsChecked == true, _chkIfsc.IsChecked == true,
            _chkDin.IsChecked == true, kw,
            Tan: _chkTan.IsChecked == true, BankPassport: _chkBank.IsChecked == true,
            AutoOcrScannedPages: _chkAutoOcr.IsChecked == true,
            ClientNamesAddresses: _chkNames.IsChecked == true, RedactQrCodes: _chkQr.IsChecked == true);
    }

    private const string UnsureCategory = "Not sure";
    private readonly HashSet<string> _unticked = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Threading.DispatcherTimer _searchAgain = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _searched, _changedMeanwhile;

    // What is ticked at the left is what gets blacked out, also when it is ticked after the search
    private void ChoiceChanged()
    {
        if (!_searched) return;
        (_stageBtn.IsEnabled, _burnBtn.IsEnabled) = (false, false);
        _summaryText.Text = "Searching again...";
        _searchAgain.Stop();
        _searchAgain.Start();
    }

    internal async Task RunScanAsync()
    {
        if (_isScanning || _isClosed) return;
        _isScanning = true;
        _searchAgain.Stop();
        (_scanBtn.IsEnabled, _stageBtn.IsEnabled, _burnBtn.IsEnabled) = (false, false, false);
        string prevOcrLang = PdfOcrService.DefaultLanguageTag;
        try
        {
            var opts = BuildOptions();
            if (opts.AutoOcrScannedPages)
            {
                if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(this, prevOcrLang, out string effectiveLang))
                    return;
                PdfOcrService.DefaultLanguageTag = effectiveLang;
            }

            foreach (PiiCandidate c in _candidates)
                if (c.Selected) _unticked.Remove($"{c.PageIndex}|{c.Category}|{c.MatchedText}"); else _unticked.Add($"{c.PageIndex}|{c.Category}|{c.MatchedText}");

            _summaryText.Text = "Searching the pages...";
            var tickedUnsure = new HashSet<string>(_candidates.Where(c => c.Selected && c.Category == UnsureCategory).Select(c => $"{c.PageIndex}|{c.MatchedText}"), StringComparer.OrdinalIgnoreCase);
            _candidates.Clear();
            FailedOcrPages.Clear();
            var prog = new Progress<string>(m => { if (!_isClosed) _summaryText.Text = m; });
            var (cands, ocrd) = await PdfRedaction.ScanForPiiAsync(_engine, opts, prog, _cts.Token, FailedOcrPages);
            if (_isClosed) return;

            foreach (PiiCandidate c in cands)
            {
                if (_unticked.Contains($"{c.PageIndex}|{c.Category}|{c.MatchedText}"))
                    c.Selected = false;
                _candidates.Add(c);
            }

            string ocrNote = ocrd > 0 ? $" · {ocrd} scanned pages were read" : "";
            string failNote = FailedOcrPages.Count > 0 ? $" · Not readable: page {string.Join(", ", FailedOcrPages)}" : "";
            _summaryText.Text = cands.Count == 0
                ? (FailedOcrPages.Count > 0 ? $"Nothing found, but page {string.Join(", ", FailedOcrPages)} could not be read. Please check it yourself." : "Nothing found. You can still draw boxes on the page.")
                : $"{cands.Count} found{ocrNote}{failNote}";

            RedactionAuditReport audit = await Task.Run(() => PdfRedaction.RunHeuristicAudit(_engine, cands), _cts.Token);
            if (_isClosed) return;
            // Nobody can act on a mere number: what may have been missed is in the list, without a tick, to be looked at and ticked
            foreach (RedactionAuditFlag f in audit.PossiblyMissed.Where(f => f.Rects.Count > 0))
                _candidates.Add(new PiiCandidate { PageIndex = f.PageIndex, Category = UnsureCategory, MatchedText = f.Value, Rects = f.Rects, Selected = tickedUnsure.Contains($"{f.PageIndex}|{f.Value}") });
            var notes = new List<string>();
            if (audit.PossiblyMissed.Count > 0) notes.Add($"{audit.PossiblyMissed.Count} more at the end, please look");
            if (audit.PossiblyHarmless.Count > 0) notes.Add($"{audit.PossiblyHarmless.Count} perhaps not private");
            _auditText.Text = string.Join("  ·  ", notes);
            _auditText.ToolTip = audit.PossiblyHarmless.Count == 0 ? null : string.Join("\n", audit.PossiblyHarmless.Select(f => $"Page {f.PageIndex + 1}: {f.Value} ({f.Reason})"));
            SyncButtons();
            if (_candidates.Count > 0)
            {
                _matchList.SelectedIndex = 0;
                RefreshPiiPagePreview(_candidates[0]);
            }
            else
            {
                RefreshPiiPagePreview(null);
            }
        }
        catch (OperationCanceledException) { if (!_isClosed) _summaryText.Text = "Search stopped"; }
        catch (Exception ex) { if (!_isClosed) _summaryText.Text = $"Scan failed: {ex.Plain()}"; }
        finally
        {
            PdfOcrService.DefaultLanguageTag = prevOcrLang;
            _isScanning = false;
            _searched = true;
            if (!_isClosed)
            {
                _scanBtn.IsEnabled = true;
                if (_changedMeanwhile) ChoiceChanged(); else SyncButtons();
                _changedMeanwhile = false;
            }
        }
    }

    private void RefreshPiiPagePreview(PiiCandidate? focused)
    {
        if (_isClosed || _engine.PageCount <= 0) return;
        int pageIdx = focused is not null ? Math.Clamp(focused.PageIndex, 0, _engine.PageCount - 1) : 0;
        if (_previewRenderedPage != pageIdx)
        {
            _previewRenderedPage = pageIdx;
            try
            {
                PdfPageSize sz = _engine.PageSizes[pageIdx];
                double scale = Math.Min(360.0 / Math.Max(1.0, sz.WidthPt), 460.0 / Math.Max(1.0, sz.HeightPt));
                int pxW = Math.Clamp((int)Math.Round(sz.WidthPt * scale * 1.5), 140, 720);
                int pxH = Math.Clamp((int)Math.Round(sz.HeightPt * scale * 1.5), 140, 900);
                _previewPageImg.Source = _engine.RenderPage(pageIdx, pxW, pxH, rotationSteps: 0, dpi: 110, forPrint: false, lcdText: false);
            }
            catch (Exception ex) { AppLogger.Warn("Redact", "PII preview render fallback", ex.Message); }
        }
        int onPage = _candidates.Count(c => c.PageIndex == pageIdx && c.Selected);
        _previewCaption.Text = focused is not null
            ? $"Page {pageIdx + 1} / {_engine.PageCount} · {(onPage == 1 ? "1 place" : $"{onPage} places")} · {focused.Category}"
            : $"Page {pageIdx + 1} / {_engine.PageCount} · {Words.N(onPage, "selected redaction")}";
        RedrawPiiPreviewBoxes(focused);
    }

    private void RedrawPiiPreviewBoxes(PiiCandidate? focused)
    {
        _previewOverlay.Children.Clear();
        if (_previewRenderedPage < 0 || _previewRenderedPage >= _engine.PageCount) return;
        double imgW = _previewPageImg.ActualWidth;
        double imgH = _previewPageImg.ActualHeight;
        if (imgW < 20 || imgH < 20) return;
        _previewOverlay.Width = imgW;
        _previewOverlay.Height = imgH;

        PdfPageSize sz = _engine.PageSizes[_previewRenderedPage];
        PageCoordMap map = _engine.GetPageCoordMap(_previewRenderedPage, imgW, imgH, rotationSteps: 0);
        double sx = imgW / Math.Max(1.0, sz.WidthPt);
        double sy = imgH / Math.Max(1.0, sz.HeightPt);

        foreach (PiiCandidate cand in _candidates)
        {
            if (cand.PageIndex != _previewRenderedPage || !cand.Selected) continue;
            bool isFocused = ReferenceEquals(cand, focused);
            foreach (PdfRect r in cand.Rects)
            {
                double x, y, w, h;
                if (map.IsValid)
                {
                    Rect dip = map.PdfRectToDip(r);
                    if (dip.IsEmpty) continue;
                    x = Math.Clamp(dip.Left, 0, imgW);
                    y = Math.Clamp(dip.Top, 0, imgH);
                    w = Math.Max(4.0, Math.Min(imgW - x, dip.Width));
                    h = Math.Max(3.0, Math.Min(imgH - y, dip.Height));
                }
                else
                {
                    x = Math.Clamp(Math.Min(r.Left, r.Right) * sx, 0, imgW);
                    w = Math.Max(4.0, Math.Abs(r.Right - r.Left) * sx);
                    y = Math.Clamp((sz.HeightPt - Math.Max(r.Top, r.Bottom)) * sy, 0, imgH);
                    h = Math.Max(3.0, Math.Abs(r.Top - r.Bottom) * sy);
                }
                var box = new Rectangle
                {
                    Width = w,
                    Height = h,
                    Fill = new SolidColorBrush(isFocused ? Color.FromArgb(150, 224, 79, 91) : Color.FromArgb(90, 224, 79, 91)),
                    Stroke = new SolidColorBrush(isFocused ? Color.FromRgb(255, 210, 48) : Color.FromRgb(224, 79, 91)),
                    StrokeThickness = isFocused ? 1.8 : 1.0
                };
                Canvas.SetLeft(box, x);
                Canvas.SetTop(box, y);
                _previewOverlay.Children.Add(box);
            }
        }
    }

    private void CommitSelection(bool stage)
    {
        if (FailedOcrPages.Count > 0)
        {
            MessageBoxResult accept = MessageBox.Show(
                this,
                $"WARNING: The text of these scanned pages could not be read: {string.Join(", ", FailedOcrPages)}.\n\nThose pages could NOT be searched and may still contain sensitive data.\n\nProceed anyway?",
                "Unscanned Pages Warning",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (accept != MessageBoxResult.Yes) return;
        }

        SelectedRedactions.Clear();
        SelectedTerms.Clear();
        foreach (PiiCandidate c in _candidates.Where(x => x.Selected))
        {
            if (c.Category != "QR Code" && !string.IsNullOrWhiteSpace(c.MatchedText))
                SelectedTerms.Add(c.MatchedText);
            foreach (PdfRect r in c.Rects)
                SelectedRedactions.Add(new RedactionRegion(c.PageIndex, r, $"{c.Category}: {c.MatchedText}"));
        }
        StageOnPageRequested = stage;
        DialogResult = SelectedRedactions.Count > 0;
    }

    public RedactPiiSessionState CaptureSessionState()
    {
        string lang = (_ocrLangCombo.SelectedIndex >= 0 && _ocrLangCombo.SelectedIndex < _ocrLangChoices.Count)
            ? _ocrLangChoices[_ocrLangCombo.SelectedIndex].Tag
            : PdfOcrService.DefaultLanguageTag;
        var s = new RedactPiiSessionState
        {
            DocumentHash = _engine.ContentHash,
            Pan = _chkPan.IsChecked == true, Aadhaar = _chkAadhaar.IsChecked == true,
            Gstin = _chkGstin.IsChecked == true, Tan = _chkTan.IsChecked == true,
            DinCin = _chkDin.IsChecked == true, Mobile = _chkMobile.IsChecked == true,
            Email = _chkEmail.IsChecked == true, Ifsc = _chkIfsc.IsChecked == true,
            Bank = _chkBank.IsChecked == true, Names = _chkNames.IsChecked == true,
            Qr = _chkQr.IsChecked == true, AutoOcr = _chkAutoOcr.IsChecked == true,
            CustomKeywordsCsv = _customKwBox.Text,
            OcrLanguageTag = lang,
            SummaryText = _summaryText.Text,
            AuditText = _auditText.Text
        };
        s.Candidates.AddRange(_candidates);
        s.FailedOcrPages.AddRange(FailedOcrPages);
        return s;
    }
}

// ===========================================================================
// 2. Digital Signature (DSC / PFX) Studio (Smart Proportional Layout + 100% Live Reactive Preview)
// ===========================================================================
public sealed class SignPdfDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly int _totalPages;
    private readonly int _currentPage;
    private readonly List<UnsignedSigFieldInfo> _unsignedFields;
    private readonly X509Certificate2? _retainedInitialCert;
    private readonly PdfRect? _retainedVisibleRect;
    private readonly int _retainedPageIndex = -1;
    private bool _posComboChangedByUser;

    private List<SignerCertItem> _winCerts = [];
    private X509Certificate2? _pfxCert;

    private readonly RadioButton _rbWinStore = new() { GroupName = "CertSrcV3", IsChecked = true };
    private readonly RadioButton _rbPfxFile = new() { GroupName = "CertSrcV3" };
    private readonly StackPanel _storePanel = new();
    private readonly StackPanel _pfxPanel = new();
    private readonly ComboBox _certCombo = new() { Height = 30, FontSize = 11.6 };
    private readonly TextBlock _certInfoText;
    private readonly Button _inspectCertBtn;
    private readonly TextBox _pfxPathBox = new() { Height = 28, IsReadOnly = true, FontSize = 11.5 };
    private readonly PasswordBox _pfxPwdBox = new() { Height = 28, FontSize = 11.5 };

    private readonly TextBox _reasonBox;
    private readonly TextBox _locationBox;
    private readonly TextBox _pageBox;
    private readonly ComboBox _posCombo;
    private readonly ComboBox? _emptySigFieldCombo;
    private readonly StackPanel _placementDetails;

    private readonly List<(Button Btn, string PresetValue, bool IsCustom)> _reasonChips = [];
    private readonly List<(Button Btn, int PageNum)> _pageChips = [];
    private bool _customReasonActive;
    private bool _suppressReasonTextEvent;

    private readonly ToggleButton _swVisible;
    private readonly ToggleButton _swDate;
    private readonly ToggleButton _swIssuer;
    private readonly ToggleButton _swLock;
    private readonly ToggleButton _swTimestamp;

    private readonly Border _stampPreviewHost;
    private readonly Canvas _miniPageCanvas;
    private readonly TextBlock _placementSummaryText;
    private readonly WrapPanel _trustBadgeWrap;
    private readonly TextBlock _footerStatusText;
    private readonly Button _placeBtn;

    public SignatureOptions? ResultOptions { get; private set; }
    public bool PlaceOnPageRequested { get; private set; }
    internal void ChooseCorner(int index) => _posCombo.SelectedIndex = index;
    internal string? ChosenBox => _emptySigFieldCombo is { SelectedIndex: > 0 } c ? _unsignedFields[c.SelectedIndex - 1].FieldName : null;

    public SignPdfDialog(PdfEngine engine, int currentPage, SignatureOptions? initialOptions = null, UnsignedSigFieldInfo? preselectedUnsignedField = null)
    {
        _engine = engine;
        _totalPages = Math.Max(1, engine.PageCount);
        _retainedInitialCert = initialOptions?.Certificate;
        _retainedVisibleRect = initialOptions?.VisibleRect;
        _retainedPageIndex = initialOptions is not null ? Math.Clamp(initialOptions.PageIndex, 0, _totalPages - 1) : -1;
        int preferredPage = preselectedUnsignedField is not null
            ? preselectedUnsignedField.PageIndex + 1
            : (initialOptions is not null ? initialOptions.PageIndex + 1 : currentPage);
        _currentPage = Math.Clamp(preferredPage, 1, _totalPages);
        _unsignedFields = PdfSignatureService.ListUnsignedSignatureFields(engine.RawBytes, engine.OpenedPassword);

        var shell = DialogChrome.CreateStudioShell(this, "Sign with a Certificate", 940, 610, resizable: true, minWidth: 800, minHeight: 520, iconKey: "dsc");
        // Smart proportional split: 550px left controls | 390px purposeful right preview + security rail
        var panes = DialogChrome.CreateSplitInspector(leftWidth: 550);
        shell.Workspace.Children.Add(panes.Root);

        // ==================== LEFT PANE: Certificate, Details & Placement ====================
        var sp = new StackPanel();

        if (preselectedUnsignedField is not null)
        {
            string slotDesc = string.Equals(preselectedUnsignedField.DisplayLabel, preselectedUnsignedField.FieldName, StringComparison.OrdinalIgnoreCase)
                ? preselectedUnsignedField.FieldName
                : $"{preselectedUnsignedField.DisplayLabel} ({preselectedUnsignedField.FieldName})";
            sp.Children.Add(DialogChrome.DiagnosticStrip($"You sign in the box \"{slotDesc}\" on page {preselectedUnsignedField.PageIndex + 1}.", "success", topMargin: 0));
            sp.Children.Add(new Border { Height = 8 });
        }
        if (engine.SignatureCount > 0 && PdfSignatureService.HasStrictNoChangesLock(engine.RawBytes))
        {
            sp.Children.Add(DialogChrome.DiagnosticStrip("Notice: This PDF has a locked certifying signature (/DocMDP P=1). Co-signing will invalidate the author's lock.", "warn", topMargin: 0));
            sp.Children.Add(new Border { Height = 8 });
        }
        if (engine.IsEncrypted)
        {
            sp.Children.Add(DialogChrome.DiagnosticStrip(
                engine.SignatureCount > 0
                    ? "Notice: Password-encrypted PDFs with existing signatures cannot be co-signed without altering encryption."
                    : "Notice: This PDF is password-protected. Ensure you have signing permissions.",
                "info", topMargin: 0));
            sp.Children.Add(new Border { Height = 8 });
        }

        // Section 1: Certificate Source (Clean Radio Selector + Dynamic Active Panel)
        sp.Children.Add(DialogChrome.Eyebrow("1. Certificate", 0, 6));
        var srcRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        _rbWinStore.Content = "USB token or Windows";
        _rbWinStore.FontSize = 11.8;
        _rbWinStore.Margin = new Thickness(0, 0, 16, 0);
        _rbPfxFile.Content = "Certificate file (.pfx, .p12)";
        _rbPfxFile.FontSize = 11.8;
        srcRow.Children.Add(_rbWinStore);
        srcRow.Children.Add(_rbPfxFile);
        sp.Children.Add(srcRow);

        // Windows Store / USB Token panel
        _storePanel.Children.Add(_certCombo);
        var certBtnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
        var refreshBtn = DialogChrome.SmallButton("↻ Refresh", (s, _) => { LoadWinCerts(); ((Button)s).SayFor2Seconds($"{_winCerts.Count} found"); });
        refreshBtn.Margin = new Thickness(0, 0, 6, 0);
        _inspectCertBtn = DialogChrome.SmallButton("Show Certificate...", (_, _) => InspectSelectedCertificate());
        _inspectCertBtn.ToolTip = "Opens the Windows view of this certificate";
        certBtnRow.Children.Add(refreshBtn);
        certBtnRow.Children.Add(_inspectCertBtn);
        _storePanel.Children.Add(certBtnRow);

        _certInfoText = new TextBlock { FontSize = 11.2, TextWrapping = TextWrapping.Wrap };
        _certInfoText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var certInfoCard = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(12, 8, 12, 8), Child = _certInfoText };
        certInfoCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        certInfoCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        _storePanel.Children.Add(certInfoCard);
        sp.Children.Add(_storePanel);

        // PFX File panel
        var pfxDock = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var browsePfx = DialogChrome.SmallButton("Browse...", (_, _) => BrowsePfx());
        browsePfx.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(browsePfx, Dock.Right);
        pfxDock.Children.Add(browsePfx);
        pfxDock.Children.Add(_pfxPathBox);
        _pfxPanel.Children.Add(pfxDock);
        _pfxPanel.Children.Add(DialogChrome.FieldLabel("Password of the file"));
        _pfxPanel.Children.Add(_pfxPwdBox);
        _pfxPanel.Visibility = Visibility.Collapsed;
        sp.Children.Add(_pfxPanel);

        sp.Children.Add(DialogChrome.HairlineDivider(10, 10));

        // Section 2: Reason & Location
        sp.Children.Add(DialogChrome.Eyebrow("2. Reason and place (optional)", 0, 6));
        _reasonBox = new TextBox { Text = initialOptions?.Reason ?? "", Height = 28, FontSize = 12 };
        _locationBox = new TextBox { Text = initialOptions?.Location ?? "", Height = 28, FontSize = 12 };

        var reasonPresets = new WrapPanel { Margin = new Thickness(0, 0, 0, 7) };
        foreach (var (lbl, txt, isCust) in new[]
        {
            ("Approved", "Digitally Approved", false),
            ("Attested", "True Copy Attested", false),
            ("Reviewed", "Reviewed & Verified", false),
            ("Tax Filing", "Statutory / Tax Filing", false),
            ("Custom", "Digitally Signed", true),
            ("None", "", false)
        })
        {
            string val = txt;
            bool cust = isCust;
            var rb = DialogChrome.SmallButton(lbl, (_, _) =>
            {
                _customReasonActive = cust;
                _suppressReasonTextEvent = true;
                if (!cust || string.IsNullOrWhiteSpace(_reasonBox.Text)) _reasonBox.Text = val;
                _suppressReasonTextEvent = false;
                if (cust) { _reasonBox.Focus(); _reasonBox.SelectAll(); }
                UpdateReasonChipHighlights();
                UpdateStampPreview();
            });
            rb.Height = 24; rb.Padding = new Thickness(8, 0, 8, 0); rb.FontSize = 11.0; rb.Margin = new Thickness(0, 0, 4, 4);
            _reasonChips.Add((rb, val, cust));
            reasonPresets.Children.Add(rb);
        }
        sp.Children.Add(reasonPresets);

        var pair = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var rCol = new StackPanel(); rCol.Children.Add(DialogChrome.FieldLabel("Reason")); rCol.Children.Add(_reasonBox); Grid.SetColumn(rCol, 0);
        var lCol = new StackPanel(); lCol.Children.Add(DialogChrome.FieldLabel("Place")); lCol.Children.Add(_locationBox); Grid.SetColumn(lCol, 2);
        pair.Children.Add(rCol); pair.Children.Add(lCol);
        sp.Children.Add(pair);

        sp.Children.Add(DialogChrome.HairlineDivider(2, 10));

        // Section 3: Placement, Quick Position & Empty Signature Boxes
        sp.Children.Add(DialogChrome.Eyebrow("3. Where the signature goes", 0, 6));
        sp.Children.Add(DialogChrome.ToggleSwitchRow("Show the signature on the page", initialOptions?.VisibleRect is not null || initialOptions is null, _ => SyncVisibleState(), out _swVisible));

        _placementDetails = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        var pgRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var pgLbl = DialogChrome.FieldLabel($"Page (1–{_totalPages}):", 0);
        pgLbl.VerticalAlignment = VerticalAlignment.Center; pgLbl.Margin = new Thickness(0, 0, 6, 4);
        _pageBox = new TextBox { Text = _currentPage.ToString(), Width = 54, Height = 26, HorizontalContentAlignment = HorizontalAlignment.Center, FontSize = 11.5, Margin = new Thickness(0, 0, 6, 4) };
        pgRow.Children.Add(pgLbl); pgRow.Children.Add(_pageBox);
        foreach (var (plbl, pnum) in new[] { ("Page 1", 1), ("Current", _currentPage), ("Last", _totalPages) })
        {
            int target = pnum;
            var pb = DialogChrome.SmallButton(plbl, (_, _) => { _pageBox.Text = target.ToString(); UpdatePageChipHighlights(); UpdateStampPreview(); });
            pb.Height = 24; pb.Padding = new Thickness(8, 0, 8, 0); pb.FontSize = 11.0; pb.Margin = new Thickness(0, 0, 4, 4);
            _pageChips.Add((pb, target));
            pgRow.Children.Add(pb);
        }
        _placementDetails.Children.Add(pgRow);

        var posPair = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        posPair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (_unsignedFields.Count > 0)
        {
            posPair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            posPair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var posCol = new StackPanel();
        posCol.Children.Add(DialogChrome.FieldLabel("Position"));
        _posCombo = new ComboBox { Height = 28, FontSize = 11.5 };
        _posCombo.Items.Add("Bottom Right");
        _posCombo.Items.Add("Bottom Left");
        _posCombo.Items.Add("Top Right");
        _posCombo.Items.Add("Top Left");
        _posCombo.SelectedIndex = 0;
        _posCombo.SelectionChanged += (_, _) => { _posComboChangedByUser = true; UpdateStampPreview(); };
        posCol.Children.Add(_posCombo);
        Grid.SetColumn(posCol, 0);
        posPair.Children.Add(posCol);

        if (_unsignedFields.Count > 0)
        {
            var ufCol = new StackPanel();
            ufCol.Children.Add(DialogChrome.FieldLabel("Signature box"));
            _emptySigFieldCombo = new ComboBox { Height = 28, FontSize = 11.5 };
            _emptySigFieldCombo.Items.Add("New box");
            foreach (UnsignedSigFieldInfo uf in _unsignedFields)
            {
                string label = string.Equals(uf.DisplayLabel, uf.FieldName, StringComparison.OrdinalIgnoreCase)
                    ? $"{uf.FieldName} (p.{uf.PageIndex + 1})"
                    : $"{uf.DisplayLabel} [{uf.FieldName}] (p.{uf.PageIndex + 1})";
                _emptySigFieldCombo.Items.Add(label);
            }
            int preIdx = preselectedUnsignedField is not null
                ? _unsignedFields.FindIndex(f => f.PageIndex == preselectedUnsignedField.PageIndex &&
                    string.Equals(f.FieldName, preselectedUnsignedField.FieldName, StringComparison.OrdinalIgnoreCase))
                : (initialOptions is not null && !string.IsNullOrWhiteSpace(initialOptions.TargetEmptySigFieldName)
                    ? _unsignedFields.FindIndex(f => string.Equals(f.FieldName, initialOptions.TargetEmptySigFieldName, StringComparison.OrdinalIgnoreCase))
                    : -1);
            _emptySigFieldCombo.SelectedIndex = preIdx >= 0 ? preIdx + 1 : (preselectedUnsignedField is not null ? 1 : 0);
            _emptySigFieldCombo.SelectionChanged += (_, _) =>
            {
                if (_emptySigFieldCombo.SelectedIndex > 0 && _emptySigFieldCombo.SelectedIndex <= _unsignedFields.Count)
                {
                    var sel = _unsignedFields[_emptySigFieldCombo.SelectedIndex - 1];
                    _pageBox.Text = (sel.PageIndex + 1).ToString();
                    UpdatePageChipHighlights();
                }
                SyncVisibleState();
            };
            ufCol.Children.Add(_emptySigFieldCombo);
            Grid.SetColumn(ufCol, 2);
            posPair.Children.Add(ufCol);
        }
        _placementDetails.Children.Add(posPair);
        sp.Children.Add(_placementDetails);

        panes.LeftPane.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = sp };

        // ==================== RIGHT PANE: Smart Proportional Stamp Preview, Mini-Page & Security ====================
        var rightSp = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };

        // Card A: True-to-Scale ISO 32000-2 Stamp Preview (Compact, proportional, crisp white paper swatch!)
        rightSp.Children.Add(DialogChrome.Eyebrow("How it will look", 0, 6));
        var paperSwatch = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 14, 14, 14),
            MinHeight = 112,
            Margin = new Thickness(0, 0, 0, 12),
            SnapsToDevicePixels = true
        };
        _stampPreviewHost = new Border { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        paperSwatch.Child = _stampPreviewHost;
        rightSp.Children.Add(paperSwatch);

        // Card B: Mini-Page Placement Map + Active Trust Badges (compact & informative, zero wasted space!)
        rightSp.Children.Add(DialogChrome.Eyebrow("Place on the page", 0, 6));
        var mapCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 12),
            SnapsToDevicePixels = true
        };
        mapCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
        mapCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        var mapGrid = new Grid();
        mapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        mapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        mapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _miniPageCanvas = new Canvas { Width = 78, Height = 104, Background = Brushes.White, ClipToBounds = true };
        var miniPageFrame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(186, 194, 204)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Child = _miniPageCanvas,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(miniPageFrame, 0);
        mapGrid.Children.Add(miniPageFrame);

        var mapInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _placementSummaryText = new TextBlock { FontSize = 11.4, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 7) };
        _placementSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        _trustBadgeWrap = new WrapPanel();
        mapInfo.Children.Add(_placementSummaryText);
        mapInfo.Children.Add(_trustBadgeWrap);
        Grid.SetColumn(mapInfo, 2);
        mapGrid.Children.Add(mapInfo);
        mapCard.Child = mapGrid;
        rightSp.Children.Add(mapCard);

        // Card C: Appearance & Long-Term Trust Toggles (Every single one updates preview live!)
        rightSp.Children.Add(DialogChrome.Eyebrow("Options", 0, 6));
        var optsCardSp = new StackPanel();
        optsCardSp.Children.Add(DialogChrome.ToggleSwitchRow("Show date and time", initialOptions?.ShowDate ?? true, _ => UpdateStampPreview(), out _swDate));
        optsCardSp.Children.Add(DialogChrome.ToggleSwitchRow("Show who issued the certificate", initialOptions?.ShowIssuer ?? false, _ => UpdateStampPreview(), out _swIssuer));
        optsCardSp.Children.Add(DialogChrome.ToggleSwitchRow("Allow no changes after signing", initialOptions?.LockAfterSigning ?? false, _ => UpdateStampPreview(), out _swLock));

        bool allowOnlineLtv = !PdfSignatureService.StrictOfflineRevocation;
        bool initLtv = allowOnlineLtv && (initialOptions is null || initialOptions.IncludeTimestamp || initialOptions.EmbedLtvDss);
        optsCardSp.Children.Add(DialogChrome.ToggleSwitchRow("Add a time stamp from the internet, so the signature can be checked for years", initLtv, _ => UpdateStampPreview(), out _swTimestamp));
        _swTimestamp.IsEnabled = allowOnlineLtv;
        if (!allowOnlineLtv)
        {
            var offNote = new TextBlock { Text = "Not available while strict offline mode is on in Settings.", FontSize = 10.6, Margin = new Thickness(0, 2, 0, 0) };
            offNote.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk3Brush");
            optsCardSp.Children.Add(offNote);
        }

        var optsCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 8, 12, 8), Child = optsCardSp };
        optsCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
        optsCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        rightSp.Children.Add(optsCard);

        var rightWell = new Border { Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = rightSp } };
        rightWell.SetResourceReference(Border.BackgroundProperty, "KoraKagazChromeBrush");
        panes.RightPane.Child = rightWell;

        // Wire live reactive events
        _rbWinStore.Checked += (_, _) => SyncSourcePanels();
        _rbPfxFile.Checked += (_, _) => SyncSourcePanels();
        _certCombo.SelectionChanged += (_, _) => UpdateCertInfoAndPreview();
        _reasonBox.TextChanged += (_, _) =>
        {
            if (!_suppressReasonTextEvent)
            {
                _customReasonActive = false;
                UpdateReasonChipHighlights();
            }
            UpdateStampPreview();
        };
        _locationBox.TextChanged += (_, _) => UpdateStampPreview();
        _pageBox.NumberOnly(1, _totalPages, whole: true);
        _pageBox.TextChanged += (_, _) => { UpdatePageChipHighlights(); UpdateStampPreview(); };

        // Footer
        _footerStatusText = new TextBlock { FontSize = 11.4, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 420 };
        _footerStatusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        _placeBtn = DialogChrome.SecondaryButton("Place on Page...", (_, _) => Commit(placeInteractive: true));
        var signBtn = DialogChrome.PrimaryButton("Sign Now", (_, _) => Commit(placeInteractive: false));
        shell.SetFooter([_footerStatusText], [cancelBtn, _placeBtn, signBtn]);

        Closed += (_, _) => DisposeUnselectedCertificates(DialogResult == true ? ResultOptions?.Certificate : null);

        LoadWinCerts();
        if (initialOptions?.Certificate is not null)
        {
            string wantThumb = initialOptions.Certificate.Thumbprint;
            int match = _winCerts.FindIndex(c => string.Equals(c.Certificate.Thumbprint, wantThumb, StringComparison.OrdinalIgnoreCase));
            if (match >= 0) { _rbWinStore.IsChecked = true; _certCombo.SelectedIndex = match; }
            else _rbPfxFile.IsChecked = true;
        }
        _posComboChangedByUser = false;
        SyncSourcePanels();
        UpdateReasonChipHighlights();
        UpdatePageChipHighlights();
        SyncVisibleState();
    }

    private void ApplyChipHighlight(Button btn, bool active)
    {
        if (active)
        {
            btn.SetResourceReference(Button.BackgroundProperty, "KoraKagazAccentSoftBrush");
            btn.SetResourceReference(Button.BorderBrushProperty, "KoraKagazAccentBorderBrush");
            btn.SetResourceReference(Button.ForegroundProperty, "KoraKagazAccentTextBrush");
            btn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            btn.ClearValue(Button.BackgroundProperty);
            btn.ClearValue(Button.BorderBrushProperty);
            btn.ClearValue(Button.ForegroundProperty);
            btn.FontWeight = FontWeights.Normal;
        }
    }

    private void UpdateReasonChipHighlights()
    {
        string cur = _reasonBox.Text.Trim();
        foreach (var (btn, presetVal, isCust) in _reasonChips)
        {
            bool active = isCust ? _customReasonActive : !_customReasonActive && string.Equals(cur, presetVal, StringComparison.OrdinalIgnoreCase);
            ApplyChipHighlight(btn, active);
        }
    }

    private void UpdatePageChipHighlights()
    {
        int parsed = Entries.TryWhole(_pageBox.Text, out int p) ? p : -1;
        bool lit = false;
        foreach (var (btn, targetPg) in _pageChips)
        {
            bool active = !lit && parsed == targetPg;
            if (active) lit = true;
            ApplyChipHighlight(btn, active);
        }
    }

    private void SyncSourcePanels()
    {
        bool useStore = _rbWinStore.IsChecked == true;
        _storePanel.Visibility = useStore ? Visibility.Visible : Visibility.Collapsed;
        _pfxPanel.Visibility = useStore ? Visibility.Collapsed : Visibility.Visible;
        UpdateCertInfoAndPreview();
    }

    private void SyncVisibleState()
    {
        bool vis = _swVisible.IsChecked == true;
        bool targetingEmbeddedBox = _emptySigFieldCombo is not null && _emptySigFieldCombo.SelectedIndex > 0;
        _placementDetails.IsEnabled = vis;
        _posCombo.IsEnabled = vis && !targetingEmbeddedBox;
        _placeBtn.IsEnabled = vis && !targetingEmbeddedBox;
        _swDate.IsEnabled = vis;
        _swIssuer.IsEnabled = vis;
        UpdateStampPreview();
    }

    private void LoadWinCerts()
    {
        // The chosen one stays chosen: signing with another by accident cannot be undone
        string? chosen = _certCombo.SelectedIndex >= 0 && _certCombo.SelectedIndex < _winCerts.Count ? _winCerts[_certCombo.SelectedIndex].Certificate.Thumbprint : null;
        DisposeUnselectedCertificates(keepCert: null);
        _winCerts = PdfSignatureService.ListWindowsSigningCertificates();
        _rbWinStore.Content = $"On this PC or a USB token ({_winCerts.Count})";
        _certCombo.Items.Clear();
        foreach (SignerCertItem c in _winCerts) _certCombo.Items.Add(c.ToString());
        if (_winCerts.Count > 0) _certCombo.SelectedIndex = Math.Max(0, _winCerts.ToList().FindIndex(c => c.Certificate.Thumbprint == chosen));
        else _certCombo.Items.Add("No certificate found");
        UpdateCertInfoAndPreview();
    }

    private void InspectSelectedCertificate()
    {
        if (_certCombo.SelectedIndex < 0 || _certCombo.SelectedIndex >= _winCerts.Count) return;
        SignerCertItem item = _winCerts[_certCombo.SelectedIndex];
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            PdfSignatureService.ShowWindowsCertificateProperties(item.Certificate.RawData, hwnd, $"Certificate — {item.DisplayName}");
        }
        catch (Exception ex) { MessageBox.Show(this, $"Could not open certificate properties: {ex.Plain()}", "Certificate Properties", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void BrowsePfx()
    {
        var dlg = new OpenFileDialog { Title = "Select Signing Certificate (.pfx / .p12)", Filter = "PKCS#12 Certificate (*.pfx;*.p12)|*.pfx;*.p12" };
        if (Outside.Choose(dlg, this) == true)
        {
            _rbPfxFile.IsChecked = true;
            _pfxPathBox.Text = dlg.FileName;
            if (_pfxCert is not null) { try { _pfxCert.Dispose(); } catch (Exception ex) { AppLogger.Warn("DSC", "PFX cert dispose warning", ex.Message); } _pfxCert = null; }
            UpdateCertInfoAndPreview();
        }
    }

    private void UpdateCertInfoAndPreview()
    {
        if (_rbWinStore.IsChecked == true)
        {
            if (_certCombo.SelectedIndex >= 0 && _certCombo.SelectedIndex < _winCerts.Count)
            {
                SignerCertItem item = _winCerts[_certCombo.SelectedIndex];
                bool expired = DateTime.Now > item.NotAfter;
                _certInfoText.Text = $"Signer: {item.DisplayName}\nIssuer: {item.IssuerName}  ·  Valid thru {WindowsDateTime.FormatDate(item.NotAfter)}{(expired ? " (EXPIRED)" : "")}";
                _inspectCertBtn.IsEnabled = true;
            }
            else
            {
                _certInfoText.Text = "No certificate found. Plug in your USB token and click Refresh, or choose a certificate file.";
                _inspectCertBtn.IsEnabled = false;
            }
        }
        UpdateStampPreview();
    }

    /// <summary>The chosen corner of the page as it is seen.</summary>
    internal PdfRect CornerBox(int page)
    {
        PdfPageSize sz = _engine.PageSizes[page];
        double w = Math.Min(228.0, Math.Max(40.0, sz.WidthPt - 16.0)), h = Math.Min(68.0, Math.Max(20.0, sz.HeightPt - 16.0));
        double marginX = Math.Min(36.0, Math.Max(4.0, (sz.WidthPt - w) * 0.5)), marginY = Math.Min(36.0, Math.Max(4.0, (sz.HeightPt - h) * 0.5));
        bool left = _posCombo.SelectedIndex is 1 or 3, top = _posCombo.SelectedIndex is 2 or 3;
        return _engine.SeenToPdf(page, new Rect(left ? marginX : sz.WidthPt - marginX - w, top ? marginY : sz.HeightPt - marginY - h, w, h));
    }

    /// <summary>Size of the box that will be signed, as it is seen.</summary>
    private Size SignatureBoxSize()
    {
        int page = Math.Clamp(Entries.TryWhole(_pageBox.Text, out int p) ? p - 1 : _currentPage - 1, 0, _totalPages - 1);
        if (_emptySigFieldCombo is { SelectedIndex: > 0 } c && c.SelectedIndex <= _unsignedFields.Count)
            return PdfSignatureService.SeenSignatureSize(_engine.PdfToSeen(_unsignedFields[c.SelectedIndex - 1].PageIndex, _unsignedFields[c.SelectedIndex - 1].Rect).Size, ownBox: true);
        bool kept = _retainedVisibleRect is not null && !_posComboChangedByUser && page == _retainedPageIndex;
        return PdfSignatureService.SeenSignatureSize(_engine.PdfToSeen(page, kept ? _retainedVisibleRect!.Value : CornerBox(page)).Size, ownBox: false);
    }

    private void UpdateStampPreview()
    {
        bool visible = _swVisible.IsChecked == true;
        bool showDate = _swDate.IsChecked == true;
        bool showIssuer = _swIssuer.IsChecked == true;
        bool locked = _swLock.IsChecked == true;
        bool ltv = _swTimestamp.IsChecked == true && _swTimestamp.IsEnabled;

        string signerName = "Your Digital Signature";
        string issuerName = "Certifying Authority";
        if (_rbWinStore.IsChecked == true && _certCombo.SelectedIndex >= 0 && _certCombo.SelectedIndex < _winCerts.Count)
        {
            signerName = _winCerts[_certCombo.SelectedIndex].DisplayName;
            issuerName = _winCerts[_certCombo.SelectedIndex].IssuerName;
        }
        else if (!string.IsNullOrWhiteSpace(_pfxPathBox.Text))
        {
            signerName = Path.GetFileNameWithoutExtension(_pfxPathBox.Text.Trim());
            issuerName = "PKCS#12 Certificate";
        }

        // 1. Update Stamp Preview Swatch (Compact 274x82 ISO Vector or Invisible Indicator)
        if (!visible)
        {
            var invStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            invStack.Children.Add(new TextBlock
            {
                Text = "Invisible signature",
                FontSize = 12.2, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromRgb(30, 64, 175))
            });
            invStack.Children.Add(new TextBlock
            {
                Text = $"Signed by {signerName}. Nothing is drawn on the page.",
                FontSize = 10.8, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 270, Margin = new Thickness(0, 4, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105))
            });
            _stampPreviewHost.Child = invStack;
        }
        else
        {
            Size box = SignatureBoxSize();
            (double w, double h) = (box.Width, box.Height);
            var options = new SignatureOptions(null!, 0, null, _reasonBox.Text.Trim(), _locationBox.Text.Trim(), ShowDate: showDate, ShowIssuer: showIssuer);
            double fit = Math.Min(290.0 / w, 104.0 / h);
            _stampPreviewHost.Child = new System.Windows.Controls.Image
            {
                Source = PdfSignatureService.DrawVisibleSignature(w, h, signerName, issuerName, DateTimeOffset.Now, options, fit * 2),
                MaxWidth = w * fit,
                MaxHeight = h * fit,
                Stretch = Stretch.Uniform
            };
        }

        // 2. Update Mini-Page Placement Indicator Live!
        _miniPageCanvas.Children.Clear();
        // Faint document text lines on mini-page silhouette
        for (int i = 0; i < 6; i++)
        {
            var ln = new Rectangle { Width = i == 5 ? 36 : 58, Height = 2.2, RadiusX = 1, RadiusY = 1, Fill = new SolidColorBrush(Color.FromRgb(226, 232, 240)) };
            Canvas.SetLeft(ln, 10);
            Canvas.SetTop(ln, 12 + i * 9);
            _miniPageCanvas.Children.Add(ln);
        }

        int targetPg = Entries.TryWhole(_pageBox.Text, out int p) ? Math.Clamp(p, 1, _totalPages) : _currentPage;
        bool usingSlot = _emptySigFieldCombo is not null && _emptySigFieldCombo.SelectedIndex > 0 && _emptySigFieldCombo.SelectedIndex <= _unsignedFields.Count;
        string posDesc;
        if (!visible)
        {
            posDesc = "Not shown on the page";
        }
        else if (usingSlot)
        {
            UnsignedSigFieldInfo uf = _unsignedFields[_emptySigFieldCombo!.SelectedIndex - 1];
            targetPg = uf.PageIndex + 1;
            posDesc = $"Page {targetPg} / {_totalPages} · Embedded box \"{uf.DisplayLabel}\"";
            PdfPageSize sz = _engine.PageSizes[Math.Clamp(uf.PageIndex, 0, _engine.PageSizes.Count - 1)];
            Rect at = _engine.PdfToSeen(Math.Clamp(uf.PageIndex, 0, _engine.PageSizes.Count - 1), uf.Rect);
            double rx = Math.Clamp(at.Left / Math.Max(1, sz.WidthPt) * 78.0, 3, 48);
            double ry = Math.Clamp(at.Top / Math.Max(1, sz.HeightPt) * 104.0, 3, 84);
            double rw = Math.Clamp(at.Width / Math.Max(1, sz.WidthPt) * 78.0, 20, 36);
            double rh = Math.Clamp(at.Height / Math.Max(1, sz.HeightPt) * 104.0, 10, 22);
            AddMiniStampRect(rx, ry, rw, rh);
        }
        else
        {
            string posName = _posCombo.SelectedItem?.ToString() ?? "Bottom Right";
            posDesc = $"Page {targetPg} / {_totalPages} · {posName}";
            (double rx, double ry) = _posCombo.SelectedIndex switch
            {
                1 => (6.0, 82.0),  // Bottom Left
                2 => (42.0, 7.0),  // Top Right
                3 => (6.0, 7.0),   // Top Left
                _ => (42.0, 82.0)  // Bottom Right
            };
            AddMiniStampRect(rx, ry, 30, 14);
        }

        _placementSummaryText.Text = posDesc;

        // 3. Live Trust & Option Badges
        _trustBadgeWrap.Children.Clear();
        void AddBadge(string text, string variant)
        {
            var chip = DialogChrome.Chip(text, variant);
            chip.Margin = new Thickness(0, 0, 5, 4);
            _trustBadgeWrap.Children.Add(chip);
        }
        AddBadge(visible ? "On the page" : "Not visible", visible ? "success" : "info");
        if (visible && showDate) AddBadge("Date and time", "muted");
        if (visible && showIssuer) AddBadge("Issuer", "muted");
        if (locked) AddBadge("No changes afterwards", "warn");
        if (ltv) AddBadge("Time stamp", "success");

        _footerStatusText.Text = visible ? $"Page {targetPg} of {_totalPages}" : "The signature is not shown on a page";
    }

    private void AddMiniStampRect(double x, double y, double w, double h)
    {
        var rect = new Border
        {
            Width = w, Height = h, CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromArgb(65, 224, 79, 91)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(224, 79, 91)),
            BorderThickness = new Thickness(1.4)
        };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        _miniPageCanvas.Children.Add(rect);
    }

    private void DisposeUnselectedCertificates(X509Certificate2? keepCert)
    {
        foreach (SignerCertItem item in _winCerts)
        {
            if (!ReferenceEquals(item.Certificate, keepCert))
                try { item.Certificate.Dispose(); } catch (Exception ex) { AppLogger.Warn("DSC", "Store cert dispose warning", ex.Message); }
        }
        if (_pfxCert is not null && !ReferenceEquals(_pfxCert, keepCert) && !ReferenceEquals(_pfxCert, _retainedInitialCert))
        {
            try { _pfxCert.Dispose(); } catch (Exception ex) { AppLogger.Warn("DSC", "PFX cert dispose warning", ex.Message); }
            _pfxCert = null;
        }
    }

    private void Commit(bool placeInteractive)
    {
        X509Certificate2? cert;
        try
        {
            if (_rbPfxFile.IsChecked == true)
            {
                string path = _pfxPathBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(path) && _retainedInitialCert is not null)
                    cert = _retainedInitialCert;
                else
                {
                    if (!File.Exists(path))
                    {
                        MessageBox.Show(this, "Select a valid .pfx or .p12 certificate file first.", "Sign PDF", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    _pfxCert ??= PdfSignatureService.LoadPfxCertificate(path, _pfxPwdBox.Password);
                    cert = _pfxCert;
                }
            }
            else if (_certCombo.SelectedIndex >= 0 && _certCombo.SelectedIndex < _winCerts.Count)
            {
                cert = _winCerts[_certCombo.SelectedIndex].Certificate;
            }
            else
            {
                MessageBox.Show(this, "No valid signing certificate selected. Plug in your USB DSC token and click Refresh, or select a .PFX file.", "Sign PDF", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not load signing certificate: {ex.Plain()}", "Sign PDF", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (!PdfSignatureService.CertificatePermitsDocumentSigning(cert, out _) &&
            MessageBox.Show(this, $"The certificate \"{cert.GetNameInfo(X509NameType.SimpleName, false)}\" is not made for signing documents. Whoever checks this signature will see it as not valid.\n\nSign with it anyway?",
                "Sign PDF", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        DateTime nowLocal = DateTime.Now;
        if (nowLocal > cert.NotAfter || nowLocal < cert.NotBefore)
        {
            string state = nowLocal > cert.NotAfter
                ? $"expired on {WindowsDateTime.FormatDate(cert.NotAfter)}"
                : $"is not valid until {WindowsDateTime.FormatDate(cert.NotBefore)}";
            if (MessageBox.Show(this,
                $"Warning: The selected DSC certificate ({cert.GetNameInfo(X509NameType.SimpleName, false)}) {state}.\n\nPortals typically reject signatures from expired certificates.\n\nProceed anyway?",
                "Certificate Validity Warning", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }

        if (!Entries.TryWhole(_pageBox.Text, out int pageNum) || pageNum < 1 || pageNum > _totalPages)
        {
            MessageBox.Show(this, $"Enter a valid page number between 1 and {_totalPages}.", "Sign PDF", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int pgIdx = pageNum - 1;
        string? targetEmptyField = null;
        PdfRect? rect = null;
        if (_emptySigFieldCombo is not null && _emptySigFieldCombo.SelectedIndex > 0 && _emptySigFieldCombo.SelectedIndex <= _unsignedFields.Count)
        {
            UnsignedSigFieldInfo uf = _unsignedFields[_emptySigFieldCombo.SelectedIndex - 1];
            pgIdx = uf.PageIndex;
            targetEmptyField = uf.FieldName;
            rect = _swVisible.IsChecked == true ? uf.Rect : null;
        }
        else if (_swVisible.IsChecked == true)
        {
            if (_retainedVisibleRect is PdfRect keptRect && !_posComboChangedByUser && pgIdx == _retainedPageIndex)
                rect = keptRect;
            else
            {
                rect = CornerBox(pgIdx);
            }
        }

        bool useLtv = _swTimestamp.IsChecked == true && !PdfSignatureService.StrictOfflineRevocation;
        ResultOptions = new SignatureOptions(
            Certificate: cert,
            PageIndex: pgIdx,
            VisibleRect: rect,
            Reason: _reasonBox.Text.Trim(),
            Location: _locationBox.Text.Trim(),
            SilentPin: false,
            ShowDate: _swDate.IsChecked == true,
            ShowIssuer: _swIssuer.IsChecked == true,
            LockAfterSigning: _swLock.IsChecked == true,
            TargetEmptySigFieldName: targetEmptyField,
            IncludeTimestamp: useLtv,
            EmbedLtvDss: useLtv);
        PlaceOnPageRequested = placeInteractive;
        DialogResult = true;
    }
}

// ===========================================================================
// 3. Verify Digital Signatures Dialog (Full Forensic Tools, Cert Export & Trust Store)
// ===========================================================================
public sealed class VerifySignaturesDialog : FluentWindow
{
    public bool TrustStoreUpdated { get; private set; }
    public SignatureVerificationResult? RequestedRevisionView { get; private set; }

    public VerifySignaturesDialog(
        string fileName,
        List<SignatureVerificationResult> results,
        int highlightSignatureIndex = -1,
        bool allowViewRevision = false,
        byte[]? sourcePdfBytes = null,
        string? sourcePassword = null,
        bool checkedOnline = true)
    {
        var shell = DialogChrome.CreateStudioShell(this, $"Signatures — {fileName}", 760, 560, resizable: true, minWidth: 600, minHeight: 420, subtitleChip: results.Count.ToString(), iconKey: "dsc");

        var sp = new StackPanel();
        if (results.Count > 0)
            sp.Children.Add(DialogChrome.DiagnosticStrip(PdfSignatureService.StrictOfflineRevocation
                ? "Checked on this PC only, because strict offline mode is on. Whether a certificate was cancelled since then could not be asked. Turn the mode off in Settings, Privacy & Updates, for a full check."
                : !checkedOnline ? "Checked on this PC. The issuer's server was not asked whether a certificate was cancelled since: use \"Check now\" above the PDF for that."
                : "Full check: if a certificate names its issuer's server, that server is asked whether the certificate was cancelled. Your document is not sent.",
                PdfSignatureService.StrictOfflineRevocation ? "warn" : "muted", topMargin: 0));
        if (results.Count == 0)
        {
            sp.Children.Add(DialogChrome.DiagnosticStrip("No cryptographic digital signatures were found in this PDF.", "muted", topMargin: 0));
        }
        else
        {
            Border? focusCard = null;
            foreach (SignatureVerificationResult r in results)
            {
                SignatureVerificationResult sigCopy = r;
                string variant = r.Verdict == SignatureVerdict.Valid ? "success" : r.Verdict == SignatureVerdict.Invalid ? "accent" : "warn";
                string pillText = r.Verdict == SignatureVerdict.Valid ? "Valid" : r.Verdict == SignatureVerdict.Invalid ? "Not valid" : "Signer not proven";

                var cardSp = new StackPanel();
                var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var pill = DialogChrome.Chip(pillText, variant);
                DockPanel.SetDock(pill, Dock.Right);
                topDock.Children.Add(pill);

                bool highlighted = highlightSignatureIndex > 0 && r.Index == highlightSignatureIndex;
                string locTag = r.PageIndex >= 0 ? $"  ·  Page {r.PageIndex + 1}" : "";
                string selTag = highlighted ? "  (Selected)" : "";
                var signerTb = new TextBlock { Text = $"#{r.Index}  {r.SignerName}{locTag}{selTag}", FontSize = 13.2, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                signerTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
                topDock.Children.Add(signerTb);
                cardSp.Children.Add(topDock);

                var sumTb = new TextBlock { Text = SignedBar.InWords(r), FontSize = 11.8, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
                sumTb.SetResourceReference(TextBlock.ForegroundProperty, variant == "success" ? "KoraKagazSuccessBrush" : variant == "accent" ? "KoraKagazAccentTextBrush" : "KoraKagazWarnBrush");
                cardSp.Children.Add(sumTb);

                // Structured metadata grid
                var metaGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
                metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                void AddMeta(string lbl, string? val)
                {
                    if (string.IsNullOrWhiteSpace(val)) return;
                    int row = metaGrid.RowDefinitions.Count;
                    metaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var k = new TextBlock { Text = lbl, FontSize = 11.2, Margin = new Thickness(0, 0, 8, 2) };
                    k.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk3Brush");
                    var v = new TextBlock { Text = val, FontSize = 11.4, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 2) };
                    v.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
                    Grid.SetRow(k, row); Grid.SetColumn(k, 0);
                    Grid.SetRow(v, row); Grid.SetColumn(v, 1);
                    metaGrid.Children.Add(k); metaGrid.Children.Add(v);
                }
                AddMeta("Signed On", r.SigningTime);
                AddMeta("Issued By", r.IssuerName);
                AddMeta("Reason", r.Reason);
                cardSp.Children.Add(metaGrid);

                // Primary Actions Row
                var actRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
                if (sigCopy.CertificateBytes is { Length: > 0 })
                {
                    var certBtn = DialogChrome.SmallButton("View Certificate...", (_, _) =>
                    {
                        IntPtr hwnd = new WindowInteropHelper(this).Handle;
                        PdfSignatureService.ShowWindowsCertificateProperties(sigCopy.CertificateBytes, hwnd, $"Certificate — {sigCopy.SignerName}");
                    });
                    certBtn.Margin = new Thickness(0, 0, 6, 4);
                    actRow.Children.Add(certBtn);

                    if (PdfSignatureService.CanBeTrusted(sigCopy))
                    {
                        var trustBtn = DialogChrome.SmallButton("Trust Certificate...", (_, _) =>
                        {
                            try
                            {
                                PdfSignatureService.InstallCertificateToWindowsTrustStore(sigCopy.CertificateBytes);
                                TrustStoreUpdated = true;
                                PdfSignatureService.InvalidateVerificationCache();
                                MessageBox.Show(this, "Certificate installed to Windows Current User Trust Store. Closing this dialog will refresh status.", "Trust Updated", MessageBoxButton.OK, MessageBoxImage.Information);
                            }
                            catch (Exception ex) { MessageBox.Show(this, ex.Plain(), "Trust Certificate", MessageBoxButton.OK, MessageBoxImage.Error); }
                        });
                        trustBtn.Margin = new Thickness(0, 0, 6, 4);
                        actRow.Children.Add(trustBtn);
                    }
                }
                if (allowViewRevision && sigCopy.SignedRevisionEndOffset > 32 && !sigCopy.CoversFullDocument)
                {
                    var revBtn = DialogChrome.SmallButton("Open as Signed", (_, _) => { RequestedRevisionView = sigCopy; DialogResult = true; });
                    revBtn.Margin = new Thickness(0, 0, 6, 4);
                    actRow.Children.Add(revBtn);
                }
                if (actRow.Children.Count > 0) cardSp.Children.Add(actRow);

                // Collapsible Technical Details & Forensic Tools
                var techStack = new StackPanel { Margin = new Thickness(0, 6, 0, 2) };
                var detailsBox = new TextBox
                {
                    Text = $"Format: {r.SubFilter}{Environment.NewLine}{r.Details}", IsReadOnly = true, FontSize = 11.0, TextWrapping = TextWrapping.Wrap,
                    Padding = new Thickness(8, 6, 8, 6), MaxHeight = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 8)
                };
                if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) detailsBox.FontFamily = mf;
                techStack.Children.Add(detailsBox);

                var secRow = new WrapPanel();
                if (sigCopy.CertificateBytes is { Length: > 0 })
                {
                    var expBtn = DialogChrome.SmallButton("Save Certificate...", (_, _) =>
                    {
                        string safe = string.Concat(sigCopy.SignerName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                        var sfd = new SaveFileDialog { FileName = $"{safe}.cer", Filter = "X.509 Certificate (*.cer)|*.cer" };
                        DialogPathMemory.ApplySaveDirectory(sfd);
                        if (Outside.Choose(sfd, this) == true)
                        {
                            DialogPathMemory.RememberSavePath(sfd.FileName);
                            try
                            {
                                PdfOperations.SaveAtomic(sfd.FileName, sigCopy.CertificateBytes);
                                MessageBox.Show(this, $"Certificate exported to:\n{sfd.FileName}", "Export Certificate", MessageBoxButton.OK, MessageBoxImage.Information);
                            }
                            catch (Exception ex) { MessageBox.Show(this, ex.Plain(), "Export Certificate", MessageBoxButton.OK, MessageBoxImage.Error); }
                        }
                    });
                    expBtn.Margin = new Thickness(0, 0, 6, 4);
                    secRow.Children.Add(expBtn);
                }

                Button? copyBtn = null;
                copyBtn = DialogChrome.SmallButton("Copy Summary", (_, _) =>
                {
                    if (PdfViewControl.TrySetClipboardText($"Signature #{sigCopy.Index} — {sigCopy.SignerName}\n{sigCopy.StatusSummary}\nSigned: {sigCopy.SigningTime}\nIssuer: {sigCopy.IssuerName}\n{sigCopy.Details}"))
                        if (copyBtn is not null) copyBtn.Content = "Copied ✓";
                });
                copyBtn.Margin = new Thickness(0, 0, 6, 4);
                secRow.Children.Add(copyBtn);

                if (sourcePdfBytes is { Length: > 64 } && !sigCopy.CoversFullDocument && sigCopy.SignedRevisionEndOffset > 32)
                {
                    var auditBtn = DialogChrome.SmallButton("Changes After Signing", (_, _) =>
                    {
                        try
                        {
                            var laterSigs = results.Where(x => x.Index > sigCopy.Index).ToList();
                            RevisionForensicReport rep = PdfDiffService.InspectSignedRevisionForShadowTamper(sourcePdfBytes, sourcePassword, sigCopy.SignedRevisionEndOffset, laterSigs);
                            MessageBox.Show(this, rep.Summary, $"Signature Revision Audit — Sig #{sigCopy.Index}",
                                MessageBoxButton.OK, rep.ShadowTamperDetected ? MessageBoxImage.Error : MessageBoxImage.Information);
                        }
                        catch (Exception ex) { MessageBox.Show(this, $"Revision audit failed: {ex.Plain()}", "Revision Audit", MessageBoxButton.OK, MessageBoxImage.Warning); }
                    });
                    auditBtn.Margin = new Thickness(0, 0, 6, 4);
                    secRow.Children.Add(auditBtn);
                }
                techStack.Children.Add(secRow);

                cardSp.Children.Add(new Expander { Header = "Technical details", FontSize = 11.4, IsExpanded = false, Content = techStack });

                var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(highlighted ? 1.8 : 1), Padding = new Thickness(14, 11, 14, 11), Margin = new Thickness(0, 0, 0, 10), Child = cardSp };
                card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
                card.SetResourceReference(Border.BorderBrushProperty, highlighted ? "KoraKagazAccentBrush" : "KoraKagazBorderBrush");
                sp.Children.Add(card);
                if (highlighted) focusCard = card;
            }
            if (focusCard is not null) Loaded += (_, _) => focusCard.BringIntoView();
        }

        shell.Workspace.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = DialogChrome.CreateFocusedSheetBody(sp) });

        var certMgrBtn = DialogChrome.SecondaryButton("Windows Certificates...", (_, _) =>
        {
            try { PdfSignatureService.OpenWindowsCertificateManager(); }
            catch (Exception ex) { MessageBox.Show(this, $"Could not launch certmgr.msc: {ex.Plain()}", "Certificate Store", MessageBoxButton.OK, MessageBoxImage.Warning); }
        });
        certMgrBtn.ToolTip = "Open Windows Certificate Manager (certmgr.msc)";
        var closeBtn = DialogChrome.PrimaryButton("Close", (_, _) => DialogResult = false);
        closeBtn.IsCancel = true;
        shell.SetFooter([certMgrBtn], [closeBtn]);
    }
}

// ===========================================================================
// 4. Bulk ZIP & Multi-Format Auto-Redactor (Profiles, Per-Category Rules, Match Checklist & Inline Restore Tab)
// ===========================================================================
public sealed class MultiFormatRedactDialog : FluentWindow
{
    private readonly List<string> _inputPaths = [];
    private readonly TextBlock _inputsSummary;
    private readonly CheckBox _chkPan, _chkAadhaar, _chkGstin, _chkTan, _chkDin, _chkMobile, _chkEmail, _chkIfsc, _chkBank, _chkNames, _chkQr, _chkAutoOcr, _chkScrubNames;
    private readonly TextBox _kwBox;
    private readonly RadioButton _rbPermanent = new() { GroupName = "BulkRedMode", IsChecked = true };
    private readonly RadioButton _rbReversible = new() { GroupName = "BulkRedMode" };
    private readonly ListBox _matchesList;
    private readonly TextBlock _statusText;
    private readonly Button _scanBtn;
    private readonly Button _reviewBtn;
    private readonly Button _exportBtn;
    private readonly ObservableCollection<BulkRedactionMatch> _matches = [];
    private readonly CancellationTokenSource _dlgCts = new();
    private readonly DialogChrome.StudioShell _shell;
    private BulkRedactionPlan? _currentPlan;
    private bool _isClosed;
    private bool _isScanning;

    // Inline Tab 2: Restore Placeholders from Map
    private readonly TextBox _mapPathBox = new() { Height = 28, FontSize = 11.5 };
    private readonly TextBox _scrubbedFileBox = new() { Height = 28, FontSize = 11.5 };
    private readonly TextBlock _restoreStatus;

    public MultiFormatRedactDialog(IReadOnlyList<string>? initialPaths = null)
    {
        var shell = DialogChrome.CreateStudioShell(this, "Redact Many Files", 980, 640, resizable: true, minWidth: 800, minHeight: 520, iconKey: "redact");
        _shell = shell;

        var tabs = new TabControl { Margin = new Thickness(12, 10, 12, 10) };

        // ==================== TAB 1: Scan & Redact ====================
        var tab1 = new TabItem { Header = "Redact" };
        var panes = DialogChrome.CreateSplitInspector(leftWidth: 365);

        // Left: Sources, Profiles, Rules & Mode
        var sp = new StackPanel();
        sp.Children.Add(DialogChrome.Eyebrow("Files", 0, 6));
        var srcBtns = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var addFilesBtn = DialogChrome.SmallButton("+ Add Files / ZIPs...", (_, _) => AddFiles());
        var addFldBtn = DialogChrome.SmallButton("+ Add Folder...", (_, _) => AddFolder());
        var clearBtn = DialogChrome.SmallButton("Clear", (_, _) => ClearSources()).OnlyWhen(() => _inputPaths.Count > 0);
        addFilesBtn.Margin = new Thickness(0, 0, 6, 4); addFldBtn.Margin = new Thickness(0, 0, 6, 4); clearBtn.Margin = new Thickness(0, 0, 0, 4);
        srcBtns.Children.Add(addFilesBtn); srcBtns.Children.Add(addFldBtn); srcBtns.Children.Add(clearBtn);
        sp.Children.Add(srcBtns);

        _inputsSummary = new TextBlock { Text = "PDF, Word, Excel, pictures, folders or ZIP files. You can also drop them here.", FontSize = 11.2, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        _inputsSummary.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        sp.Children.Add(_inputsSummary);

        // Saved Profile Row
        sp.Children.Add(DialogChrome.FieldLabel("Saved choice"));
        var profRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var saveProfBtn = DialogChrome.SmallButton("Save", (_, _) => { });
        saveProfBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(saveProfBtn, Dock.Right);
        var profCombo = new ComboBox { Height = 26, FontSize = 11.4, ItemsSource = RedactionProfileStore.LoadAll() };
        if (profCombo.Items.Count > 0) profCombo.SelectedIndex = 0;
        profRow.Children.Add(saveProfBtn); profRow.Children.Add(profCombo);
        sp.Children.Add(profRow);

        // 13 Category Checkboxes
        CheckBox Mk(string lbl, bool on) => new() { Content = lbl, IsChecked = on, FontSize = 11.3, Margin = new Thickness(0, 0, 6, 4) };
        _chkPan = Mk("PAN", true); _chkAadhaar = Mk("Aadhaar", true); _chkGstin = Mk("GSTIN", true);
        _chkTan = Mk("TAN", true); _chkDin = Mk("DIN/UDIN/CIN", true); _chkMobile = Mk("Mobile", true);
        _chkEmail = Mk("Email", true); _chkIfsc = Mk("IFSC", false); _chkBank = Mk("Bank & UPI", true);
        _chkNames = Mk("Names, addresses", true); _chkQr = Mk("QR Codes", true); _chkAutoOcr = Mk("Read scans (OCR)", true);
        _chkScrubNames = Mk("File names too", true);
        var catGrid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 6) };
        foreach (CheckBox cb in new[] { _chkPan, _chkAadhaar, _chkGstin, _chkTan, _chkDin, _chkMobile, _chkEmail, _chkIfsc, _chkBank, _chkNames, _chkQr, _chkAutoOcr, _chkScrubNames })
            catGrid.Children.Add(cb);
        sp.Children.Add(catGrid);

        sp.Children.Add(DialogChrome.FieldLabel("Also these words or names (separate with commas)"));
        _kwBox = new TextBox { Height = 28, Padding = new Thickness(8, 3, 8, 3), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 8) };
        sp.Children.Add(_kwBox);

        sp.Children.Add(DialogChrome.FieldLabel("Language of scans"));
        var bulkOcrChoices = PdfOcrService.GetLanguageChoices();
        var bulkOcrCombo = new ComboBox { Height = 26, FontSize = 11.3, Margin = new Thickness(0, 0, 0, 8) };
        int bulkSelIdx = 0;
        for (int bi = 0; bi < bulkOcrChoices.Count; bi++)
        {
            bulkOcrCombo.Items.Add(bulkOcrChoices[bi].DisplayName);
            if (bulkOcrChoices[bi].Tag.Equals(PdfOcrService.DefaultLanguageTag, StringComparison.OrdinalIgnoreCase)) bulkSelIdx = bi;
        }
        if (bulkOcrCombo.Items.Count > 0) bulkOcrCombo.SelectedIndex = bulkSelIdx;
        bulkOcrCombo.SelectionChanged += (_, _) =>
        {
            if (bulkOcrCombo.SelectedIndex >= 0 && bulkOcrCombo.SelectedIndex < bulkOcrChoices.Count)
                PdfOcrService.DefaultLanguageTag = bulkOcrChoices[bulkOcrCombo.SelectedIndex].Tag;
        };
        sp.Children.Add(bulkOcrCombo);

        sp.Children.Add(DialogChrome.Eyebrow("Replace by", 2, 5));
        sp.Children.Add(DialogChrome.OptionTile(_rbPermanent, "[REDACTED], for good", "Cannot be undone", bottomMargin: 6));
        sp.Children.Add(DialogChrome.OptionTile(_rbReversible, "Placeholders such as [PAN_1]", "You also get a key file that brings the real values back", bottomMargin: 10));

        profCombo.SelectionChanged += (_, _) =>
        {
            if (profCombo.SelectedItem is not RedactionProfile rp) return;
            _chkPan.IsChecked = rp.Pan; _chkAadhaar.IsChecked = rp.Aadhaar; _chkGstin.IsChecked = rp.Gstin;
            _chkTan.IsChecked = rp.Tan; _chkDin.IsChecked = rp.DinUdinCin; _chkMobile.IsChecked = rp.Mobile;
            _chkEmail.IsChecked = rp.Email; _chkIfsc.IsChecked = rp.Ifsc; _chkBank.IsChecked = rp.BankAndUpi;
            _chkNames.IsChecked = rp.ClientNamesAddresses; _chkQr.IsChecked = rp.QrCodes;
            _chkAutoOcr.IsChecked = rp.AutoOcr; _chkScrubNames.IsChecked = rp.ScrubFilenames;
            if (!rp.IsBuiltIn) _kwBox.Text = rp.CustomKeywordsCsv;
        };
        saveProfBtn.Click += (_, _) =>
        {
            var dlgName = new NoteInputDialog { Owner = this, Title = "Save Redaction Profile Name" };
            if (dlgName.ShowDialog() != true || string.IsNullOrWhiteSpace(dlgName.NoteText)) return;
            try
            {
                RedactionProfileStore.SaveUserProfile(new RedactionProfile(
                    dlgName.NoteText.Trim().Split('\n')[0], _chkPan.IsChecked == true, _chkAadhaar.IsChecked == true,
                    _chkGstin.IsChecked == true, _chkTan.IsChecked == true, _chkDin.IsChecked == true,
                    _chkMobile.IsChecked == true, _chkEmail.IsChecked == true, _chkIfsc.IsChecked == true,
                    _chkBank.IsChecked == true, _chkNames.IsChecked == true, _chkQr.IsChecked == true,
                    _chkAutoOcr.IsChecked == true, _chkScrubNames.IsChecked == true, _kwBox.Text.Trim()));
                profCombo.ItemsSource = RedactionProfileStore.LoadAll();
                profCombo.SelectedIndex = profCombo.Items.Count - 1;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Plain(), "Save", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };

        _scanBtn = DialogChrome.PrimaryButton("Find Private Data", async (_, _) => await RunScanAsync(), isDefault: false);
        _scanBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        sp.Children.Add(_scanBtn);
        panes.LeftPane.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 12, 0), Content = sp };

        foreach (CheckBox cb in catGrid.Children.OfType<CheckBox>()) { cb.Checked += (_, _) => CheckStillValid(); cb.Unchecked += (_, _) => CheckStillValid(); }
        _kwBox.TextChanged += (_, _) => CheckStillValid();
        bulkOcrCombo.SelectionChanged += (_, _) => CheckStillValid();

        // Right: Detected Matches Checklist across all files
        var rightDock = new DockPanel { Margin = new Thickness(14, 12, 14, 12) };
        var rTop = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var toggleAllBtn = DialogChrome.SmallButton("Select All / None", (_, _) => ToggleAllMatches()).OnlyWhen(() => _matches.Count > 0);
        DockPanel.SetDock(toggleAllBtn, Dock.Right);
        rTop.Children.Add(toggleAllBtn);
        rTop.Children.Add(DialogChrome.Eyebrow("Found in all files", 4, 0));
        DockPanel.SetDock(rTop, Dock.Top);
        rightDock.Children.Add(rTop);

        _matchesList = new ListBox
        {
            ItemsSource = _matches,
            Tag = "Add files on the left, then click 'Find Private Data'",
            ItemTemplate = BuildBulkMatchCardTemplate(onCheckboxClick: null)
        };
        rightDock.Children.Add(_matchesList);
        panes.RightPane.Child = rightDock;
        tab1.Content = panes.Root;

        // ==================== TAB 2: 1-Click Restore Placeholders from Map ====================
        var tab2 = new TabItem { Header = "Bring Values Back" };
        var restSp = new StackPanel { Margin = new Thickness(20, 16, 20, 16), MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left };
        restSp.Children.Add(DialogChrome.Eyebrow("Bring the real values back", 0, 6));
        var restDesc = new TextBlock
        {
            Text = "Puts the real values back in place of [PAN_1], [GSTIN_1] and so on. You need the key file that was saved with the redacted files.",
            FontSize = 11.8, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14)
        };
        restDesc.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        restSp.Children.Add(restDesc);

        restSp.Children.Add(DialogChrome.FieldLabel("Key file (.json)"));
        var mapRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var browseMapBtn = DialogChrome.SmallButton("Browse...", (_, _) =>
        {
            var d = new OpenFileDialog { Filter = "Restore Map (*.json)|*.json|All Files (*.*)|*.*" };
            if (Outside.Choose(d, this) == true) _mapPathBox.Text = d.FileName;
        });
        browseMapBtn.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(browseMapBtn, Dock.Right);
        mapRow.Children.Add(browseMapBtn); mapRow.Children.Add(_mapPathBox);
        restSp.Children.Add(mapRow);

        restSp.Children.Add(DialogChrome.FieldLabel("Redacted file (.docx, .xlsx, .txt, .csv, .zip)"));
        var fileRow = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var browseScrubBtn = DialogChrome.SmallButton("Browse...", (_, _) =>
        {
            var d = new OpenFileDialog { Filter = "Supported (*.docx;*.xlsx;*.txt;*.csv;*.zip)|*.docx;*.xlsx;*.txt;*.csv;*.zip|All Files (*.*)|*.*" };
            if (Outside.Choose(d, this) == true) _scrubbedFileBox.Text = d.FileName;
        });
        browseScrubBtn.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(browseScrubBtn, Dock.Right);
        fileRow.Children.Add(browseScrubBtn); fileRow.Children.Add(_scrubbedFileBox);
        restSp.Children.Add(fileRow);

        var runRestBtn = DialogChrome.PrimaryButton("Restore and Save As...", (_, _) => RunRestore(), isDefault: false);
        runRestBtn.HorizontalAlignment = HorizontalAlignment.Left;
        runRestBtn.Margin = new Thickness(0, 0, 0, 10);
        restSp.Children.Add(runRestBtn);

        _restoreStatus = new TextBlock { FontSize = 11.6, TextWrapping = TextWrapping.Wrap };
        _restoreStatus.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        restSp.Children.Add(_restoreStatus);
        tab2.Content = restSp;

        tabs.Items.Add(tab1);
        tabs.Items.Add(tab2);
        shell.Workspace.Children.Add(tabs);

        _statusText = new TextBlock { Text = "Nothing leaves this computer", FontSize = 11.4, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 420 };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var closeBtn = DialogChrome.SecondaryButton("Close", (_, _) => DialogResult = false, isCancel: true);
        _reviewBtn = DialogChrome.SecondaryButton("Check Every File...", (_, _) => OpenFullScreenReview());
        _reviewBtn.IsEnabled = false;
        _exportBtn = DialogChrome.PrimaryButton("Redact and Save ZIP...", async (_, _) => await RunExportAsync());
        _exportBtn.IsEnabled = false;
        shell.SetFooter([_statusText], [closeBtn, _reviewBtn, _exportBtn]);

        AllowDrop = true;
        Drop += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] dropped)
            {
                foreach (string p in dropped)
                    if (!_inputPaths.Contains(p, StringComparer.OrdinalIgnoreCase)) _inputPaths.Add(p);
                UpdateInputsSummary();
            }
        };
        Closed += (_, _) => { _isClosed = true; if (_shell.Background is null) { _dlgCts.Cancel(); _dlgCts.Dispose(); } };

        if (initialPaths is { Count: > 0 })
        {
            foreach (string p in initialPaths)
                if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)) && !_inputPaths.Contains(p, StringComparer.OrdinalIgnoreCase))
                    _inputPaths.Add(p);
            UpdateInputsSummary();
        }
    }

    private void AddFiles()
    {
        var dlg = new OpenFileDialog { Title = "Select ZIP Archives, PDFs, Word, Excel or Image Files", Multiselect = true, Filter = "Supported Files (*.zip;*.pdf;*.docx;*.xlsx;*.png;*.jpg;*.jpeg;*.txt;*.csv)|*.zip;*.pdf;*.docx;*.xlsx;*.png;*.jpg;*.jpeg;*.txt;*.csv|All Files (*.*)|*.*" };
        if (Outside.Choose(dlg, this) == true)
        {
            foreach (string f in dlg.FileNames)
                if (!_inputPaths.Contains(f, StringComparer.OrdinalIgnoreCase)) _inputPaths.Add(f);
            UpdateInputsSummary();
        }
    }

    private void AddFolder()
    {
        var fd = new OpenFolderDialog { Title = "Select Folder of Client Files to Redact" };
        if (Outside.Choose(fd, this) == true && !string.IsNullOrWhiteSpace(fd.FolderName) && !_inputPaths.Contains(fd.FolderName, StringComparer.OrdinalIgnoreCase))
        {
            _inputPaths.Add(fd.FolderName);
            UpdateInputsSummary();
        }
    }

    private void ClearSources()
    {
        _inputPaths.Clear(); _currentPlan = null; _matches.Clear();
        _reviewBtn.IsEnabled = false; _exportBtn.IsEnabled = false;
        UpdateInputsSummary();
    }

    private void UpdateInputsSummary()
    {
        _inputsSummary.Text = _inputPaths.Count == 0
            ? "PDF, Word, Excel, pictures, folders or ZIP files. You can also drop them here."
            : $"{Words.N(_inputPaths.Count, "source")} queued: {string.Join(", ", _inputPaths.Select(Path.GetFileName))}";
        CheckStillValid();
    }

    // Everything the search depends on. A result is only exported for exactly the files and kinds of data it was made for.
    private string SearchedFor() => string.Join('|', new[] { _chkPan, _chkAadhaar, _chkGstin, _chkTan, _chkDin, _chkMobile, _chkEmail, _chkIfsc, _chkBank, _chkNames, _chkQr, _chkAutoOcr }.Select(c => c.IsChecked == true ? '1' : '0'))
        + "\n" + _kwBox.Text.Trim() + "\n" + PdfOcrService.DefaultLanguageTag + "\n" + string.Join('\n', _inputPaths);
    private string? _searchedFor;
    private string _searchResult = "";

    private void CheckStillValid()
    {
        if (_currentPlan is null || _isScanning || _statusText is null) return;
        bool valid = _searchedFor == SearchedFor() && _currentPlan.Files.Count > 0;
        _reviewBtn.IsEnabled = _exportBtn.IsEnabled = valid;
        _statusText.Text = valid ? _searchResult : "Something was changed after the search. Press Find Private Data again.";
    }

    private void ToggleAllMatches()
    {
        bool anyUnchecked = _matches.Any(m => !m.Selected);
        foreach (BulkRedactionMatch m in _matches) m.Selected = anyUnchecked;
        _matchesList.Items.Refresh();
    }

    internal async Task RunScanAsync()
    {
        if (_isScanning) return;
        if (_inputPaths.Count == 0) { AddFiles(); if (_inputPaths.Count == 0) return; }

        List<string> keywords = (_kwBox.Text ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(s => s.Length >= 2).ToList();
        var opts = new PiiScanOptions(
            Pan: _chkPan.IsChecked == true, Aadhaar: _chkAadhaar.IsChecked == true, Gstin: _chkGstin.IsChecked == true,
            Mobile: _chkMobile.IsChecked == true, Email: _chkEmail.IsChecked == true, Ifsc: _chkIfsc.IsChecked == true,
            DinCin: _chkDin.IsChecked == true, CustomKeywords: keywords, Tan: _chkTan.IsChecked == true,
            BankPassport: _chkBank.IsChecked == true, AutoOcrScannedPages: _chkAutoOcr.IsChecked == true,
            ClientNamesAddresses: _chkNames.IsChecked == true, RedactQrCodes: _chkQr.IsChecked == true);

        string searchedFor = SearchedFor();
        string prevLang = PdfOcrService.DefaultLanguageTag;
        if (opts.AutoOcrScannedPages)
        {
            if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(this, prevLang, out string effLang)) return;
            PdfOcrService.DefaultLanguageTag = effLang;
        }

        _isScanning = true; _scanBtn.IsEnabled = false; _reviewBtn.IsEnabled = false; _exportBtn.IsEnabled = false;
        _matches.Clear();
        _statusText.Text = "Searching the files...";
        var prog = new Progress<string>(msg => { if (!_isClosed) _statusText.Text = msg; });

        try
        {
            _currentPlan = await _shell.RunInDialogAsync("Searching the files...", async (report, ct) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(_dlgCts.Token, ct);
                var p2 = new Progress<string>(msg => { if (!_isClosed) { _statusText.Text = msg; report(msg, null); } });
                return await MultiFormatRedactor.ScanInputsAsync(_inputPaths, opts, p2, linked.Token);
            }, "Inspecting PDF, Word, Excel & ZIP files...");
            if (_isClosed) return;
            foreach (BulkRedactionFileItem fi in _currentPlan.Files)
                foreach (BulkRedactionMatch m in fi.Matches) _matches.Add(m);
            _reviewBtn.IsEnabled = _currentPlan.Files.Count > 0;
            _exportBtn.IsEnabled = _currentPlan.Files.Count > 0;
            int warnCnt = _currentPlan.Files.Count(f => f.Warning is not null);
            _statusText.Text = $"Scanned {Words.N(_currentPlan.Files.Count, "file")}: {_matches.Count} match(es){(warnCnt > 0 ? $" · {Words.N(warnCnt, "warning")}" : "")}.";
            (_searchedFor, _searchResult) = (searchedFor, _statusText.Text);
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex) { if (!_isClosed) { _statusText.Text = $"Scan failed: {ex.Plain()}"; MessageBox.Show(this, ex.Plain(), "Bulk Scan Failed", MessageBoxButton.OK, MessageBoxImage.Error); } }
        finally
        {
            _isScanning = false;
            PdfOcrService.DefaultLanguageTag = prevLang;
            if (!_isClosed) _scanBtn.IsEnabled = true;
        }
    }

    private void OpenFullScreenReview()
    {
        if (_currentPlan is null || _currentPlan.Files.Count == 0) return;
        var mode = _rbReversible.IsChecked == true ? BulkRedactionMode.ReversiblePlaceholders : BulkRedactionMode.Permanent;
        var reviewWin = new BulkRedactReviewWindow(_currentPlan, mode, _chkScrubNames.IsChecked == true) { Owner = this };
        reviewWin.ShowDialog();

        _matches.Clear();
        foreach (BulkRedactionFileItem fi in _currentPlan.Files)
            foreach (BulkRedactionMatch m in fi.Matches) _matches.Add(m);
        int revCount = _currentPlan.Files.Count(f => f.Reviewed);
        int totalBoxes = _currentPlan.Files.Sum(f => f.ActiveRedactionCount);
        _statusText.Text = $"Reviewed {revCount}/{Words.N(_currentPlan.Files.Count, "file")} · {Words.N(totalBoxes, "active redaction")} ready to export.";
    }

    private async Task RunExportAsync()
    {
        if (_currentPlan is null) return;
        var sfd = new SaveFileDialog { Title = "Save Redacted Archive", FileName = "ClientFiles_Redacted.zip", Filter = "ZIP Archive (*.zip)|*.zip" };
        DialogPathMemory.ApplySaveDirectory(sfd);
        if (Outside.Choose(sfd, this) != true) return;
        var mode = _rbReversible.IsChecked == true ? BulkRedactionMode.ReversiblePlaceholders : BulkRedactionMode.Permanent;
        _exportBtn.IsEnabled = false;
        bool scrubNames = _chkScrubNames.IsChecked == true;
        if (await _shell.Track(WorkAsync()) && IsLoaded) DialogResult = true;
        if (!_isClosed) _exportBtn.IsEnabled = true;

        async Task<bool> WorkAsync()
        {
        try
        {
            BulkRedactionResult res = await _shell.RunInDialogAsync("Exporting Redacted Archive...", async (report, ct) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(_dlgCts.Token, ct);
                var p2 = new Progress<string>(msg => { if (!_isClosed) { _statusText.Text = msg; report(msg, null); } });
                return await MultiFormatRedactor.ApplyRedactionsToZipAsync(_currentPlan, mode, sfd.FileName, restoreMapPath: null, p2, linked.Token, scrubFilenames: scrubNames);
            }, "Applying permanent/reversible redactions...");
            string mapNote = res.RestoreMapPath is not null ? $"\n\nLocal Restore Map saved to:\n{res.RestoreMapPath}" : "";
            if (_shell.Background is { } job) job.Outcome = $"{res.RedactedFiles} of {Words.N(res.TotalFiles, "file")} redacted{(res.Warnings.Count > 0 ? ", with warnings" : "")}";
            ShowOutcome = owner => MessageBox.Show(owner, $"Saved archive to:\n{res.OutputZipPath}\n\nFiles redacted: {res.RedactedFiles} / {res.TotalFiles}\nItems redacted: {res.TotalRedactions}{mapNote}{res.Remarks}",
                res.Headline, MessageBoxButton.OK, res.Icon);
            return true;
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex) { AppLogger.Error("Redact", "Redacting many files failed", ex); MessageBox.Show(_isClosed ? Application.Current.MainWindow : this, $"Export failed: {ex.Plain()}", "Bulk Redactor", MessageBoxButton.OK, MessageBoxImage.Error); }
        return false;
        }
    }

    /// <summary>Tells what was redacted and what was left out. Set once the archive is there.</summary>
    internal Action<Window>? ShowOutcome { get; private set; }

    private void RunRestore()
    {
        if (!File.Exists(_mapPathBox.Text) || !File.Exists(_scrubbedFileBox.Text))
        {
            MessageBox.Show(this, "Choose the key file and the redacted file first.", "Restore Placeholders", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string ext = Path.GetExtension(_scrubbedFileBox.Text);
        var sfd = new SaveFileDialog { Title = "Save Restored File", FileName = Path.GetFileNameWithoutExtension(_scrubbedFileBox.Text) + "_Restored" + ext, Filter = $"Same format (*{ext})|*{ext}|All Files (*.*)|*.*" };
        DialogPathMemory.ApplySaveDirectory(sfd);
        if (Outside.Choose(sfd, this) != true) return;
        if (string.Equals(Path.GetFullPath(sfd.FileName), Path.GetFullPath(_mapPathBox.Text), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "Choose a different output file — cannot overwrite the _RestoreMap.json file itself.", "Restore Placeholders", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            int count = MultiFormatRedactor.RestorePlaceholders(_scrubbedFileBox.Text, _mapPathBox.Text, sfd.FileName);
            _restoreStatus.Text = $"Restored original client values in {Words.N(count, "file")} → {sfd.FileName}";
            MessageBox.Show(this, _restoreStatus.Text, "Restore Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show(this, $"Restore failed: {ex.Plain()}", "Restore Placeholders", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    internal static DataTemplate BuildBulkMatchCardTemplate(RoutedEventHandler? onCheckboxClick)
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetBinding(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding(nameof(BulkRedactionMatch.DisplayLine)));
        var c0 = new FrameworkElementFactory(typeof(ColumnDefinition)); c0.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c1 = new FrameworkElementFactory(typeof(ColumnDefinition)); c1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c2 = new FrameworkElementFactory(typeof(ColumnDefinition)); c2.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        grid.AppendChild(c0); grid.AppendChild(c1); grid.AppendChild(c2);

        var chk = new FrameworkElementFactory(typeof(CheckBox));
        chk.SetBinding(ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding(nameof(BulkRedactionMatch.Selected)) { Mode = System.Windows.Data.BindingMode.TwoWay });
        chk.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        chk.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 8, 0));
        chk.SetValue(Grid.ColumnProperty, 0);
        if (onCheckboxClick is not null) chk.AddHandler(ButtonBase.ClickEvent, onCheckboxClick);
        grid.AppendChild(chk);

        var catPill = new FrameworkElementFactory(typeof(Border));
        catPill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        catPill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        catPill.SetValue(Border.PaddingProperty, new Thickness(6, 1.5, 6, 1.5));
        catPill.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        catPill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        catPill.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBrush");
        catPill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBorderBrush");
        catPill.SetValue(Grid.ColumnProperty, 1);

        var catTxt = new FrameworkElementFactory(typeof(TextBlock));
        catTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BulkRedactionMatch.Category)));
        catTxt.SetValue(TextBlock.FontSizeProperty, 10.2);
        catTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        catTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazAccentTextBrush");
        catPill.AppendChild(catTxt);
        grid.AppendChild(catPill);

        var textStack = new FrameworkElementFactory(typeof(StackPanel));
        textStack.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        textStack.SetValue(Grid.ColumnProperty, 2);

        var valTxt = new FrameworkElementFactory(typeof(TextBlock));
        valTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BulkRedactionMatch.MatchedText)));
        valTxt.SetValue(TextBlock.FontSizeProperty, 11.8);
        valTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        valTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        textStack.AppendChild(valTxt);

        var locTxt = new FrameworkElementFactory(typeof(TextBlock));
        locTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(BulkRedactionMatch.FileAndLoc)));
        locTxt.SetValue(TextBlock.FontSizeProperty, 10.4);
        locTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        locTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        textStack.AppendChild(locTxt);

        grid.AppendChild(textStack);
        return new DataTemplate(typeof(BulkRedactionMatch)) { VisualTree = grid };
    }
}

// ===========================================================================
// 5. Full-Screen Visual Redaction Review & Live Editor (PDF + Image + Office)
// ===========================================================================
public sealed class BulkRedactReviewWindow : FluentWindow
{
    private readonly BulkRedactionPlan _plan;
    private readonly BulkRedactionMode _mode;
    private readonly bool _scrubFilenames;
    private int _currentIndex = -1;
    private bool _suppressDropdown;
    private readonly CancellationTokenSource _reviewCts = new();
    private bool _isClosed;

    private readonly ComboBox _fileDropdown;
    private readonly Button _prevBtn;
    private readonly Button _nextBtn;
    private readonly Button _saveNextBtn;
    private readonly Button _exportBtn;
    private readonly TextBlock _progressLabel;

    private readonly StackPanel _pdfControlsPanel;
    private readonly PdfViewControl _pdfView;
    private PdfEngine? _activePdfEngine;

    private readonly Grid _imageHost;
    private readonly Canvas _imageCanvas;
    private readonly Image _imageDisplay;
    private readonly ScrollViewer _imageScroll;
    private readonly TextBlock _imageHintText;
    private List<PdfRect> _activeImageRects = [];
    private int _selectedImageRectIndex = -1;
    private int _activeImgW, _activeImgH;
    private List<BitmapSource> _imagePages = [];
    private int _imagePage;
    private readonly StackPanel _imagePageBar;
    private readonly TextBlock _imagePageText;
    private bool _imgDragging;
    private Point _imgDragStart;
    private Rectangle? _imgRubberBand;

    private readonly Grid _officeHost;
    private readonly TextBox _officePreviewBox;
    private readonly ListBox _officeMatchList;
    private readonly TextBox _officeExtraTermBox;
    private readonly CheckBox _officeApplyAllChk;
    private readonly ObservableCollection<BulkRedactionMatch> _officeMatches = [];

    private readonly Border _binaryHost;
    private readonly TextBlock _binaryInfoText;

    public BulkRedactReviewWindow(BulkRedactionPlan plan, BulkRedactionMode mode, bool scrubFilenames = true)
    {
        _plan = plan;
        _mode = mode;
        _scrubFilenames = scrubFilenames;

        var shell = DialogChrome.CreateStudioShell(this, "Check Before Redacting", 1320, 800, resizable: true, minWidth: 960, minHeight: 600, subtitleChip: $"{Words.N(plan.Files.Count, "File")}", iconKey: "redact");
        WindowState = WindowState.Maximized;

        var mainGrid = new Grid { Margin = new Thickness(12, 10, 12, 10) };
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top Switcher & PDF Quick Controls Bar
        var topBorder = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 0, 0, 10) };
        topBorder.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
        topBorder.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        var topDock = new DockPanel { LastChildFill = true };

        _pdfControlsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        var zoomOutBtn = DialogChrome.SmallButton("−", (_, _) => _pdfView?.SetZoom(_pdfView.Zoom / 1.15)); zoomOutBtn.Margin = new Thickness(0, 0, 3, 0); zoomOutBtn.ToolTip = "Zoom Out";
        var fitWBtn = DialogChrome.SmallButton("Fit Width", (_, _) => _pdfView?.FitWidth()); fitWBtn.Margin = new Thickness(0, 0, 3, 0);
        var zoomInBtn = DialogChrome.SmallButton("+", (_, _) => _pdfView?.SetZoom(_pdfView.Zoom * 1.15)); zoomInBtn.Margin = new Thickness(0, 0, 6, 0); zoomInBtn.ToolTip = "Zoom In";
        var drawBoxBtn = DialogChrome.SmallButton("+ Draw Box", (_, _) => _pdfView?.SetToolMode(PdfToolMode.Redact)); drawBoxBtn.Margin = new Thickness(0, 0, 6, 0); drawBoxBtn.ToolTip = "Drag anywhere on the PDF to add a manual redaction box";
        var pdfTermBox = new TextBox { Width = 140, Height = 26, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0), ToolTip = "Type a missed word/name and click Box Text" };
        var boxTermBtn = DialogChrome.SmallButton("Box Text", async (_, _) => await BoxTermOnActivePdfAsync(pdfTermBox)).OnlyWhen(() => pdfTermBox.Text.Trim().Length > 1);
        pdfTermBox.KeyDown += (_, ke) => { if (ke.Key == Key.Enter) { ke.Handled = true; AsyncSafe.FireAndForget(() => BoxTermOnActivePdfAsync(pdfTermBox), "Redact", "Box term on active PDF"); } };
        _pdfControlsPanel.Children.Add(zoomOutBtn); _pdfControlsPanel.Children.Add(fitWBtn); _pdfControlsPanel.Children.Add(zoomInBtn);
        _pdfControlsPanel.Children.Add(drawBoxBtn); _pdfControlsPanel.Children.Add(pdfTermBox); _pdfControlsPanel.Children.Add(boxTermBtn);
        DockPanel.SetDock(_pdfControlsPanel, Dock.Right);

        var switcherDock = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        _prevBtn = DialogChrome.SmallButton("◀ Prev", (_, _) => SelectFile(_currentIndex - 1)); _prevBtn.Margin = new Thickness(0, 0, 6, 0);
        _nextBtn = DialogChrome.SmallButton("Next ▶", (_, _) => SelectFile(_currentIndex + 1)); _nextBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(_prevBtn, Dock.Left);
        DockPanel.SetDock(_nextBtn, Dock.Right);
        _fileDropdown = new ComboBox { MinWidth = 300, Height = 28, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        _fileDropdown.SelectionChanged += (_, _) =>
        {
            if (!_suppressDropdown && _fileDropdown.SelectedIndex >= 0 && _fileDropdown.SelectedIndex != _currentIndex)
                SelectFile(_fileDropdown.SelectedIndex);
        };
        switcherDock.Children.Add(_prevBtn); switcherDock.Children.Add(_nextBtn); switcherDock.Children.Add(_fileDropdown);

        topDock.Children.Add(_pdfControlsPanel);
        topDock.Children.Add(switcherDock);
        topBorder.Child = topDock;
        Grid.SetRow(topBorder, 0);
        mainGrid.Children.Add(topBorder);

        // Main Viewport Stack
        var stageHost = new Grid();

        // 1. Embedded Native PdfViewControl
        _pdfView = new PdfViewControl { Visibility = Visibility.Collapsed };
        _pdfView.ForReview();
        _pdfView.ReviewRedactionsCommitted += regions =>
        {
            if (_currentIndex >= 0 && _currentIndex < _plan.Files.Count)
            {
                BulkRedactionFileItem cur = _plan.Files[_currentIndex];
                cur.EditedPdfRegions = [.. regions];
                cur.Reviewed = true;
                RefreshDropdownLabels();
            }
        };
        stageHost.Children.Add(_pdfView);

        // 2. Interactive Image Redaction Canvas
        _imageHost = new Grid { Visibility = Visibility.Collapsed };
        _imageHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _imageHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var imgBar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var imgClearBtn = DialogChrome.SmallButton("Clear All Boxes", (_, _) => { _activeImageRects.Clear(); RedrawImageBoxes(); }).OnlyWhen(() => _activeImageRects.Count > 0);
        var imgUndoBtn = DialogChrome.SmallButton("Undo Last Box", (_, _) => { if (_activeImageRects.Count > 0) { _activeImageRects.RemoveAt(_activeImageRects.Count - 1); RedrawImageBoxes(); } }).OnlyWhen(() => _activeImageRects.Count > 0);
        imgUndoBtn.Margin = new Thickness(0, 0, 6, 0);
        DockPanel.SetDock(imgClearBtn, Dock.Right);
        DockPanel.SetDock(imgUndoBtn, Dock.Right);
        _imageHintText = new TextBlock { Text = "Drag anywhere on the image to draw a redaction box · Right-click any box to remove it", VerticalAlignment = VerticalAlignment.Center, FontSize = 11.6 };
        _imageHintText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        // A scan as one picture file with several pages
        _imagePageText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 11.6, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 0, 8, 0) };
        _imagePageText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        _imagePageBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 0) };
        _imagePageBar.Children.Add(DialogChrome.SmallButton("◀ Page", (_, _) => ShowImagePage(_imagePage - 1)).OnlyWhen(() => _imagePage > 0));
        _imagePageBar.Children.Add(_imagePageText);
        _imagePageBar.Children.Add(DialogChrome.SmallButton("Page ▶", (_, _) => ShowImagePage(_imagePage + 1)).OnlyWhen(() => _imagePage < _imagePages.Count - 1));
        DockPanel.SetDock(_imagePageBar, Dock.Left);
        imgBar.Children.Add(imgClearBtn); imgBar.Children.Add(imgUndoBtn); imgBar.Children.Add(_imagePageBar); imgBar.Children.Add(_imageHintText);
        Grid.SetRow(imgBar, 0);
        _imageHost.Children.Add(imgBar);

        var imgScroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _imageCanvas = new Canvas { Cursor = Cursors.Cross, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _imageDisplay = new Image { Stretch = Stretch.Fill };
        _imageCanvas.Children.Add(_imageDisplay);
        _imageCanvas.MouseLeftButtonDown += ImageCanvas_MouseDown;
        _imageCanvas.MouseMove += ImageCanvas_MouseMove;
        _imageCanvas.MouseLeftButtonUp += ImageCanvas_MouseUp;
        imgScroll.Content = _imageCanvas;
        _imageScroll = imgScroll;
        imgScroll.SizeChanged += (_, _) => FitImage();
        Grid.SetRow(imgScroll, 1);
        _imageHost.Children.Add(imgScroll);
        stageHost.Children.Add(_imageHost);

        // 3. Word / Excel / Text Live Redacted Preview + Side Match Editor
        _officeHost = new Grid { Visibility = Visibility.Collapsed };
        _officeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.2, GridUnitType.Star) });
        _officeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        _officeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        var leftOffice = new DockPanel();
        var prevTitle = DialogChrome.Eyebrow("How the file will look", 0, 6);
        DockPanel.SetDock(prevTitle, Dock.Top);
        _officePreviewBox = new TextBox { IsReadOnly = true, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12, 10, 12, 10) };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) _officePreviewBox.FontFamily = mf;
        leftOffice.Children.Add(prevTitle); leftOffice.Children.Add(_officePreviewBox);
        Grid.SetColumn(leftOffice, 0);
        _officeHost.Children.Add(leftOffice);

        var rightOffice = new Grid();
        rightOffice.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightOffice.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightOffice.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var rTitle = DialogChrome.Eyebrow("Found in this file", 0, 6);
        Grid.SetRow(rTitle, 0); rightOffice.Children.Add(rTitle);

        _officeMatchList = new ListBox { ItemsSource = _officeMatches, Margin = new Thickness(0, 0, 0, 10), Tag = "Nothing found in this file" };
        _officeMatchList.ItemTemplate = MultiFormatRedactDialog.BuildBulkMatchCardTemplate((_, _) => RefreshCurrentOfficePreview());
        Grid.SetRow(_officeMatchList, 1); rightOffice.Children.Add(_officeMatchList);

        var addBoxPanel = new StackPanel();
        addBoxPanel.Children.Add(DialogChrome.FieldLabel("Something missed? Add it here:"));
        var addRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var addTermBtn = DialogChrome.SmallButton("+ Redact", (_, _) => AddCustomTermFromOfficePanel()).OnlyWhen(() => _officeExtraTermBox?.Text.Trim().Length > 1);
        addTermBtn.Margin = new Thickness(6, 0, 0, 0);
        _officeExtraTermBox = new TextBox { Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
        _officeExtraTermBox.KeyDown += (_, ke) => { if (ke.Key == Key.Enter) { ke.Handled = true; AddCustomTermFromOfficePanel(); } };
        DockPanel.SetDock(addTermBtn, Dock.Right);
        addRow.Children.Add(addTermBtn); addRow.Children.Add(_officeExtraTermBox);
        addBoxPanel.Children.Add(addRow);
        _officeApplyAllChk = new CheckBox { Content = "Also in all other Word, Excel and text files", IsChecked = true, FontSize = 11.3 };
        addBoxPanel.Children.Add(_officeApplyAllChk);
        Grid.SetRow(addBoxPanel, 2); rightOffice.Children.Add(addBoxPanel);

        Grid.SetColumn(rightOffice, 2);
        _officeHost.Children.Add(rightOffice);
        stageHost.Children.Add(_officeHost);

        // 4. Copy-through binary info card
        _binaryHost = new Border { Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(10), Padding = new Thickness(28), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _binaryHost.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
        _binaryInfoText = new TextBlock { FontSize = 13.5, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 480 };
        _binaryInfoText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        _binaryHost.Child = _binaryInfoText;
        stageHost.Children.Add(_binaryHost);

        Grid.SetRow(stageHost, 1);
        mainGrid.Children.Add(stageHost);
        shell.Workspace.Children.Add(mainGrid);

        // Footer Bar
        _progressLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 11.6 };
        _progressLabel.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var doneBtn = DialogChrome.SecondaryButton("Done", (_, _) => { SaveCurrentFileEdits(); DialogResult = true; });
        _saveNextBtn = DialogChrome.SecondaryButton("Save & Next ▶", (_, _) => SaveAndAdvance());
        _exportBtn = DialogChrome.PrimaryButton("Save ZIP...", async (_, _) => await ExportFinalZipAsync());
        shell.SetFooter([_progressLabel], [doneBtn, _saveNextBtn, _exportBtn]);

        PreviewKeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Escape)
            {
                if (_pdfView.Visibility == Visibility.Visible && _pdfView.HandleEscape()) { ke.Handled = true; return; }
                if (_imageHost.Visibility == Visibility.Visible && _selectedImageRectIndex >= 0) { _selectedImageRectIndex = -1; RedrawImageBoxes(); ke.Handled = true; }
                return;
            }
            if (_imageHost.Visibility == Visibility.Visible && ke.Key is Key.Delete or Key.Back && Keyboard.FocusedElement is not TextBoxBase && _selectedImageRectIndex >= 0 && _selectedImageRectIndex < _activeImageRects.Count)
            {
                ke.Handled = true;
                _activeImageRects.RemoveAt(_selectedImageRectIndex);
                _selectedImageRectIndex = -1;
                RedrawImageBoxes();
            }
        };

        Closed += (_, _) =>
        {
            _isClosed = true; _reviewCts.Cancel(); _reviewCts.Dispose();
            SaveCurrentFileEdits();
            _pdfView.LoadDocument(null);
            _activePdfEngine?.Dispose();
            _activePdfEngine = null;
        };

        Loaded += (_, _) =>
        {
            RefreshDropdownLabels();
            if (_plan.Files.Count > 0) SelectFile(0);
        };
    }

    private void RefreshDropdownLabels()
    {
        _suppressDropdown = true;
        int keep = _currentIndex;
        _fileDropdown.Items.Clear();
        for (int i = 0; i < _plan.Files.Count; i++)
        {
            BulkRedactionFileItem f = _plan.Files[i];
            string mark = f.Reviewed ? "✓ " : "○ ";
            _fileDropdown.Items.Add($"{mark}[{i + 1}/{_plan.Files.Count}]  {f.RelativePath}  ({f.FileKind} · {f.ActiveRedactionCount} redaction{(f.ActiveRedactionCount == 1 ? "" : "s")})");
        }
        if (keep >= 0 && keep < _fileDropdown.Items.Count) _fileDropdown.SelectedIndex = keep;
        _suppressDropdown = false;

        int rev = _plan.Files.Count(f => f.Reviewed);
        _progressLabel.Text = $"Reviewed: {rev}/{Words.N(_plan.Files.Count, "file")} · {Words.N(_plan.Files.Sum(f => f.ActiveRedactionCount), "active redaction")}";
        _prevBtn.IsEnabled = _currentIndex > 0;
        _nextBtn.IsEnabled = _currentIndex >= 0 && _currentIndex < _plan.Files.Count - 1;
        _saveNextBtn.Content = (_currentIndex >= _plan.Files.Count - 1 && _imagePage >= _imagePages.Count - 1) ? "Save & Mark Done ✓" : "Save & Next ▶";
    }

    private void SaveCurrentFileEdits()
    {
        if (_currentIndex < 0 || _currentIndex >= _plan.Files.Count) return;
        BulkRedactionFileItem item = _plan.Files[_currentIndex];
        if (item.FileKind == "PDF" && _activePdfEngine is not null) { item.EditedPdfRegions = _pdfView.GetPendingRedactionsSnapshot(); item.Reviewed = true; }
        else if (item.FileKind == "Image")
        {
            // A picture that could not be shown was not checked, and neither was one with a page that nobody has seen
            if (_imagePages.Count == 0) return;
            item.EditedImageRegions[_imagePage] = [.. _activeImageRects];
            item.Reviewed = item.EditedImageRegions.Count == _imagePages.Count;
        }
        else item.Reviewed = true;
    }

    private void SaveAndAdvance()
    {
        SaveCurrentFileEdits();
        RefreshDropdownLabels();
        if (_imageHost.Visibility == Visibility.Visible && _imagePage < _imagePages.Count - 1) ShowImagePage(_imagePage + 1);
        else if (_currentIndex < _plan.Files.Count - 1) SelectFile(_currentIndex + 1);
    }

    private void ShowImagePage(int page)
    {
        if (page < 0 || page >= _imagePages.Count) return;
        if (page != _imagePage) SaveCurrentFileEdits();
        _imagePage = page;
        BitmapSource bmp = _imagePages[page];
        _activeImgW = bmp.PixelWidth; _activeImgH = bmp.PixelHeight;
        // One point of the picture is one unit, whatever resolution the file names: the boxes are counted in its points
        _imageDisplay.Source = bmp; _imageDisplay.Width = _activeImgW; _imageDisplay.Height = _activeImgH;
        _imageCanvas.Width = _activeImgW; _imageCanvas.Height = _activeImgH;
        _activeImageRects = _plan.Files[_currentIndex].GetEffectiveImageRegions(page);
        _selectedImageRectIndex = -1;
        _imagePageBar.Visibility = _imagePages.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _imagePageText.Text = $"{page + 1} of {_imagePages.Count}";
        FitImage();
        RedrawImageBoxes();
        RefreshDropdownLabels();
    }

    /// <summary>A large scan is made as wide as the window; a small picture keeps its size.</summary>
    private void FitImage()
    {
        if (_activeImgW <= 0 || _imageScroll.ActualWidth < 60) return;
        double fit = Math.Min(1, (_imageScroll.ActualWidth - 24) / _activeImgW);
        _imageCanvas.LayoutTransform = new ScaleTransform(fit, fit);
    }

    private void SelectFile(int index)
    {
        if (index < 0 || index >= _plan.Files.Count) return;
        if (_currentIndex >= 0 && _currentIndex != index) SaveCurrentFileEdits();
        _currentIndex = index;
        BulkRedactionFileItem item = _plan.Files[index];
        Title = $"Review [{index + 1}/{_plan.Files.Count}] {item.RelativePath} — KoraKagaz";

        _pdfView.Visibility = Visibility.Collapsed;
        _pdfControlsPanel.Visibility = Visibility.Collapsed;
        _imageHost.Visibility = Visibility.Collapsed;
        _officeHost.Visibility = Visibility.Collapsed;
        _binaryHost.Visibility = Visibility.Collapsed;

        _pdfView.LoadDocument(null);
        _activePdfEngine?.Dispose();
        _activePdfEngine = null;
        _imagePages = [];

        try
        {
            if (item.FileKind == "PDF")
            {
                _activePdfEngine = PdfEngine.OpenBytes(item.SourceBytes, item.RelativePath, Path.GetFileName(item.RelativePath));
                _pdfView.Visibility = Visibility.Visible;
                _pdfControlsPanel.Visibility = Visibility.Visible;
                _pdfView.LoadDocument(_activePdfEngine);
                List<RedactionRegion> regions = item.GetEffectivePdfRegions();
                if (regions.Count > 0) _pdfView.StagePendingRedactions(regions);
                else _pdfView.SetToolMode(PdfToolMode.Redact);
            }
            else if (item.FileKind == "Image")
            {
                List<BitmapSource> frames = MultiFormatRedactor.LoadOrientedFramesFromBytes(item.SourceBytes);
                _imagePages = frames.Count > 0 ? frames : [MultiFormatRedactor.LoadBitmapFromBytes(item.SourceBytes)];
                _imagePage = 0;
                ShowImagePage(0);
                _imageHost.Visibility = Visibility.Visible;
            }
            else if (item.FileKind is "Word" or "Excel" or "Text")
            {
                _officeMatches.Clear();
                foreach (BulkRedactionMatch m in item.Matches) _officeMatches.Add(m);
                _officeHost.Visibility = Visibility.Visible;
                RefreshCurrentOfficePreview();
            }
            else
            {
                _binaryInfoText.Text = $"{item.RelativePath}\n\nThis kind of file ({item.SourceBytes.Length / 1024.0:0.0} KB) cannot be searched, so it is not put into the redacted archive.";
                _binaryHost.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            _binaryInfoText.Text = $"Could not preview '{item.RelativePath}':\n{ex.Plain()}";
            _binaryHost.Visibility = Visibility.Visible;
        }
        RefreshDropdownLabels();
    }

    private void RefreshCurrentOfficePreview()
    {
        if (_currentIndex < 0 || _currentIndex >= _plan.Files.Count) return;
        _officePreviewBox.Text = MultiFormatRedactor.BuildOfficeLivePreviewText(_plan.Files[_currentIndex], _mode);
        RefreshDropdownLabels();
    }

    private void AddCustomTermFromOfficePanel()
    {
        string term = _officeExtraTermBox.Text.Trim();
        if (term.Length < 2 || _currentIndex < 0 || _currentIndex >= _plan.Files.Count) return;
        IEnumerable<BulkRedactionFileItem> targets = _officeApplyAllChk.IsChecked == true
            ? _plan.Files.Where(f => f.FileKind is "Word" or "Excel" or "Text")
            : [_plan.Files[_currentIndex]];
        foreach (BulkRedactionFileItem f in targets)
            if (!f.CustomExtraTerms.Contains(term, StringComparer.OrdinalIgnoreCase)) f.CustomExtraTerms.Add(term);

        BulkRedactionFileItem cur = _plan.Files[_currentIndex];
        if (!cur.Matches.Any(m => m.MatchedText.Equals(term, StringComparison.OrdinalIgnoreCase)))
        {
            var added = new BulkRedactionMatch { RelativePath = cur.RelativePath, FileKind = cur.FileKind, LocationLabel = "Manual", Category = "Custom", MatchedText = term };
            cur.Matches.Add(added); _officeMatches.Add(added);
        }
        _officeExtraTermBox.Text = string.Empty;
        RefreshCurrentOfficePreview();
    }

    private void RedrawImageBoxes()
    {
        for (int i = _imageCanvas.Children.Count - 1; i >= 1; i--) _imageCanvas.Children.RemoveAt(i);
        for (int i = 0; i < _activeImageRects.Count; i++)
        {
            PdfRect r = _activeImageRects[i];
            double x = Math.Clamp(r.Left, 0, _activeImgW);
            double y = Math.Clamp(_activeImgH - r.Top, 0, _activeImgH);
            double w = Math.Max(4, Math.Min(_activeImgW - x, r.Right - r.Left));
            double h = Math.Max(4, Math.Min(_activeImgH - y, r.Top - r.Bottom));
            int idx = i; bool isSel = idx == _selectedImageRectIndex;
            var box = new Border
            {
                Width = w, Height = h, Background = new SolidColorBrush(Color.FromArgb(195, 15, 15, 15)),
                BorderBrush = new SolidColorBrush(isSel ? Color.FromRgb(250, 204, 21) : Color.FromRgb(224, 79, 91)),
                BorderThickness = new Thickness(isSel ? 2.4 : 1.6), Cursor = Cursors.Hand,
                ToolTip = "Click to select (press Del to remove) or right-click to delete"
            };
            box.MouseLeftButtonDown += (_, le) => { le.Handled = true; _selectedImageRectIndex = idx; RedrawImageBoxes(); };
            box.MouseRightButtonUp += (_, re) => { re.Handled = true; if (idx >= 0 && idx < _activeImageRects.Count) { _activeImageRects.RemoveAt(idx); _selectedImageRectIndex = -1; RedrawImageBoxes(); } };
            Canvas.SetLeft(box, x); Canvas.SetTop(box, y);
            _imageCanvas.Children.Add(box);
        }
        _imageHintText.Text = $"{_activeImageRects.Count} {(_activeImageRects.Count == 1 ? "box" : "boxes")} · Drag to draw a new box · Click + Del or right-click any box to remove";
    }

    private void ImageCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _imgDragging = true; _imgDragStart = e.At(_imageCanvas);
        _imgRubberBand = new Rectangle { Stroke = new SolidColorBrush(Color.FromRgb(224, 79, 91)), StrokeThickness = 1.6, Fill = new SolidColorBrush(Color.FromArgb(90, 224, 79, 91)), IsHitTestVisible = false };
        Canvas.SetLeft(_imgRubberBand, _imgDragStart.X); Canvas.SetTop(_imgRubberBand, _imgDragStart.Y);
        _imageCanvas.Children.Add(_imgRubberBand);
        _imageCanvas.CaptureMouse();
    }

    private void ImageCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_imgDragging || _imgRubberBand is null) return;
        Point cur = e.At(_imageCanvas);
        double x = Math.Max(0, Math.Min(_imgDragStart.X, cur.X));
        double y = Math.Max(0, Math.Min(_imgDragStart.Y, cur.Y));
        Canvas.SetLeft(_imgRubberBand, x); Canvas.SetTop(_imgRubberBand, y);
        _imgRubberBand.Width = Math.Max(1, Math.Min(_activeImgW - x, Math.Abs(cur.X - _imgDragStart.X)));
        _imgRubberBand.Height = Math.Max(1, Math.Min(_activeImgH - y, Math.Abs(cur.Y - _imgDragStart.Y)));
    }

    private void ImageCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_imgDragging) return;
        _imgDragging = false;
        if (_imageCanvas.IsMouseCaptured) _imageCanvas.ReleaseMouseCapture();
        if (_imgRubberBand is not null)
        {
            double x = Canvas.GetLeft(_imgRubberBand), y = Canvas.GetTop(_imgRubberBand), w = _imgRubberBand.Width, h = _imgRubberBand.Height;
            _imageCanvas.Children.Remove(_imgRubberBand); _imgRubberBand = null;
            if (w >= 6 && h >= 6) { _activeImageRects.Add(new PdfRect(x, _activeImgH - y, x + w, _activeImgH - (y + h))); RedrawImageBoxes(); }
        }
    }

    private async Task BoxTermOnActivePdfAsync(TextBox termBox)
    {
        string term = termBox.Text.Trim();
        if (term.Length < 2 || _activePdfEngine is null || _currentIndex < 0 || _currentIndex >= _plan.Files.Count) return;
        try
        {
            List<PiiCandidate> hits = await PdfRedaction.FindTermsInPdfAsync(_activePdfEngine, [("Custom", term)], autoOcrScannedPages: false, ct: _reviewCts.Token);
            if (_isClosed) return;
            var regs = hits.SelectMany(h => h.Rects.Select(r => new RedactionRegion(h.PageIndex, r, "Custom"))).ToList();
            if (regs.Count == 0) { MessageBox.Show(this, $"No text occurrences of \"{term}\" found. Use '+ Draw Box' for scanned areas.", "Box Text", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            _pdfView.StagePendingRedactions(regs);
            _plan.Files[_currentIndex].EditedPdfRegions = _pdfView.GetPendingRedactionsSnapshot();
            termBox.Text = string.Empty;
            RefreshDropdownLabels();
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex) { if (!_isClosed) MessageBox.Show(this, ex.Plain(), "Box Text", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async Task ExportFinalZipAsync()
    {
        SaveCurrentFileEdits();
        var sfd = new SaveFileDialog { Title = "Save Redacted ZIP", Filter = "ZIP Archive (*.zip)|*.zip", FileName = "ClientFiles_Redacted.zip" };
        DialogPathMemory.ApplySaveDirectory(sfd);
        if (Outside.Choose(sfd, this) != true) return;
        string? mapPath = _mode == BulkRedactionMode.ReversiblePlaceholders ? Path.ChangeExtension(sfd.FileName, ".restore_key.json") : null;
        _exportBtn.IsEnabled = false;
        try
        {
            var prog = new Progress<string>(m => { if (!_isClosed) _progressLabel.Text = m; });
            BulkRedactionResult res = await MultiFormatRedactor.ApplyRedactionsToZipAsync(_plan, _mode, sfd.FileName, mapPath, prog, _reviewCts.Token, _scrubFilenames);
            if (_isClosed) return;
            MessageBox.Show(this, $"Exported {res.RedactedFiles}/{Words.N(res.TotalFiles, "file")} ({res.TotalRedactions} redactions) to:\n{res.OutputZipPath}{res.Remarks}", res.Headline, MessageBoxButton.OK, res.Icon);
            DialogResult = true;
        }
        catch (OperationCanceledException) { /* Cancelled or superseded: nothing to report */ }
        catch (Exception ex) { if (!_isClosed) MessageBox.Show(this, ex.Plain(), "Export Failed", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { if (!_isClosed) _exportBtn.IsEnabled = true; }
    }
}
