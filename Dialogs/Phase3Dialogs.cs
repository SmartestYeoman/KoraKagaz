using System.Globalization;
using System.Windows.Interop;
using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using Path = System.IO.Path;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using PasswordBox = System.Windows.Controls.PasswordBox;
using RadioButton = System.Windows.Controls.RadioButton;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

// ===========================================================================
// 1. Auto-Detect PII & Keyword Permanent Redaction Dialog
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
    public string AuditText { get; set; } = "Audit: Ready";
}

public sealed class RedactPiiDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly CheckBox _chkPan, _chkAadhaar, _chkGstin, _chkTan, _chkMobile, _chkEmail, _chkIfsc, _chkDin, _chkBank, _chkNames, _chkQr, _chkAutoOcr;
    private readonly TextBox _keywordsBox;
    private readonly ListBox _matchesList;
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
    private readonly CancellationTokenSource _scanCts = new();
    private bool _isClosed;
    private bool _isScanning;

    public bool StageOnPageRequested { get; private set; }
    public List<RedactionRegion> SelectedRedactions { get; } = [];
    public List<string> SelectedTerms { get; } = [];
    public List<int> FailedOcrPages { get; } = [];

    private readonly ComboBox _ocrLangCombo;
    private readonly List<(string Tag, string DisplayName)> _ocrLangChoices;

    public RedactPiiDialog(PdfEngine engine, RedactPiiSessionState? initialSession = null)
    {
        _engine = engine;
        Grid body = DialogChrome.CreateShell(this, "Permanent PII & Keyword Redaction", 900, 650, resizable: true);
        Closed += (_, _) => { _isClosed = true; _scanCts.Cancel(); _scanCts.Dispose(); };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Card 1: Detection Rules, Profiles & OCR Language
        var rulesStack = new StackPanel();
        var checksWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _chkPan = MakeCheck("PAN", true);
        _chkAadhaar = MakeCheck("Aadhaar (Verhoeff)", true);
        _chkGstin = MakeCheck("GSTIN", true);
        _chkTan = MakeCheck("TAN", true);
        _chkDin = MakeCheck("DIN / UDIN / CIN", true);
        _chkMobile = MakeCheck("Mobile / Phone", true);
        _chkEmail = MakeCheck("Email", true);
        _chkIfsc = MakeCheck("IFSC", false);
        _chkBank = MakeCheck("Bank A/C, UPI & IDs", true);
        _chkNames = MakeCheck("Client Names & Addresses", true);
        _chkQr = MakeCheck("QR Codes", true);
        _chkAutoOcr = MakeCheck("Auto-OCR scanned pages", true);
        foreach (CheckBox cb in new[] { _chkPan, _chkAadhaar, _chkGstin, _chkTan, _chkDin, _chkMobile, _chkEmail, _chkIfsc, _chkBank, _chkNames, _chkQr, _chkAutoOcr })
            checksWrap.Children.Add(cb);
        rulesStack.Children.Add(checksWrap);

        _keywordsBox = new TextBox { Margin = new Thickness(0, 0, 0, 6) };
        var profRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var profLbl = new TextBlock { Text = "Saved Profile:", VerticalAlignment = VerticalAlignment.Center, FontSize = 11.8, Opacity = 0.80, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(profLbl, Dock.Left);
        var profCombo = new ComboBox { FontSize = 11.8, ItemsSource = RedactionProfileStore.LoadAll(), Margin = new Thickness(0, 0, 6, 0) };
        if (profCombo.Items.Count > 0) profCombo.SelectedIndex = 0;
        var saveProfBtn = new Button { Content = "Save Profile", Padding = new Thickness(8, 3, 8, 3), FontSize = 11.2, Margin = new Thickness(0, 0, 4, 0) };
        var delProfBtn = new Button { Content = "Del", Padding = new Thickness(7, 3, 7, 3), FontSize = 11.2 };
        DockPanel.SetDock(delProfBtn, Dock.Right);
        DockPanel.SetDock(saveProfBtn, Dock.Right);
        profRow.Children.Add(profLbl);
        profRow.Children.Add(delProfBtn);
        profRow.Children.Add(saveProfBtn);
        profRow.Children.Add(profCombo);

        profCombo.SelectionChanged += (_, _) =>
        {
            if (profCombo.SelectedItem is not RedactionProfile rp) return;
            _chkPan.IsChecked = rp.Pan; _chkAadhaar.IsChecked = rp.Aadhaar; _chkGstin.IsChecked = rp.Gstin;
            _chkTan.IsChecked = rp.Tan; _chkDin.IsChecked = rp.DinUdinCin; _chkMobile.IsChecked = rp.Mobile;
            _chkEmail.IsChecked = rp.Email; _chkIfsc.IsChecked = rp.Ifsc; _chkBank.IsChecked = rp.BankAndUpi;
            _chkNames.IsChecked = rp.ClientNamesAddresses; _chkQr.IsChecked = rp.QrCodes; _chkAutoOcr.IsChecked = rp.AutoOcr;
            if (!rp.IsBuiltIn) _keywordsBox.Text = rp.CustomKeywordsCsv;
        };
        saveProfBtn.Click += (_, _) =>
        {
            string name = $"Profile {DateTime.Now:ddMMM_HHmm}";
            var dlgName = new NoteInputDialog { Owner = this, Title = "Save Redaction Profile Name" };
            if (dlgName.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlgName.NoteText))
                name = dlgName.NoteText.Trim().Split('\n')[0];
            else return;
            try
            {
                RedactionProfileStore.SaveUserProfile(new RedactionProfile(
                    name, _chkPan.IsChecked == true, _chkAadhaar.IsChecked == true, _chkGstin.IsChecked == true,
                    _chkTan.IsChecked == true, _chkDin.IsChecked == true, _chkMobile.IsChecked == true,
                    _chkEmail.IsChecked == true, _chkIfsc.IsChecked == true, _chkBank.IsChecked == true,
                    _chkNames.IsChecked == true, _chkQr.IsChecked == true, _chkAutoOcr.IsChecked == true,
                    true, _keywordsBox.Text.Trim()));
                profCombo.ItemsSource = RedactionProfileStore.LoadAll();
                profCombo.SelectedIndex = profCombo.Items.Count - 1;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Save Profile", MessageBoxButton.OK, MessageBoxImage.Warning); }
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
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "Delete Profile", MessageBoxButton.OK, MessageBoxImage.Warning); }
            }
        };
        rulesStack.Children.Add(profRow);
        rulesStack.Children.Add(DialogChrome.SectionLabel("Custom words / client names to redact (comma-separated, optional):"));
        rulesStack.Children.Add(_keywordsBox);

        var ocrLangRow = new StackPanel { Orientation = Orientation.Horizontal };
        ocrLangRow.Children.Add(new TextBlock { Text = "OCR Language (Scans):", VerticalAlignment = VerticalAlignment.Center, FontSize = 11.8, Opacity = 0.80, Margin = new Thickness(0, 0, 8, 0) });
        _ocrLangChoices = PdfOcrService.GetAllAvailableMultilingualPacks();
        _ocrLangCombo = new ComboBox { Width = 310, FontSize = 11.8 };
        string wantLang = initialSession?.OcrLanguageTag ?? PdfOcrService.DefaultLanguageTag;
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
        ocrLangRow.Children.Add(_ocrLangCombo);
        rulesStack.Children.Add(ocrLangRow);

        Border rulesCard = DialogChrome.SectionCard("1. PII Detection Rules & Saved Profile", null, rulesStack, padding: new Thickness(12, 9, 12, 10));
        Grid.SetRow(rulesCard, 0);
        body.Children.Add(rulesCard);

        var scanRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _scanBtn = new Button { Content = "Scan PDF for Matches", Padding = new Thickness(14, 6, 14, 6), FontWeight = FontWeights.SemiBold };
        _scanBtn.Click += async (_, _) => await RunScanAsync();
        DockPanel.SetDock(_scanBtn, Dock.Left);

        var toggleAllBtn = new Button { Content = "Select / Deselect All", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(8, 0, 0, 0) };
        toggleAllBtn.Click += (_, _) => ToggleAllCandidates();
        DockPanel.SetDock(toggleAllBtn, Dock.Left);

        int warmOcrPages = DocumentOcrIndexService.GetCachedOcrPageCount(engine.ContentHash, PdfOcrService.DefaultLanguageTag);
        _summaryText = new TextBlock
        {
            Text = warmOcrPages > 0
                ? $"Ready ({warmOcrPages} scanned pg pre-indexed for instant scan) — click 'Scan PDF for Matches'."
                : "Click 'Scan PDF for Matches' to preview detections before burning.",
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Opacity = 0.78,
            FontSize = 12,
            Margin = new Thickness(12, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        scanRow.Children.Add(_scanBtn);
        scanRow.Children.Add(toggleAllBtn);
        scanRow.Children.Add(_summaryText);
        Grid.SetRow(scanRow, 1);
        body.Children.Add(scanRow);

        var contentSplit = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        contentSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.18, GridUnitType.Star), MinWidth = 310 });
        contentSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        contentSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.82, GridUnitType.Star), MinWidth = 240 });

        _matchesList = new ListBox
        {
            ItemsSource = _candidates,
            Tag = "Click 'Scan PDF for Matches' above to detect PAN, Aadhaar, DIN, GSTIN & client names"
        };
        _matchesList.ItemTemplate = BuildCandidateTemplate();
        _matchesList.SelectionChanged += (_, _) => RefreshPiiPagePreview(_matchesList.SelectedItem as PiiCandidate);
        _matchesList.AddHandler(CheckBox.ClickEvent, new RoutedEventHandler((_, _) => RefreshPiiPagePreview(_matchesList.SelectedItem as PiiCandidate)));
        Grid.SetColumn(_matchesList, 0);
        contentSplit.Children.Add(_matchesList);

        var previewCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8)
        };
        previewCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        previewCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        var prevDock = new DockPanel();
        _previewCaption = new TextBlock
        {
            Text = "Live Match Preview — click any match to inspect on page",
            FontSize = 11.4,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.84,
            Margin = new Thickness(0, 0, 0, 6),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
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
            Background = new SolidColorBrush(Color.FromRgb(235, 237, 242)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4),
            ClipToBounds = true,
            Child = imgOverlayGrid
        };
        _previewPageImg.SizeChanged += (_, _) => RedrawPiiPreviewBoxes(_matchesList.SelectedItem as PiiCandidate);
        prevDock.Children.Add(stageBorder);
        previewCard.Child = prevDock;
        Grid.SetColumn(previewCard, 2);
        contentSplit.Children.Add(previewCard);

        Grid.SetRow(contentSplit, 2);
        body.Children.Add(contentSplit);
        Loaded += (_, _) =>
        {
            DocumentOcrIndexService.SchedulePreIndex(_engine, focusPageIndex: 0, forcePriority: true);
            RefreshPiiPagePreview(null);
        };

        _auditText = new TextBlock
        {
            Text = "Audit: Ready",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 260
        };
        _auditText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(12, 6, 12, 6) };
        _burnBtn = new Button { Content = "Burn Directly", IsEnabled = false, Padding = new Thickness(12, 6, 12, 6) };
        _burnBtn.Click += (_, _) => ConfirmBurn(stageOnPage: false);
        _stageBtn = new Button { Content = "Stage on Page (Live Preview)", IsDefault = true, IsEnabled = false, Padding = new Thickness(14, 6, 14, 6), FontWeight = FontWeights.SemiBold };
        _stageBtn.Click += (_, _) => ConfirmBurn(stageOnPage: true);

        Border actionBar = DialogChrome.CreateActionBar([_auditText], [cancelBtn, _burnBtn, _stageBtn]);
        Grid.SetRow(actionBar, 3);
        body.Children.Add(actionBar);

        if (initialSession is not null &&
            string.Equals(initialSession.DocumentHash, _engine.ContentHash, StringComparison.Ordinal))
        {
            _chkPan.IsChecked = initialSession.Pan;
            _chkAadhaar.IsChecked = initialSession.Aadhaar;
            _chkGstin.IsChecked = initialSession.Gstin;
            _chkTan.IsChecked = initialSession.Tan;
            _chkDin.IsChecked = initialSession.DinCin;
            _chkMobile.IsChecked = initialSession.Mobile;
            _chkEmail.IsChecked = initialSession.Email;
            _chkIfsc.IsChecked = initialSession.Ifsc;
            _chkBank.IsChecked = initialSession.Bank;
            _chkNames.IsChecked = initialSession.Names;
            _chkQr.IsChecked = initialSession.Qr;
            _chkAutoOcr.IsChecked = initialSession.AutoOcr;
            _keywordsBox.Text = initialSession.CustomKeywordsCsv;
            FailedOcrPages.Clear();
            FailedOcrPages.AddRange(initialSession.FailedOcrPages);
            _candidates.Clear();
            foreach (PiiCandidate c in initialSession.Candidates)
                _candidates.Add(c);
            if (!string.IsNullOrWhiteSpace(initialSession.SummaryText))
                _summaryText.Text = initialSession.SummaryText;
            if (!string.IsNullOrWhiteSpace(initialSession.AuditText))
                _auditText.Text = initialSession.AuditText;
            _burnBtn.IsEnabled = _candidates.Count > 0;
            _stageBtn.IsEnabled = _candidates.Count > 0;
            if (_candidates.Count > 0)
            {
                _matchesList.SelectedIndex = 0;
                RefreshPiiPagePreview(_candidates[0]);
            }
        }
    }

    public RedactPiiSessionState CaptureSessionState()
    {
        string lang = (_ocrLangCombo.SelectedIndex >= 0 && _ocrLangCombo.SelectedIndex < _ocrLangChoices.Count)
            ? _ocrLangChoices[_ocrLangCombo.SelectedIndex].Tag
            : PdfOcrService.DefaultLanguageTag;
        var st = new RedactPiiSessionState
        {
            DocumentHash = _engine.ContentHash,
            Pan = _chkPan.IsChecked == true,
            Aadhaar = _chkAadhaar.IsChecked == true,
            Gstin = _chkGstin.IsChecked == true,
            Tan = _chkTan.IsChecked == true,
            DinCin = _chkDin.IsChecked == true,
            Mobile = _chkMobile.IsChecked == true,
            Email = _chkEmail.IsChecked == true,
            Ifsc = _chkIfsc.IsChecked == true,
            Bank = _chkBank.IsChecked == true,
            Names = _chkNames.IsChecked == true,
            Qr = _chkQr.IsChecked == true,
            AutoOcr = _chkAutoOcr.IsChecked == true,
            CustomKeywordsCsv = _keywordsBox.Text,
            OcrLanguageTag = lang,
            SummaryText = _summaryText.Text,
            AuditText = _auditText.Text
        };
        st.Candidates.AddRange(_candidates);
        st.FailedOcrPages.AddRange(FailedOcrPages);
        return st;
    }

    private static CheckBox MakeCheck(string text, bool isChecked)
        => new() { Content = text, IsChecked = isChecked, Margin = new Thickness(0, 0, 14, 6) };

    private static DataTemplate BuildCandidateTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetBinding(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding(nameof(PiiCandidate.DisplayLine)));

        var c0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c0.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        var c2 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c2.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        var c3 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c3.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        grid.AppendChild(c0);
        grid.AppendChild(c1);
        grid.AppendChild(c2);
        grid.AppendChild(c3);

        var chk = new FrameworkElementFactory(typeof(CheckBox));
        chk.SetBinding(CheckBox.IsCheckedProperty, new System.Windows.Data.Binding(nameof(PiiCandidate.Selected)));
        chk.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        chk.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 8, 0));
        chk.SetValue(Grid.ColumnProperty, 0);
        grid.AppendChild(chk);

        var catPill = new FrameworkElementFactory(typeof(Border));
        catPill.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        catPill.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        catPill.SetValue(Border.PaddingProperty, new Thickness(6, 1.5, 6, 1.5));
        catPill.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        catPill.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        catPill.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        catPill.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        catPill.SetValue(Grid.ColumnProperty, 1);

        var catTxt = new FrameworkElementFactory(typeof(TextBlock));
        catTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(PiiCandidate.Category)));
        catTxt.SetValue(TextBlock.FontSizeProperty, 10.6);
        catTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        catTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazBetaFgBrush");
        catPill.AppendChild(catTxt);
        grid.AppendChild(catPill);

        var valTxt = new FrameworkElementFactory(typeof(TextBlock));
        valTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(PiiCandidate.MatchedText)));
        valTxt.SetValue(TextBlock.FontSizeProperty, 12.2);
        valTxt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        valTxt.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        valTxt.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
        valTxt.SetValue(Grid.ColumnProperty, 2);
        grid.AppendChild(valTxt);

        var pgTxt = new FrameworkElementFactory(typeof(TextBlock));
        pgTxt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(PiiCandidate.PageBadge)));
        pgTxt.SetValue(TextBlock.FontSizeProperty, 11.0);
        pgTxt.SetValue(TextBlock.FontWeightProperty, FontWeights.Medium);
        pgTxt.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        pgTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        pgTxt.SetValue(Grid.ColumnProperty, 3);
        grid.AppendChild(pgTxt);

        return new DataTemplate { VisualTree = grid };
    }

    internal async Task RunScanAsync()
    {
        if (_isScanning || _isClosed) return;
        _isScanning = true;
        _scanBtn.IsEnabled = false;
        string prevOcrLang = PdfOcrService.DefaultLanguageTag;
        try
        {
            var keywords = _keywordsBox.Text
                .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length >= 2)
                .ToList();

            var opts = new PiiScanOptions(
                Pan: _chkPan.IsChecked == true,
                Aadhaar: _chkAadhaar.IsChecked == true,
                Gstin: _chkGstin.IsChecked == true,
                Mobile: _chkMobile.IsChecked == true,
                Email: _chkEmail.IsChecked == true,
                Ifsc: _chkIfsc.IsChecked == true,
                DinCin: _chkDin.IsChecked == true,
                CustomKeywords: keywords,
                Tan: _chkTan.IsChecked == true,
                BankPassport: _chkBank.IsChecked == true,
                AutoOcrScannedPages: _chkAutoOcr.IsChecked == true,
                ClientNamesAddresses: _chkNames.IsChecked == true,
                RedactQrCodes: _chkQr.IsChecked == true);

            if (opts.AutoOcrScannedPages)
            {
                if (!PdfOcrService.EnsureHindiOcrReadyOrPrompt(this, prevOcrLang, out string effectiveLang))
                    return;
                PdfOcrService.DefaultLanguageTag = effectiveLang;
            }

            var uncheckedKeys = new HashSet<string>(
                _candidates.Where(c => !c.Selected).Select(c => $"{c.PageIndex}|{c.Category}|{c.MatchedText}"),
                StringComparer.OrdinalIgnoreCase);

            _summaryText.Text = "Scanning pages...";
            _candidates.Clear();

            var prog = new Progress<string>(msg => { if (!_isClosed) _summaryText.Text = msg; });
            List<PiiCandidate> found;
            int ocrdPages;
            FailedOcrPages.Clear();
            (found, ocrdPages) = await PdfRedaction.ScanForPiiAsync(_engine, opts, prog, _scanCts.Token, failedOcrPages: FailedOcrPages);
            if (_isClosed) return;

            foreach (PiiCandidate c in found)
            {
                if (uncheckedKeys.Contains($"{c.PageIndex}|{c.Category}|{c.MatchedText}"))
                    c.Selected = false;
                _candidates.Add(c);
            }

            string ocrSuffix = ocrdPages > 0 ? $" ({ocrdPages} scanned pg OCR'd)" : "";
            string failSuffix = FailedOcrPages.Count > 0
                ? $" ⚠ OCR FAILED on page(s) {string.Join(", ", FailedOcrPages)} — UNSCANNED!"
                : "";
            _summaryText.Text = found.Count == 0
                ? (FailedOcrPages.Count > 0
                    ? $"WARNING: OCR failed on page(s) {string.Join(", ", FailedOcrPages)} — document is NOT verified clean!"
                    : "No matches found (try enabling Auto-OCR or draw manual boxes).")
                : $"Found {found.Count} match(es) across {found.Select(x => x.PageIndex).Distinct().Count()} page(s){ocrSuffix}.{failSuffix}";
            RedactionAuditReport audit = await Task.Run(() => PdfRedaction.RunHeuristicAudit(_engine, found), _scanCts.Token);
            if (_isClosed) return;
            _auditText.Text = audit.Summary;
            _burnBtn.IsEnabled = found.Count > 0;
            _stageBtn.IsEnabled = found.Count > 0;
            if (found.Count > 0)
            {
                _matchesList.SelectedIndex = 0;
                RefreshPiiPagePreview(found[0]);
            }
            else
            {
                RefreshPiiPagePreview(null);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Error("Redact", "PII scan failed", ex);
            if (!_isClosed)
            {
                _summaryText.Text = $"Scan failed: {ex.Message}";
                MessageBox.Show(this, $"PII scan failed: {ex.Message}", "Permanent Redaction", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            PdfOcrService.DefaultLanguageTag = prevOcrLang;
            _isScanning = false;
            if (!_isClosed) _scanBtn.IsEnabled = true;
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
                double scale = Math.Min(360.0 / Math.Max(1.0, sz.WidthPt), 440.0 / Math.Max(1.0, sz.HeightPt));
                int pxW = Math.Clamp((int)Math.Round(sz.WidthPt * scale * 1.5), 140, 720);
                int pxH = Math.Clamp((int)Math.Round(sz.HeightPt * scale * 1.5), 140, 900);
                _previewPageImg.Source = _engine.RenderPage(pageIdx, pxW, pxH, rotationSteps: 0, dpi: 110, forPrint: false, lcdText: false);
            }
            catch (Exception ex) { AppLogger.Warn("Redact", "PII preview render fallback", ex.Message); }
        }
        int onPage = _candidates.Count(c => c.PageIndex == pageIdx && c.Selected);
        _previewCaption.Text = focused is not null
            ? $"Page {pageIdx + 1} / {_engine.PageCount} • {onPage} selected box(es) • Focused: {focused.Category}"
            : $"Page {pageIdx + 1} / {_engine.PageCount} • {onPage} selected redaction(s)";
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
                    Fill = new SolidColorBrush(isFocused ? Color.FromArgb(135, 220, 38, 56) : Color.FromArgb(80, 220, 38, 56)),
                    Stroke = new SolidColorBrush(isFocused ? Color.FromRgb(255, 210, 48) : Color.FromRgb(220, 38, 56)),
                    StrokeThickness = isFocused ? 1.8 : 1.0
                };
                Canvas.SetLeft(box, x);
                Canvas.SetTop(box, y);
                _previewOverlay.Children.Add(box);
            }
        }
    }

    private void ToggleAllCandidates()
    {
        if (_candidates.Count == 0) return;
        bool target = _candidates.Any(c => !c.Selected);
        foreach (PiiCandidate c in _candidates) c.Selected = target;
        _matchesList.Items.Refresh();
        RedrawPiiPreviewBoxes(_matchesList.SelectedItem as PiiCandidate);
    }

    private void ConfirmBurn(bool stageOnPage)
    {
        if (FailedOcrPages.Count > 0)
        {
            MessageBoxResult accept = MessageBox.Show(
                this,
                $"WARNING: Offline OCR failed on scanned page(s) {string.Join(", ", FailedOcrPages)}.\n\nThose pages could NOT be scanned for PII and may still contain sensitive client data.\n\nDo you explicitly accept proceeding without automated PII detection on those page(s)?",
                "Unscanned Pages Warning",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (accept != MessageBoxResult.Yes)
                return;
        }

        StageOnPageRequested = stageOnPage;
        SelectedRedactions.Clear();
        SelectedTerms.Clear();
        foreach (PiiCandidate c in _candidates)
        {
            if (!c.Selected) continue;
            if (c.Category != "QR Code" && !string.IsNullOrWhiteSpace(c.MatchedText))
                SelectedTerms.Add(c.MatchedText);
            foreach (PdfRect r in c.Rects)
                SelectedRedactions.Add(new RedactionRegion(c.PageIndex, r, c.Category));
        }

        if (SelectedRedactions.Count == 0)
        {
            MessageBox.Show(this, "Select at least one match to redact.", "Permanent Redaction", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }
}

// ===========================================================================
// 2. Digital Signature (DSC / USB Token / PFX) Signing Dialog
// ===========================================================================
public sealed class SignPdfDialog : FluentWindow
{
    private readonly PdfEngine _engine;
    private readonly int _totalPages;
    private readonly int _currentPage;
    private List<SignerCertItem> _storeCerts;
    private X509Certificate2? _loadedPfxCert;
    private readonly X509Certificate2? _retainedInitialCert;
    private readonly PdfRect? _retainedVisibleRect;
    private readonly int _retainedPageIndex = -1;
    private bool _posComboChangedByUser;

    private readonly RadioButton _rbStore;
    private readonly RadioButton _rbPfx;
    private readonly StackPanel _storePanel;
    private readonly StackPanel _pfxPanel;
    private readonly ComboBox _certCombo;
    private readonly TextBlock _certInfoText;
    private readonly Button _inspectCertBtn;
    private readonly TextBox _pfxPathBox;
    private readonly PasswordBox _pfxPwdBox;

    private readonly CheckBox _chkVisible;
    private readonly StackPanel _placementGroup;
    private readonly TextBox _pageBox;
    private readonly ComboBox _posCombo;
    private readonly ComboBox? _emptySigFieldCombo;
    private readonly List<UnsignedSigFieldInfo> _unsignedFields;
    private readonly TextBox _reasonBox;
    private readonly TextBox _locationBox;

    private readonly List<(Button Btn, string PresetValue, bool IsCustom)> _reasonChips = [];
    private readonly List<(Button Btn, int PageNum)> _pageChips = [];
    private bool _customReasonActive;
    private bool _suppressReasonTextEvent;

    private readonly CheckBox _chkShowDate;
    private readonly CheckBox _chkShowIssuer;
    private readonly CheckBox _chkLockAfterSigning;
    private readonly CheckBox _chkLtvTimestamp;
    private readonly Border _previewHost;
    private readonly Button _placeBtn;

    public SignatureOptions? ResultOptions { get; private set; }
    public bool PlaceOnPageRequested { get; private set; }

    public SignPdfDialog(PdfEngine engine, int currentPage, SignatureOptions? initialOptions = null, UnsignedSigFieldInfo? preselectedUnsignedField = null)
    {
        _engine = engine;
        _retainedInitialCert = initialOptions?.Certificate;
        _retainedVisibleRect = initialOptions?.VisibleRect;
        _retainedPageIndex = initialOptions is not null ? Math.Clamp(initialOptions.PageIndex, 0, Math.Max(0, engine.PageCount - 1)) : -1;
        Closed += (_, _) => DisposeUnselectedCertificates(DialogResult == true ? ResultOptions?.Certificate : null);
        _totalPages = engine.PageCount;
        int preferredPage = preselectedUnsignedField is not null
            ? preselectedUnsignedField.PageIndex + 1
            : (initialOptions is not null ? initialOptions.PageIndex + 1 : currentPage);
        _currentPage = Math.Clamp(preferredPage, 1, Math.Max(1, _totalPages));
        _storeCerts = PdfSignatureService.ListWindowsSigningCertificates();
        _unsignedFields = PdfSignatureService.ListUnsignedSignatureFields(engine.RawBytes, engine.OpenedPassword);

        Grid body = DialogChrome.CreateShell(this, "Sign PDF — Digital Signature Studio (DSC)", 860, 620, resizable: true);
        MinWidth = 700;
        MinHeight = 520;
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var mainCols = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        mainCols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.08, GridUnitType.Star), MinWidth = 340 });
        mainCols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        mainCols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.92, GridUnitType.Star), MinWidth = 300 });

        // ==================== LEFT COLUMN: Certificate, Optional Reason & Placement ====================
        var leftScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var leftStack = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };

        if (preselectedUnsignedField is not null)
        {
            string slotDesc = string.Equals(preselectedUnsignedField.DisplayLabel, preselectedUnsignedField.FieldName, StringComparison.OrdinalIgnoreCase)
                ? preselectedUnsignedField.FieldName
                : $"{preselectedUnsignedField.DisplayLabel} ({preselectedUnsignedField.FieldName})";
            leftStack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Background = new SolidColorBrush(Color.FromArgb(30, 220, 38, 56)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(220, 38, 56)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = $"Signing embedded DSC slot: {slotDesc} — Page {preselectedUnsignedField.PageIndex + 1}. Choose the matching certificate below and click 'Sign & Save PDF...'.",
                    FontSize = 11.4,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }

        if (engine.SignatureCount > 0 && PdfSignatureService.HasStrictNoChangesLock(engine.RawBytes))
        {
            leftStack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Background = new SolidColorBrush(Color.FromArgb(32, 245, 158, 11)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(217, 119, 6)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = "Notice: This PDF has a locked certifying signature (/DocMDP P=1 — No Changes Permitted). Co-signing will invalidate the author's lock.",
                    FontSize = 11.2,
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }
        if (engine.IsEncrypted)
        {
            leftStack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Background = new SolidColorBrush(Color.FromArgb(26, 59, 130, 246)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(59, 130, 246)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = engine.SignatureCount > 0
                        ? "Notice: Password-encrypted PDFs that already contain signatures cannot be co-signed without altering encryption."
                        : "Notice: This PDF is password-encrypted. Saving a digitally signed copy removes the password wrapper on the new signed file.",
                    FontSize = 11.2,
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }

        // Card 1: Signing Certificate
        var certCardBody = new StackPanel();
        var srcRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        _rbStore = new RadioButton { Content = $"USB Token / Store ({_storeCerts.Count})", IsChecked = _storeCerts.Count > 0, Margin = new Thickness(0, 0, 14, 2), FontSize = 12.0 };
        _rbPfx = new RadioButton { Content = "PFX / P12 File", IsChecked = _storeCerts.Count == 0, Margin = new Thickness(0, 0, 4, 2), FontSize = 12.0 };
        srcRow.Children.Add(_rbStore);
        srcRow.Children.Add(_rbPfx);
        certCardBody.Children.Add(srcRow);

        // Windows Store / USB Token panel — Grid prevents long cert names from pushing the column wider
        _storePanel = new StackPanel();
        var storeRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        storeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        storeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        storeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _certCombo = new ComboBox { ItemsSource = _storeCerts, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (_storeCerts.Count > 0) _certCombo.SelectedIndex = 0;
        _certCombo.SelectionChanged += (_, _) => UpdateCertInfoAndPreview();
        Grid.SetColumn(_certCombo, 0);

        var refreshBtn = new Button
        {
            Content = "Refresh",
            Padding = new Thickness(9, 5, 9, 5),
            FontSize = 11.8,
            ToolTip = "Re-scan Windows Certificate Store for newly plugged-in USB DSC tokens"
        };
        refreshBtn.Click += (_, _) => RefreshStoreCertificates();
        Grid.SetColumn(refreshBtn, 2);

        storeRow.Children.Add(_certCombo);
        storeRow.Children.Add(refreshBtn);
        _storePanel.Children.Add(storeRow);

        var certCard = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 6, 9, 6)
        };
        certCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        certCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        var certCardDock = new DockPanel();
        _inspectCertBtn = new Button
        {
            Content = "Properties...",
            Padding = new Thickness(8, 3, 8, 3),
            FontSize = 11.2,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Inspect certificate in native Windows Certificate Viewer"
        };
        _inspectCertBtn.Click += (_, _) => InspectSelectedCertificate();
        DockPanel.SetDock(_inspectCertBtn, Dock.Right);
        _certInfoText = new TextBlock { FontSize = 11.3, Opacity = 0.84, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        certCardDock.Children.Add(_inspectCertBtn);
        certCardDock.Children.Add(_certInfoText);
        certCard.Child = certCardDock;
        _storePanel.Children.Add(certCard);
        certCardBody.Children.Add(_storePanel);

        // PFX / P12 panel
        _pfxPanel = new StackPanel();
        var pfxRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        _pfxPathBox = new TextBox { FontSize = 12 };
        _pfxPathBox.TextChanged += (_, _) => { DisposeLoadedPfx(); UpdateCertInfoAndPreview(); };
        var browseBtn = new Button { Content = "Browse...", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0), FontSize = 12 };
        browseBtn.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Filter = "PKCS#12 Certificate (*.pfx;*.p12)|*.pfx;*.p12" };
            if (dlg.ShowDialog(this) == true)
            {
                _pfxPathBox.Text = dlg.FileName;
                _rbPfx.IsChecked = true;
                DisposeLoadedPfx();
                UpdateCertInfoAndPreview();
            }
        };
        DockPanel.SetDock(browseBtn, Dock.Right);
        pfxRow.Children.Add(browseBtn);
        pfxRow.Children.Add(_pfxPathBox);
        _pfxPanel.Children.Add(pfxRow);

        var pfxPwdRow = new DockPanel();
        var pwdLbl = new TextBlock { Text = "PFX Password:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), FontSize = 12 };
        DockPanel.SetDock(pwdLbl, Dock.Left);
        _pfxPwdBox = new PasswordBox { FontSize = 12 };
        _pfxPwdBox.PasswordChanged += (_, _) => DisposeLoadedPfx();
        pfxPwdRow.Children.Add(pwdLbl);
        pfxPwdRow.Children.Add(_pfxPwdBox);
        _pfxPanel.Children.Add(pfxPwdRow);
        certCardBody.Children.Add(_pfxPanel);
        leftStack.Children.Add(DialogChrome.SectionCard("1. Signing Certificate (USB Token / PFX)", null, certCardBody, padding: new Thickness(12, 9, 12, 10)));

        // Card 2: Signing Reason (Optional) & Location
        var reasonCardBody = new StackPanel();
        _reasonBox = new TextBox { Text = string.Empty, FontSize = 12 };

        var chipRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        foreach (var (lbl, val, isCustom) in new[]
        {
            ("None", "", false),
            ("Approved", "Verified and Approved", false),
            ("Attested", "Attested True Copy", false),
            ("Reviewed", "Reviewed & Verified", false),
            ("Tax Filing", "Signed for Statutory Filing", false),
            ("Custom", "", true)
        })
        {
            string presetVal = val;
            bool customFlag = isCustom;
            var chip = new Button { Content = lbl, Padding = new Thickness(8, 3, 8, 3), FontSize = 11.2, Margin = new Thickness(0, 0, 5, 4) };
            chip.Click += (_, _) =>
            {
                if (customFlag)
                {
                    _customReasonActive = true;
                    UpdateReasonChipHighlights();
                    _reasonBox.Focus();
                    _reasonBox.SelectAll();
                }
                else
                {
                    _customReasonActive = false;
                    _suppressReasonTextEvent = true;
                    _reasonBox.Text = presetVal;
                    _suppressReasonTextEvent = false;
                    UpdateReasonChipHighlights();
                    RefreshStampPreview();
                }
            };
            _reasonChips.Add((chip, presetVal, customFlag));
            chipRow.Children.Add(chip);
        }
        reasonCardBody.Children.Add(chipRow);

        var rlGrid = new Grid();
        rlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        rlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        rlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        var rStack = new StackPanel();
        rStack.Children.Add(new TextBlock { Text = "Reason (optional):", FontSize = 11.5, Opacity = 0.78, Margin = new Thickness(0, 0, 0, 3) });
        _reasonBox.TextChanged += (_, _) =>
        {
            if (!_suppressReasonTextEvent)
            {
                string cur = _reasonBox.Text.Trim();
                bool matchesPreset = _reasonChips.Any(c => !c.IsCustom && string.Equals(c.PresetValue, cur, StringComparison.OrdinalIgnoreCase));
                _customReasonActive = !string.IsNullOrEmpty(cur) && !matchesPreset;
                UpdateReasonChipHighlights();
            }
            RefreshStampPreview();
        };
        rStack.Children.Add(_reasonBox);
        Grid.SetColumn(rStack, 0);

        var lStack = new StackPanel();
        lStack.Children.Add(new TextBlock { Text = "Location (optional):", FontSize = 11.5, Opacity = 0.78, Margin = new Thickness(0, 0, 0, 3) });
        _locationBox = new TextBox { FontSize = 12 };
        _locationBox.TextChanged += (_, _) => RefreshStampPreview();
        lStack.Children.Add(_locationBox);
        Grid.SetColumn(lStack, 2);

        rlGrid.Children.Add(rStack);
        rlGrid.Children.Add(lStack);
        reasonCardBody.Children.Add(rlGrid);
        leftStack.Children.Add(DialogChrome.SectionCard("2. Signing Reason & Location", null, reasonCardBody, padding: new Thickness(12, 9, 12, 10)));

        // Card 3: Placement & Target Page
        var placeCardBody = new StackPanel();
        _chkVisible = new CheckBox { Content = "Place visible signature stamp on page", IsChecked = true, FontSize = 12.0, Margin = new Thickness(0, 0, 0, 6) };
        placeCardBody.Children.Add(_chkVisible);

        _placementGroup = new StackPanel();
        _pageBox = new TextBox { Text = _currentPage.ToString(), Width = 50, FontSize = 12, Margin = new Thickness(0, 0, 6, 0) };
        var pageRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        pageRow.Children.Add(new TextBlock { Text = $"Page (1-{_totalPages}):", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 6, 0) });
        pageRow.Children.Add(_pageBox);
        foreach (var (lbl, targetPg) in new[] { ("Current", _currentPage), ("Last", _totalPages), ("Page 1", 1) })
        {
            int pNum = targetPg;
            var pb = new Button { Content = lbl, Padding = new Thickness(8, 3, 8, 3), FontSize = 11.2, Margin = new Thickness(0, 0, 4, 2) };
            pb.Click += (_, _) => { _pageBox.Text = pNum.ToString(); UpdatePageChipHighlights(); };
            _pageChips.Add((pb, pNum));
            pageRow.Children.Add(pb);
        }
        _pageBox.TextChanged += (_, _) => UpdatePageChipHighlights();
        _placementGroup.Children.Add(pageRow);

        var posRow = new DockPanel();
        var posLbl = new TextBlock { Text = "Quick Position:", VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(posLbl, Dock.Left);
        _posCombo = new ComboBox { FontSize = 12 };
        _posCombo.Items.Add("Bottom Right (Standard)");
        _posCombo.Items.Add("Bottom Left");
        _posCombo.Items.Add("Top Right");
        _posCombo.Items.Add("Top Left");
        _posCombo.SelectedIndex = 0;
        _posCombo.SelectionChanged += (_, _) => _posComboChangedByUser = true;
        posRow.Children.Add(posLbl);
        posRow.Children.Add(_posCombo);
        _placementGroup.Children.Add(posRow);

        if (_unsignedFields.Count > 0)
        {
            var ufRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            var ufLbl = new TextBlock { Text = "Sign Into Box:", VerticalAlignment = VerticalAlignment.Center, FontSize = 11.8, Margin = new Thickness(0, 0, 8, 0) };
            DockPanel.SetDock(ufLbl, Dock.Left);
            _emptySigFieldCombo = new ComboBox { FontSize = 11.8 };
            _emptySigFieldCombo.Items.Add("Create New Signature Box");
            foreach (UnsignedSigFieldInfo uf in _unsignedFields)
            {
                string label = string.Equals(uf.DisplayLabel, uf.FieldName, StringComparison.OrdinalIgnoreCase)
                    ? $"{uf.FieldName} (Page {uf.PageIndex + 1})"
                    : $"{uf.DisplayLabel} [{uf.FieldName}] (Page {uf.PageIndex + 1})";
                _emptySigFieldCombo.Items.Add(label);
            }
            int preIdx = preselectedUnsignedField is not null
                ? _unsignedFields.FindIndex(f => f.PageIndex == preselectedUnsignedField.PageIndex &&
                    string.Equals(f.FieldName, preselectedUnsignedField.FieldName, StringComparison.OrdinalIgnoreCase))
                : 0;
            _emptySigFieldCombo.SelectedIndex = preIdx >= 0 ? preIdx + 1 : 1;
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
            int initSlotIdx = Math.Clamp(_emptySigFieldCombo.SelectedIndex - 1, 0, _unsignedFields.Count - 1);
            _pageBox.Text = (_unsignedFields[initSlotIdx].PageIndex + 1).ToString();
            ufRow.Children.Add(ufLbl);
            ufRow.Children.Add(_emptySigFieldCombo);
            _placementGroup.Children.Add(ufRow);
        }
        placeCardBody.Children.Add(_placementGroup);
        leftStack.Children.Add(DialogChrome.SectionCard("3. Placement & Target Page", null, placeCardBody, padding: new Thickness(12, 9, 12, 10), margin: new Thickness(0)));

        leftScroll.Content = leftStack;
        Grid.SetColumn(leftScroll, 0);
        mainCols.Children.Add(leftScroll);

        // ==================== RIGHT COLUMN: Standard Stamp Preview & Security Cards ====================
        var rightScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var rightStack = new StackPanel { Margin = new Thickness(0, 0, 2, 0) };

        var prevBody = new StackPanel();
        var paperStage = new Border
        {
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 20, 14, 20),
            MinHeight = 142,
            Margin = new Thickness(0, 0, 0, 8)
        };
        _previewHost = new Border { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        paperStage.Child = _previewHost;
        prevBody.Children.Add(paperStage);

        var isoHint = new TextBlock
        {
            Text = "ISO 32000-2 standard vector signature — displays consistently across Acrobat, Edge & print.",
            FontSize = 11.1,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 0, 2, 8)
        };
        isoHint.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        prevBody.Children.Add(isoHint);

        var togglesWrap = new WrapPanel();
        _chkShowDate = new CheckBox { Content = "Show Date & Time", IsChecked = true, FontSize = 11.8, Margin = new Thickness(0, 0, 14, 2) };
        _chkShowIssuer = new CheckBox { Content = "Show Issuer", IsChecked = true, FontSize = 11.8, Margin = new Thickness(0, 0, 8, 2), ToolTip = "Include the certificate issuer name on the visible signature stamp" };
        _chkShowDate.Click += (_, _) => RefreshStampPreview();
        _chkShowIssuer.Click += (_, _) => RefreshStampPreview();
        togglesWrap.Children.Add(_chkShowDate);
        togglesWrap.Children.Add(_chkShowIssuer);
        prevBody.Children.Add(togglesWrap);
        rightStack.Children.Add(DialogChrome.SectionCard("4. Signature Appearance Preview", null, prevBody, padding: new Thickness(12, 9, 12, 10)));

        var secBody = new StackPanel();
        _chkLockAfterSigning = new CheckBox
        {
            Content = new TextBlock { Text = "Lock document after signing (no further edits or co-signatures)", TextWrapping = TextWrapping.Wrap, FontSize = 11.5 },
            IsChecked = false,
            Margin = new Thickness(0, 0, 0, 6),
            ToolTip = "Embeds an ISO 32000-2 DocMDP / FieldMDP lock. Leave unchecked if another person needs to co-sign later."
        };
        secBody.Children.Add(_chkLockAfterSigning);

        bool allowOnlineLtv = !PdfSignatureService.StrictOfflineRevocation;
        _chkLtvTimestamp = new CheckBox
        {
            Content = new TextBlock { Text = "Add RFC 3161 timestamp & LTV validation (Long-Term Valid)", TextWrapping = TextWrapping.Wrap, FontSize = 11.5 },
            IsChecked = allowOnlineLtv,
            IsEnabled = allowOnlineLtv,
            ToolTip = allowOnlineLtv
                ? "Requests a signed RFC 3161 timestamp (sends only a 32-byte hash, never your PDF) and embeds revocation proofs (CRL/OCSP) into /DSS for long-term offline verification. Falls back cleanly if offline."
                : "Disabled while Strict Offline Mode is enabled in Settings."
        };
        secBody.Children.Add(_chkLtvTimestamp);
        rightStack.Children.Add(DialogChrome.SectionCard("5. Document Lock & Long-Term Trust", null, secBody, padding: new Thickness(12, 9, 12, 10), margin: new Thickness(0)));

        rightScroll.Content = rightStack;
        Grid.SetColumn(rightScroll, 2);
        mainCols.Children.Add(rightScroll);
        Grid.SetRow(mainCols, 0);
        body.Children.Add(mainCols);

        // ==================== STICKY ACTION BAR ====================
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        _placeBtn = new Button { Content = "Place & Resize on Page...", Padding = new Thickness(14, 6, 14, 6), FontWeight = FontWeights.SemiBold };
        _placeBtn.Click += (_, _) => Confirm(placeOnPage: true);
        var signBtn = new Button { Content = "Sign & Save PDF...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        signBtn.Click += (_, _) => Confirm(placeOnPage: false);

        Border actionBar = DialogChrome.CreateActionBar([cancelBtn], [_placeBtn, signBtn]);
        Grid.SetRow(actionBar, 1);
        body.Children.Add(actionBar);

        _rbStore.Checked += (_, _) => SyncSourcePanels();
        _rbPfx.Checked += (_, _) => SyncSourcePanels();
        _chkVisible.Checked += (_, _) => SyncVisibleState();
        _chkVisible.Unchecked += (_, _) => SyncVisibleState();

        if (initialOptions is not null)
        {
            _reasonBox.Text = initialOptions.Reason ?? string.Empty;
            _locationBox.Text = initialOptions.Location ?? string.Empty;
            _chkVisible.IsChecked = initialOptions.VisibleRect is not null;
            _chkShowDate.IsChecked = initialOptions.ShowDate;
            _chkShowIssuer.IsChecked = initialOptions.ShowIssuer;
            _chkLockAfterSigning.IsChecked = initialOptions.LockAfterSigning;
            if (allowOnlineLtv)
                _chkLtvTimestamp.IsChecked = initialOptions.IncludeTimestamp || initialOptions.EmbedLtvDss;
            _pageBox.Text = _currentPage.ToString();

            if (_emptySigFieldCombo is not null)
            {
                if (!string.IsNullOrWhiteSpace(initialOptions.TargetEmptySigFieldName))
                {
                    int ufIdx = _unsignedFields.FindIndex(f => string.Equals(f.FieldName, initialOptions.TargetEmptySigFieldName, StringComparison.OrdinalIgnoreCase));
                    _emptySigFieldCombo.SelectedIndex = ufIdx >= 0 ? ufIdx + 1 : 0;
                }
                else
                {
                    _emptySigFieldCombo.SelectedIndex = 0;
                }
            }

            if (initialOptions.Certificate is not null)
            {
                string wantThumb = initialOptions.Certificate.Thumbprint;
                int storeMatch = _storeCerts.FindIndex(c => string.Equals(c.Certificate.Thumbprint, wantThumb, StringComparison.OrdinalIgnoreCase));
                if (storeMatch >= 0)
                {
                    _rbStore.IsChecked = true;
                    _certCombo.SelectedIndex = storeMatch;
                }
                else
                {
                    _rbPfx.IsChecked = true;
                }
            }
            _posComboChangedByUser = false;
        }

        SyncSourcePanels();
        UpdateReasonChipHighlights();
        UpdatePageChipHighlights();
        SyncVisibleState();
    }

    private static void ApplyAccentChipStyle(Button btn, bool active)
    {
        if (active)
        {
            btn.Background = new SolidColorBrush(Color.FromRgb(224, 82, 82));
            btn.Foreground = Brushes.White;
            btn.FontWeight = FontWeights.Bold;
        }
        else
        {
            btn.ClearValue(Button.BackgroundProperty);
            btn.ClearValue(Button.ForegroundProperty);
            btn.FontWeight = FontWeights.Normal;
        }
    }

    private void UpdateReasonChipHighlights()
    {
        string cur = _reasonBox.Text.Trim();
        foreach (var (btn, presetVal, isCustom) in _reasonChips)
        {
            bool active = isCustom
                ? _customReasonActive
                : !_customReasonActive && string.Equals(cur, presetVal, StringComparison.OrdinalIgnoreCase);
            ApplyAccentChipStyle(btn, active);
        }
    }

    private void UpdatePageChipHighlights()
    {
        int parsed = int.TryParse(_pageBox.Text.Trim(), out int p) ? p : -1;
        bool highlightedOne = false;
        foreach (var (btn, targetPg) in _pageChips)
        {
            bool active = !highlightedOne && parsed == targetPg;
            if (active) highlightedOne = true;
            ApplyAccentChipStyle(btn, active);
        }
    }

    private void SyncSourcePanels()
    {
        bool useStore = _rbStore.IsChecked == true;
        _storePanel.Visibility = useStore ? Visibility.Visible : Visibility.Collapsed;
        _pfxPanel.Visibility = useStore ? Visibility.Collapsed : Visibility.Visible;
        UpdateCertInfoAndPreview();
    }

    private void SyncVisibleState()
    {
        bool vis = _chkVisible.IsChecked == true;
        bool targetingEmbeddedBox = _emptySigFieldCombo is not null && _emptySigFieldCombo.SelectedIndex > 0;
        _placementGroup.IsEnabled = vis;
        _posCombo.IsEnabled = vis && !targetingEmbeddedBox;
        _placeBtn.IsEnabled = vis && !targetingEmbeddedBox;
        _chkShowDate.IsEnabled = vis;
        _chkShowIssuer.IsEnabled = vis;
        RefreshStampPreview();
    }

    private void DisposeLoadedPfx()
    {
        if (_loadedPfxCert is not null)
        {
            try { _loadedPfxCert.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
            _loadedPfxCert = null;
        }
    }

    private void DisposeUnselectedCertificates(X509Certificate2? keepCert)
    {
        if (_storeCerts is not null)
        {
            foreach (SignerCertItem item in _storeCerts)
            {
                if (!ReferenceEquals(item.Certificate, keepCert))
                    try { item.Certificate.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
            }
        }
        if (_loadedPfxCert is not null && !ReferenceEquals(_loadedPfxCert, keepCert) && !ReferenceEquals(_loadedPfxCert, _retainedInitialCert))
        {
            try { _loadedPfxCert.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
            _loadedPfxCert = null;
        }
    }

    private void RefreshStoreCertificates()
    {
        DisposeUnselectedCertificates(keepCert: null);
        _storeCerts = PdfSignatureService.ListWindowsSigningCertificates();
        _rbStore.Content = $"USB Token / Store ({_storeCerts.Count})";
        _certCombo.ItemsSource = _storeCerts;
        if (_storeCerts.Count > 0) _certCombo.SelectedIndex = 0;
        UpdateCertInfoAndPreview();
    }

    private void InspectSelectedCertificate()
    {
        if (_certCombo.SelectedItem is not SignerCertItem item) return;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            PdfSignatureService.ShowWindowsCertificateProperties(item.Certificate.RawData, hwnd, $"Certificate — {item.DisplayName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open certificate properties: {ex.Message}", "Certificate Properties", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateCertInfoAndPreview()
    {
        if (_rbStore.IsChecked == true)
        {
            if (_certCombo.SelectedItem is SignerCertItem item)
            {
                _certInfoText.Text = $"Signer: {item.DisplayName}\nIssuer: {item.IssuerName}  •  Valid thru {WindowsDateTime.FormatDate(item.NotAfter)}";
                _inspectCertBtn.IsEnabled = true;
            }
            else
            {
                _certInfoText.Text = "No USB DSC token or personal signing certificate detected. Plug in your token and click Refresh, or choose PFX.";
                _inspectCertBtn.IsEnabled = false;
            }
        }
        RefreshStampPreview();
    }

    private void RefreshStampPreview()
    {
        if (_chkVisible.IsChecked != true)
        {
            _previewHost.Child = new TextBlock
            {
                Text = "Invisible Cryptographic Signature\n\nCertifies document integrity without adding a visible stamp on the page.",
                Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                FontSize = 12,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 260
            };
            return;
        }

        string signerName = "Your Digital Signature";
        string issuerName = "Certifying Authority";
        if (_rbStore.IsChecked == true && _certCombo.SelectedItem is SignerCertItem item)
        {
            signerName = item.DisplayName;
            issuerName = item.IssuerName;
        }
        else if (!string.IsNullOrWhiteSpace(_pfxPathBox.Text))
        {
            signerName = Path.GetFileNameWithoutExtension(_pfxPathBox.Text.Trim());
        }

        _previewHost.Child = BuildStampPreviewElement(
            signerName: signerName,
            issuerName: issuerName,
            dateText: PdfSignatureService.FormatIsoStampDate(DateTimeOffset.Now),
            reason: _reasonBox.Text.Trim(),
            location: _locationBox.Text.Trim(),
            showDate: _chkShowDate.IsChecked == true,
            showIssuer: _chkShowIssuer.IsChecked == true,
            widthDip: 274,
            heightDip: 82);
    }

    /// <summary>Sober, ISO 32000-2 standard two-column signature preview matching BuildVisibleSigAppearanceStream 1:1.</summary>
    public static UIElement BuildStampPreviewElement(
        string signerName,
        string issuerName,
        string dateText,
        string reason,
        string location,
        bool showDate,
        bool showIssuer,
        double widthDip,
        double heightDip)
    {
        widthDip = Math.Max(64, widthDip);
        heightDip = Math.Max(28, heightDip);
        string safeSigner = string.IsNullOrWhiteSpace(signerName) ? "Digital Signer" : signerName.Trim();

        var rightLines = new List<string> { $"Digitally signed by {safeSigner}" };
        if (showDate && !string.IsNullOrWhiteSpace(dateText)) rightLines.Add($"Date: {dateText}");
        if (!string.IsNullOrWhiteSpace(reason)) rightLines.Add($"Reason: {reason.Trim()}");
        if (!string.IsNullOrWhiteSpace(location)) rightLines.Add($"Location: {location.Trim()}");
        if (showIssuer && !string.IsNullOrWhiteSpace(issuerName)) rightLines.Add($"Issuer: {issuerName.Trim()}");

        // Pick the highest-scale layout (Side-by-Side vs Stacked + adaptive wrap width) matching BuildVisibleSigAppearanceStream 1:1.
        double padX = Math.Clamp(widthDip * 0.042, 5.0, 9.0);
        double padY = Math.Clamp(heightDip * 0.055, 3.5, 7.0);
        double availW = Math.Max(20.0, widthDip - padX * 2.0);
        double availH = Math.Max(14.0, heightDip - padY * 2.0);

        var boldTf = new Typeface(new FontFamily("Segoe UI, Arial"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var regTf = new Typeface(new FontFamily("Segoe UI, Arial"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        bool bestStacked = false;
        double bestScore = -1.0;
        double bestLeftCap = 128.0, bestRightCap = 200.0;

        double MinWordWidth(string text, Typeface tf, double size)
        {
            double maxW = 0.0;
            foreach (string w in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var ft = new FormattedText(w, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, Brushes.Black, 1.0);
                if (ft.WidthIncludingTrailingWhitespace > maxW) maxW = ft.WidthIncludingTrailingWhitespace;
            }
            return maxW;
        }
        double minLeftWordW = MinWordWidth(safeSigner, boldTf, 14.0) + 6.0;
        double minRightWordW = rightLines.Max(l => MinWordWidth(l, regTf, 9.0)) + 6.0;

        void EvalPreview(bool stacked, double lwCap, double rwCap)
        {
            lwCap = Math.Max(lwCap, minLeftWordW);
            rwCap = Math.Max(rwCap, minRightWordW);
            var fl = new FormattedText(safeSigner, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, boldTf, 14.0, Brushes.Black, 1.0)
            {
                MaxTextWidth = lwCap,
                Trimming = TextTrimming.None
            };
            double maxRw = 76.0, totalRh = 0.0;
            foreach (string rl in rightLines)
            {
                var rf = new FormattedText(rl, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, regTf, 9.0, Brushes.Black, 1.0)
                {
                    MaxTextWidth = rwCap,
                    Trimming = TextTrimming.None
                };
                if (rf.WidthIncludingTrailingWhitespace > maxRw) maxRw = rf.WidthIncludingTrailingWhitespace;
                totalRh += rf.Height + 1.2;
            }
            double lw = Math.Max(46.0, fl.WidthIncludingTrailingWhitespace);
            double nw = stacked ? Math.Max(lw, maxRw) : (lw + 16.0 + maxRw);
            double nh = stacked ? (fl.Height + 9.0 + totalRh) : Math.Max(fl.Height, totalRh);
            double sc = Math.Min(availW / Math.Max(1.0, nw), availH / Math.Max(1.0, nh));
            double score = stacked ? sc : sc * 1.06;
            if (score > bestScore)
            {
                bestScore = score;
                bestStacked = stacked;
                bestLeftCap = lwCap;
                bestRightCap = rwCap;
            }
        }

        foreach (var (lc, rc) in new[] { (128.0, 200.0), (96.0, 156.0), (76.0, 122.0) })
            EvalPreview(false, lc, rc);
        foreach (double sCap in new[] { 205.0, 160.0, 126.0, 100.0 })
            EvalPreview(true, sCap, sCap);

        var leftName = new TextBlock
        {
            Text = safeSigner,
            FontFamily = new FontFamily("Segoe UI, Arial"),
            FontSize = 14.0,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(18, 22, 28)),
            MaxWidth = bestLeftCap,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };

        var rightStack = new StackPanel { MaxWidth = bestRightCap, VerticalAlignment = VerticalAlignment.Center };
        foreach (string line in rightLines)
        {
            rightStack.Children.Add(new TextBlock
            {
                Text = line,
                FontFamily = new FontFamily("Segoe UI, Arial"),
                FontSize = 9.0,
                Foreground = new SolidColorBrush(Color.FromRgb(42, 50, 62)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0.5, 0, 0.5)
            });
        }

        UIElement contentLayout;
        if (bestStacked)
        {
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(leftName);
            stack.Children.Add(new Border
            {
                Height = 1,
                Background = new SolidColorBrush(Color.FromRgb(203, 210, 218)),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 4, 0, 4)
            });
            stack.Children.Add(rightStack);
            contentLayout = stack;
        }
        else
        {
            var cols = new Grid { VerticalAlignment = VerticalAlignment.Center };
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(leftName, 0);
            cols.Children.Add(leftName);

            var divider = new Border
            {
                Width = 1,
                Background = new SolidColorBrush(Color.FromRgb(203, 210, 218)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(0, 2, 0, 2)
            };
            Grid.SetColumn(divider, 1);
            cols.Children.Add(divider);

            Grid.SetColumn(rightStack, 2);
            cols.Children.Add(rightStack);
            contentLayout = cols;
        }

        var fitBox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.Both,
            Margin = new Thickness(padX, padY, padX, padY),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = contentLayout
        };

        return new Border
        {
            Width = widthDip,
            Height = heightDip,
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(186, 194, 204)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(1.5),
            ClipToBounds = true,
            Child = fitBox
        };
    }

    private void Confirm(bool placeOnPage)
    {
        PlaceOnPageRequested = placeOnPage;
        try
        {
            X509Certificate2 cert;
            if (_rbStore.IsChecked == true)
            {
                if (_certCombo.SelectedItem is not SignerCertItem item)
                    throw new InvalidOperationException("No certificate selected from Windows Certificate Store. Plug in your DSC USB token and click Refresh, or choose a PFX file.");
                cert = item.Certificate;
            }
            else
            {
                string path = _pfxPathBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(path) && _retainedInitialCert is not null)
                {
                    cert = _retainedInitialCert;
                }
                else
                {
                    if (!File.Exists(path))
                        throw new FileNotFoundException("Select a valid .pfx / .p12 certificate file.");
                    _loadedPfxCert ??= PdfSignatureService.LoadPfxCertificate(path, _pfxPwdBox.Password);
                    cert = _loadedPfxCert;
                }
            }

            DateTime nowLocal = DateTime.Now;
            if (nowLocal > cert.NotAfter || nowLocal < cert.NotBefore)
            {
                string state = nowLocal > cert.NotAfter
                    ? $"expired on {WindowsDateTime.FormatDate(cert.NotAfter)}"
                    : $"is not valid until {WindowsDateTime.FormatDate(cert.NotBefore)}";
                MessageBoxResult cont = MessageBox.Show(
                    this,
                    $"Warning: The selected DSC certificate ({cert.GetNameInfo(X509NameType.SimpleName, false)}) {state}.\n\nTax and government portals typically reject signatures created with an expired or inactive certificate.\n\nDo you still want to proceed?",
                    "Certificate Validity Warning",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (cont != MessageBoxResult.Yes) return;
            }

            if (!int.TryParse(_pageBox.Text.Trim(), out int pageNum) || pageNum < 1 || pageNum > _totalPages)
                throw new FormatException($"Enter a valid page number between 1 and {_totalPages}.");

            int pageIdx = pageNum - 1;
            string? targetEmptyField = null;
            PdfRect? visibleRect = null;
            if (_emptySigFieldCombo is not null && _emptySigFieldCombo.SelectedIndex > 0 && _emptySigFieldCombo.SelectedIndex <= _unsignedFields.Count)
            {
                UnsignedSigFieldInfo uf = _unsignedFields[_emptySigFieldCombo.SelectedIndex - 1];
                pageIdx = uf.PageIndex;
                targetEmptyField = uf.FieldName;
                visibleRect = _chkVisible.IsChecked == true ? uf.Rect : null;
            }
            else if (_chkVisible.IsChecked == true)
            {
                if (_retainedVisibleRect is PdfRect keptRect && !_posComboChangedByUser && pageIdx == _retainedPageIndex)
                {
                    visibleRect = keptRect;
                }
                else
                {
                PdfPageSize sz = _engine.PageSizes[pageIdx];
                double boxW = Math.Min(228.0, Math.Max(40.0, sz.WidthPt - 16.0));
                double boxH = Math.Min(68.0, Math.Max(20.0, sz.HeightPt - 16.0));
                double marginX = Math.Min(36.0, Math.Max(4.0, (sz.WidthPt - boxW) * 0.5));
                double marginY = Math.Min(36.0, Math.Max(4.0, (sz.HeightPt - boxH) * 0.5));
                visibleRect = _posCombo.SelectedIndex switch
                {
                    1 => new PdfRect(marginX, marginY + boxH, marginX + boxW, marginY), // Bottom Left
                    2 => new PdfRect(sz.WidthPt - marginX - boxW, sz.HeightPt - marginY, sz.WidthPt - marginX, sz.HeightPt - marginY - boxH), // Top Right
                    3 => new PdfRect(marginX, sz.HeightPt - marginY, marginX + boxW, sz.HeightPt - marginY - boxH), // Top Left
                    _ => new PdfRect(sz.WidthPt - marginX - boxW, marginY + boxH, sz.WidthPt - marginX, marginY) // Bottom Right
                };
                }
            }

            ResultOptions = new SignatureOptions(
                Certificate: cert,
                PageIndex: pageIdx,
                VisibleRect: visibleRect,
                Reason: _reasonBox.Text.Trim(),
                Location: _locationBox.Text.Trim(),
                SilentPin: false,
                ShowDate: _chkShowDate.IsChecked == true,
                ShowIssuer: _chkShowIssuer.IsChecked == true,
                LockAfterSigning: _chkLockAfterSigning.IsChecked == true,
                TargetEmptySigFieldName: targetEmptyField,
                IncludeTimestamp: _chkLtvTimestamp.IsChecked == true && !PdfSignatureService.StrictOfflineRevocation,
                EmbedLtvDss: _chkLtvTimestamp.IsChecked == true && !PdfSignatureService.StrictOfflineRevocation);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Sign PDF", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

// ===========================================================================
// 3. Digital Signature Verification Panel Dialog
// ===========================================================================
public sealed class VerifySignaturesDialog : FluentWindow
{
    public bool TrustStoreUpdated { get; private set; }
    public SignatureVerificationResult? RequestedRevisionView { get; private set; }

    public VerifySignaturesDialog(string fileName, List<SignatureVerificationResult> results, int highlightSignatureIndex = -1, bool allowViewRevision = false, byte[]? sourcePdfBytes = null, string? sourcePassword = null)
    {
        double initW = results.Count <= 1 ? 660 : 740;
        double initH = results.Count == 0 ? 280 : (results.Count == 1 ? 430 : 580);
        Grid body = DialogChrome.CreateShell(this, $"Digital Signatures — {fileName}", initW, initH, resizable: true);
        MinWidth = 520;
        MinHeight = 260;
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, 0, 10) };
        var stack = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };

        if (results.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "No digital signatures were found in this PDF.",
                Opacity = 0.78,
                FontSize = 13,
                Margin = new Thickness(4, 36, 4, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }
        else
        {
            Border? focusCard = null;
            foreach (SignatureVerificationResult r in results)
            {
                bool isHighlighted = highlightSignatureIndex > 0 && r.Index == highlightSignatureIndex;
                Color badgeColor = r.Verdict == SignatureVerdict.Invalid ? Color.FromRgb(210, 50, 50)
                                 : r.Verdict == SignatureVerdict.Valid ? Color.FromRgb(28, 155, 78)
                                 : Color.FromRgb(218, 146, 20);
                string verdictPillLabel = r.Verdict == SignatureVerdict.Valid ? "Valid Signature"
                                        : r.Verdict == SignatureVerdict.Invalid ? "Invalid / Modified"
                                        : "Identity Unverified";

                var cardStack = new StackPanel();

                // Header row: Signer Name + Verdict Pill
                var hdrDock = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var pill = new Border
                {
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(9, 2, 9, 2),
                    Background = new SolidColorBrush(Color.FromArgb(36, badgeColor.R, badgeColor.G, badgeColor.B)),
                    BorderBrush = new SolidColorBrush(badgeColor),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                    Child = new TextBlock
                    {
                        Text = verdictPillLabel,
                        Foreground = new SolidColorBrush(badgeColor),
                        FontSize = 11.2,
                        FontWeight = FontWeights.SemiBold
                    }
                };
                DockPanel.SetDock(pill, Dock.Right);
                hdrDock.Children.Add(pill);

                string locTag = r.PageIndex >= 0 ? $"  •  Page {r.PageIndex + 1}" : "";
                string selTag = isHighlighted ? "  (Selected)" : "";
                hdrDock.Children.Add(new TextBlock
                {
                    Text = $"Signature #{r.Index} — {r.SignerName}{locTag}{selTag}",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 14,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                });
                cardStack.Children.Add(hdrDock);

                cardStack.Children.Add(new TextBlock
                {
                    Text = r.StatusSummary,
                    Foreground = new SolidColorBrush(badgeColor),
                    FontWeight = FontWeights.Medium,
                    FontSize = 12.2,
                    Margin = new Thickness(0, 0, 0, 8),
                    TextWrapping = TextWrapping.Wrap
                });

                // Clean key-value metadata grid
                var metaGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
                metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
                metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                void AddMetaRow(string label, string? val)
                {
                    if (string.IsNullOrWhiteSpace(val)) return;
                    int rowIdx = metaGrid.RowDefinitions.Count;
                    metaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var k = new TextBlock { Text = label, FontSize = 11.8, Opacity = 0.68, Margin = new Thickness(0, 0, 8, 3) };
                    var v = new TextBlock { Text = val, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 3) };
                    Grid.SetRow(k, rowIdx); Grid.SetColumn(k, 0);
                    Grid.SetRow(v, rowIdx); Grid.SetColumn(v, 1);
                    metaGrid.Children.Add(k);
                    metaGrid.Children.Add(v);
                }
                AddMetaRow("Signed On", r.SigningTime);
                AddMetaRow("Issued By", r.IssuerName);
                AddMetaRow("Reason", r.Reason);
                cardStack.Children.Add(metaGrid);

                var sigCopy = r;
                var primaryWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };

                var propBtn = new Button
                {
                    Content = "View Certificate...",
                    Padding = new Thickness(11, 5, 11, 5),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 6, 4),
                    IsEnabled = sigCopy.CertificateBytes is { Length: > 0 },
                    ToolTip = "Open native Windows Certificate Properties (General, Details & Certification Path)"
                };
                propBtn.Click += (_, _) =>
                {
                    try
                    {
                        if (sigCopy.CertificateBytes is null) return;
                        IntPtr hwnd = new WindowInteropHelper(this).Handle;
                        PdfSignatureService.ShowWindowsCertificateProperties(sigCopy.CertificateBytes, hwnd, $"Certificate — {sigCopy.SignerName}");
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, $"Could not open certificate properties: {ex.Message}", "Certificate Properties", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                };
                primaryWrap.Children.Add(propBtn);

                if (sigCopy.Verdict == SignatureVerdict.Unknown && sigCopy.CertificateBytes is { Length: > 0 })
                {
                    var trustBtn = new Button
                    {
                        Content = "Trust Certificate...",
                        Padding = new Thickness(11, 5, 11, 5),
                        FontSize = 12,
                        Margin = new Thickness(0, 0, 6, 4),
                        ToolTip = "Add this signer's certificate to your Windows Trusted Root Store so this signature verifies as Valid"
                    };
                    trustBtn.Click += (_, _) =>
                    {
                        try
                        {
                            PdfSignatureService.InstallCertificateToWindowsTrustStore(sigCopy.CertificateBytes);
                            TrustStoreUpdated = true;
                            MessageBox.Show(this, "Certificate installed to your Windows Trusted Root store. Closing this dialog will refresh verification status.", "Certificate Trusted", MessageBoxButton.OK, MessageBoxImage.Information);
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(this, $"Could not install certificate: {ex.Message}", "Trust Certificate", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    };
                    primaryWrap.Children.Add(trustBtn);
                }

                if (allowViewRevision && !sigCopy.CoversFullDocument && sigCopy.SignedRevisionEndOffset > 32)
                {
                    var revBtn = new Button
                    {
                        Content = "View Signed Revision",
                        Padding = new Thickness(11, 5, 11, 5),
                        FontSize = 12,
                        Margin = new Thickness(0, 0, 6, 4),
                        ToolTip = "Open the exact original PDF snapshot as it existed when this signer signed it"
                    };
                    revBtn.Click += (_, _) =>
                    {
                        RequestedRevisionView = sigCopy;
                        DialogResult = true;
                    };
                    primaryWrap.Children.Add(revBtn);
                }

                cardStack.Children.Add(primaryWrap);

                // Collapsible Technical Details & Secondary Tools (keeps popup clean and properly proportioned)
                var techStack = new StackPanel { Margin = new Thickness(0, 6, 0, 2) };
                techStack.Children.Add(new TextBox
                {
                    Text = r.Details,
                    IsReadOnly = true,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11.2,
                    TextWrapping = TextWrapping.Wrap,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(8, 6, 8, 6),
                    MaxHeight = 150,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Margin = new Thickness(0, 0, 0, 8)
                });

                var secondaryWrap = new WrapPanel();
                var exportBtn = new Button
                {
                    Content = "Export Cert (.cer)...",
                    Padding = new Thickness(10, 4, 10, 4),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 4),
                    IsEnabled = sigCopy.CertificateBytes is { Length: > 0 }
                };
                exportBtn.Click += (_, _) =>
                {
                    if (sigCopy.CertificateBytes is null) return;
                    string safe = string.Concat(sigCopy.SignerName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                    var sfd = new SaveFileDialog { FileName = $"{safe}.cer", Filter = "X.509 Certificate (*.cer)|*.cer" };
                    DialogPathMemory.ApplySaveDirectory(sfd);
                    if (sfd.ShowDialog(this) == true)
                    {
                        DialogPathMemory.RememberSavePath(sfd.FileName);
                        try
                        {
                            PdfOperations.SaveAtomic(sfd.FileName, sigCopy.CertificateBytes);
                            MessageBox.Show(this, $"Certificate exported to:\n{sfd.FileName}", "Export Certificate", MessageBoxButton.OK, MessageBoxImage.Information);
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(this, $"Could not export certificate: {ex.Message}", "Export Certificate", MessageBoxButton.OK, MessageBoxImage.Error);
                        }
                    }
                };
                secondaryWrap.Children.Add(exportBtn);

                var copyBtn = new Button
                {
                    Content = "Copy Summary",
                    Padding = new Thickness(10, 4, 10, 4),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 4)
                };
                copyBtn.Click += (_, _) =>
                {
                    if (PdfViewControl.TrySetClipboardText($"Signature #{sigCopy.Index} — {sigCopy.SignerName}\n{sigCopy.StatusSummary}\nSigned: {sigCopy.SigningTime}\nIssuer: {sigCopy.IssuerName}\n{sigCopy.Details}"))
                        copyBtn.Content = "Copied ✓";
                };
                secondaryWrap.Children.Add(copyBtn);

                if (sourcePdfBytes is { Length: > 64 } && !sigCopy.CoversFullDocument && sigCopy.SignedRevisionEndOffset > 32)
                {
                    var forensicBtn = new Button
                    {
                        Content = "Audit Post-Sign Changes",
                        Padding = new Thickness(10, 4, 10, 4),
                        FontSize = 11.5,
                        Margin = new Thickness(0, 0, 6, 4),
                        ToolTip = "Pixel-compare the original signed revision against the current PDF outside later signature stamps"
                    };
                    forensicBtn.Click += (_, _) =>
                    {
                        try
                        {
                            var laterSigs = results.Where(x => x.Index > sigCopy.Index).ToList();
                            RevisionForensicReport rep = PdfDiffService.InspectSignedRevisionForShadowTamper(
                                sourcePdfBytes, sourcePassword, sigCopy.SignedRevisionEndOffset, laterSigs);
                            MessageBox.Show(this, rep.Summary, $"Signature Revision Audit — Sig #{sigCopy.Index}",
                                MessageBoxButton.OK, rep.ShadowTamperDetected ? MessageBoxImage.Error : MessageBoxImage.Information);
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(this, $"Revision audit failed: {ex.Message}", "Signature Revision Audit", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    };
                    secondaryWrap.Children.Add(forensicBtn);
                }
                techStack.Children.Add(secondaryWrap);

                var techExpander = new Expander
                {
                    Header = "Technical Details & Certificate Tools",
                    FontSize = 11.8,
                    IsExpanded = false,
                    Content = techStack
                };
                cardStack.Children.Add(techExpander);

                var card = new Border
                {
                    Padding = new Thickness(16, 12, 16, 12),
                    Margin = new Thickness(0, 0, 0, 10),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(isHighlighted ? 2.2 : 1.2),
                    BorderBrush = new SolidColorBrush(badgeColor),
                    Child = cardStack
                };
                card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
                stack.Children.Add(card);
                if (isHighlighted) focusCard = card;
            }
            if (focusCard is not null)
                Loaded += (_, _) => focusCard.BringIntoView();
        }

        scroll.Content = stack;
        Grid.SetRow(scroll, 0);
        body.Children.Add(scroll);

        var certMgrBtn = new Button
        {
            Content = "Windows Cert Store...",
            Padding = new Thickness(12, 6, 12, 6),
            ToolTip = "Open Windows Certificate Manager (certmgr.msc)"
        };
        certMgrBtn.Click += (_, _) =>
        {
            try { PdfSignatureService.OpenWindowsCertificateManager(); }
            catch (Exception ex) { MessageBox.Show(this, $"Could not launch certmgr.msc: {ex.Message}", "Certificate Store", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        var closeBtn = new Button { Content = "Close", IsDefault = true, IsCancel = true, Padding = new Thickness(18, 6, 18, 6) };
        Border actionBar = DialogChrome.CreateActionBar([certMgrBtn], [closeBtn]);
        Grid.SetRow(actionBar, 1);
        body.Children.Add(actionBar);
    }
}

// ===========================================================================
// 4. Offline Windows OCR Dialog
// ===========================================================================
public sealed class OcrDialog : FluentWindow
{
    private readonly RadioButton _rbSearchablePdf;
    private readonly RadioButton _rbExtractText;
    private readonly CheckBox _chkSkipTextPages;
    private readonly TextBox _rangeBox;
    private readonly ComboBox _langCombo;
    private readonly int _totalPages;
    private readonly List<(string Tag, string DisplayName)> _langs;

    public bool MakeSearchablePdf => _rbSearchablePdf.IsChecked == true;
    public bool SkipPagesWithText => _chkSkipTextPages.IsChecked == true;
    public string? SelectedLanguageTag => _langCombo.SelectedIndex >= 0 && _langCombo.SelectedIndex < _langs.Count
        ? _langs[_langCombo.SelectedIndex].Tag
        : PdfOcrService.BilingualTag;
    public List<int> SelectedPages { get; private set; } = [];

    public OcrDialog(string fileName, int totalPages, int currentPage, PdfEngine? engine = null)
    {
        _totalPages = totalPages;
        _langs = PdfOcrService.GetAllAvailableMultilingualPacks();

        Grid body = DialogChrome.CreateShell(this, "Offline Bilingual OCR (Hindi + English)", engine is not null ? 720 : 540);
        var stack = new StackPanel();

        var modeStack = new StackPanel();
        _rbSearchablePdf = new RadioButton { Content = "Make Searchable PDF (embed invisible text layer)", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        _chkSkipTextPages = new CheckBox { Content = "Skip pages that already have selectable text", IsChecked = true, Margin = new Thickness(24, 0, 0, 8) };
        _rbExtractText = new RadioButton { Content = "Extract recognized text to .txt file / clipboard" };

        _rbSearchablePdf.Checked += (_, _) => _chkSkipTextPages.IsEnabled = true;
        _rbExtractText.Checked += (_, _) => _chkSkipTextPages.IsEnabled = false;
        modeStack.Children.Add(_rbSearchablePdf);
        modeStack.Children.Add(_chkSkipTextPages);
        modeStack.Children.Add(_rbExtractText);
        stack.Children.Add(DialogChrome.SectionCard(
            "OCR Output Mode",
            $"{fileName} — {totalPages} page(s)  •  100% offline Hindi + English OCR",
            modeStack));

        var cfgStack = new StackPanel();
        cfgStack.Children.Add(DialogChrome.SectionLabel("Pages (All or e.g. 1-5, 8):"));
        _rangeBox = new TextBox { Text = totalPages <= 25 ? "All" : currentPage.ToString(), Margin = new Thickness(0, 0, 0, 10) };
        cfgStack.Children.Add(_rangeBox);

        cfgStack.Children.Add(DialogChrome.SectionLabel("OCR Language (saved as default for Redaction, Word & Excel):"));
        _langCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        int defaultIdx = 0;
        for (int i = 0; i < _langs.Count; i++)
        {
            _langCombo.Items.Add(_langs[i].DisplayName);
            if (_langs[i].Tag.Equals(PdfOcrService.DefaultLanguageTag, StringComparison.OrdinalIgnoreCase))
                defaultIdx = i;
        }
        if (_langs.Count > 0) _langCombo.SelectedIndex = defaultIdx;
        cfgStack.Children.Add(_langCombo);

        bool hasHindi = PdfOcrService.IsHindiInstalled();
        var langStatusRow = new DockPanel();
        var statusTxt = new TextBlock
        {
            Text = hasHindi
                ? "✓ Built-in Hindi (हिन्दी) + English offline OCR ready (zero cloud, zero extra installs)."
                : "Hindi OCR requires Microsoft Visual C++ x64 Runtime — click Install or Skip when running OCR.",
            FontSize = 11.4,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        statusTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazTextSecondaryBrush");
        if (!hasHindi)
        {
            var installHiBtn = new Button
            {
                Content = "Install Dependencies...",
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                Margin = new Thickness(8, 0, 0, 0),
                ToolTip = "Install required runtime dependency for offline Hindi (हिन्दी) OCR"
            };
            installHiBtn.Click += (_, _) =>
            {
                PdfOcrService.EnsureHindiOcrReadyOrPrompt(this, PdfOcrService.BilingualTag, out _);
                if (PdfOcrService.IsHindiInstalled())
                {
                    installHiBtn.Visibility = Visibility.Collapsed;
                    statusTxt.Text = "✓ Built-in Hindi (हिन्दी) + English offline OCR ready (zero cloud, zero extra installs).";
                }
            };
            DockPanel.SetDock(installHiBtn, Dock.Right);
            langStatusRow.Children.Add(installHiBtn);
        }
        langStatusRow.Children.Add(statusTxt);
        cfgStack.Children.Add(langStatusRow);
        stack.Children.Add(DialogChrome.SectionCard("Pages & Language Pack", null, cfgStack, margin: new Thickness(0, 0, 0, 2)));

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 6, 16, 6) };
        var runBtn = new Button { Content = "Run OCR", IsDefault = true, Padding = new Thickness(18, 6, 18, 6), FontWeight = FontWeights.SemiBold };
        runBtn.Click += (_, _) =>
        {
            try
            {
                if (_langs.Count == 0)
                    throw new InvalidOperationException("No Windows OCR language pack found. Install English or Hindi in Windows Language Settings.");
                SelectedPages = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
                if (SelectedLanguageTag is not null)
                    PdfOcrService.DefaultLanguageTag = SelectedLanguageTag;
                DialogResult = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "OCR Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        stack.Children.Add(DialogChrome.CreateActionBar(null, [cancelBtn, runBtn]));

        if (engine is not null && engine.PageCount > 0)
        {
            var split = new Grid();
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.75, GridUnitType.Star), MinWidth = 175 });

            var prevCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(8), VerticalAlignment = VerticalAlignment.Top };
            prevCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
            prevCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
            var prevSp = new StackPanel();
            var prevCap = new TextBlock { FontSize = 11.2, FontWeight = FontWeights.SemiBold, Opacity = 0.82, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap };
            var prevImg = new Image { Height = 210, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(prevImg, BitmapScalingMode.HighQuality);
            var prevDiag = new TextBlock { FontSize = 11.0, Opacity = 0.78, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
            prevSp.Children.Add(prevCap);
            prevSp.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(235, 237, 242)), CornerRadius = new CornerRadius(4), Padding = new Thickness(4), Child = prevImg });
            prevSp.Children.Add(prevDiag);
            prevCard.Child = prevSp;

            void UpdateOcrPreview()
            {
                try
                {
                    List<int> sel = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
                    int pIdx = sel.Count > 0 ? Math.Clamp(sel[0], 0, engine.PageCount - 1) : 0;
                    PdfPageSize sz = engine.PageSizes[pIdx];
                    double scOcr = Math.Min(320.0 / Math.Max(1.0, sz.WidthPt), 420.0 / Math.Max(1.0, sz.HeightPt));
                    int pxW = Math.Max(48, (int)Math.Round(sz.WidthPt * scOcr));
                    int pxH = Math.Max(48, (int)Math.Round(sz.HeightPt * scOcr));
                    prevImg.Source = engine.RenderPage(pIdx, pxW, pxH, rotationSteps: 0, dpi: 72, forPrint: false, lcdText: false);
                    int scannedCnt = 0;
                    foreach (int p in sel.Take(40))
                        if (engine.GetPageText(p).Trim().Length < 25) scannedCnt++;
                    prevCap.Text = $"Preview: Page {pIdx + 1} ({sel.Count} selected)";
                    string sampleTag = sel.Count > 40 ? " (first 40 checked)" : "";
                    prevDiag.Text = scannedCnt > 0
                        ? $"Detected {scannedCnt} image-only scan page(s){sampleTag} — OCR will make them searchable."
                        : $"Selected page(s) already contain digital text{sampleTag}.";
                }
                catch { prevDiag.Text = "Enter a valid page range (e.g. All or 1-5)."; }
            }
            _rangeBox.TextChanged += (_, _) => UpdateOcrPreview();
            Loaded += (_, _) => UpdateOcrPreview();

            Grid.SetColumn(stack, 0);
            Grid.SetColumn(prevCard, 2);
            split.Children.Add(stack);
            split.Children.Add(prevCard);
            body.Children.Add(split);
        }
        else
        {
            body.Children.Add(stack);
        }
    }
}

// ===========================================================================
// 5. Export to Word (.docx) / Excel (.xlsx) Dialog
// ===========================================================================
public sealed class ExportOfficeDialog : FluentWindow
{
    private readonly TextBox _rangeBox;
    private readonly CheckBox _chkOcrScanned;
    private readonly RadioButton? _rbSingleSheet;
    private readonly ComboBox? _tableStyleCombo;
    private readonly int _totalPages;

    public List<int> SelectedPages { get; private set; } = [];
    public bool UseOcrForScanned => _chkOcrScanned.IsChecked == true;
    public bool SingleCombinedSheet => _rbSingleSheet?.IsChecked == true;
    public WordTableStyle TableStyle => _tableStyleCombo?.SelectedIndex switch
    {
        1 => WordTableStyle.PlainBlackGrid,
        2 => WordTableStyle.SoberGray,
        3 => WordTableStyle.CorporateNavy,
        _ => WordTableStyle.MatchOriginalPdf
    };

    public ExportOfficeDialog(string fileName, int totalPages, bool isExcel, PdfEngine? engine = null)
    {
        _totalPages = totalPages;
        string fmt = isExcel ? "Excel (.xlsx)" : "Word (.docx)";
        Grid body = DialogChrome.CreateShell(this, $"Export PDF to {fmt}", engine is not null ? 720 : 550);
        var stack = new StackPanel();

        var optStack = new StackPanel();
        optStack.Children.Add(DialogChrome.SectionLabel("Pages to export (All or e.g. 1-5, 8):"));
        _rangeBox = new TextBox { Text = "All", Margin = new Thickness(0, 0, 0, 10) };
        optStack.Children.Add(_rangeBox);

        if (isExcel)
        {
            _rbSingleSheet = new RadioButton { Content = "Single combined worksheet (best for statements & ledgers)", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
            var rbMulti = new RadioButton { Content = "One worksheet per PDF page", Margin = new Thickness(0, 0, 0, 10) };
            optStack.Children.Add(_rbSingleSheet);
            optStack.Children.Add(rbMulti);
        }
        else
        {
            optStack.Children.Add(DialogChrome.SectionLabel("Table style & color handling:"));
            _tableStyleCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
            _tableStyleCombo.Items.Add("Match Original PDF (Auto — exact borders & shading)");
            _tableStyleCombo.Items.Add("Plain Black Grid (clean white cells, black lines)");
            _tableStyleCombo.Items.Add("Sober Gray Header (subtle borders & light gray header)");
            _tableStyleCombo.Items.Add("Corporate Navy Header (dark navy header & banded rows)");
            _tableStyleCombo.SelectedIndex = 0;
            optStack.Children.Add(_tableStyleCombo);
        }

        _chkOcrScanned = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "Auto-run offline Windows OCR on scanned (image-only) pages",
                TextWrapping = TextWrapping.Wrap
            },
            IsChecked = true
        };
        optStack.Children.Add(_chkOcrScanned);

        stack.Children.Add(DialogChrome.SectionCard(
            $"Export Options ({fmt})",
            $"{fileName} — {totalPages} page(s)",
            optStack,
            margin: new Thickness(0, 0, 0, 2)));

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 6, 16, 6) };
        var exportBtn = new Button { Content = $"Export to {fmt}...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        exportBtn.Click += (_, _) =>
        {
            try
            {
                SelectedPages = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
                DialogResult = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, $"Export to {fmt}", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        stack.Children.Add(DialogChrome.CreateActionBar(null, [cancelBtn, exportBtn]));

        if (engine is not null && engine.PageCount > 0)
        {
            var split = new Grid();
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.22, GridUnitType.Star) });
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.78, GridUnitType.Star), MinWidth = 180 });

            var prevCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(8), VerticalAlignment = VerticalAlignment.Top };
            prevCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
            prevCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
            var prevSp = new StackPanel();
            var prevCap = new TextBlock { FontSize = 11.2, FontWeight = FontWeights.SemiBold, Opacity = 0.82, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap };
            var prevImg = new Image { Height = 200, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(prevImg, BitmapScalingMode.HighQuality);
            var prevInfo = new TextBlock { FontSize = 11.0, Opacity = 0.78, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
            prevSp.Children.Add(prevCap);
            prevSp.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(235, 237, 242)), CornerRadius = new CornerRadius(4), Padding = new Thickness(4), Child = prevImg });
            prevSp.Children.Add(prevInfo);
            prevCard.Child = prevSp;

            void UpdateExportPreview()
            {
                try
                {
                    List<int> sel = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
                    int pIdx = sel.Count > 0 ? Math.Clamp(sel[0], 0, engine.PageCount - 1) : 0;
                    PdfPageSize sz = engine.PageSizes[pIdx];
                    double scExp = Math.Min(320.0 / Math.Max(1.0, sz.WidthPt), 420.0 / Math.Max(1.0, sz.HeightPt));
                    int pxW = Math.Max(48, (int)Math.Round(sz.WidthPt * scExp));
                    int pxH = Math.Max(48, (int)Math.Round(sz.HeightPt * scExp));
                    prevImg.Source = engine.RenderPage(pIdx, pxW, pxH, rotationSteps: 0, dpi: 72, forPrint: false, lcdText: false);
                    int chars = engine.GetPageText(pIdx).Trim().Length;
                    prevCap.Text = $"First Export Page: #{pIdx + 1} ({sel.Count} total)";
                    prevInfo.Text = chars >= 25
                        ? $"Digital vector text detected ({chars:N0} chars on page {pIdx + 1}) — crisp structured {fmt} export."
                        : $"Page {pIdx + 1} appears scanned — offline OCR will reconstruct text automatically.";
                }
                catch { prevInfo.Text = "Enter a valid page range (e.g. All or 1-5)."; }
            }
            _rangeBox.TextChanged += (_, _) => UpdateExportPreview();
            Loaded += (_, _) => UpdateExportPreview();

            Grid.SetColumn(stack, 0);
            Grid.SetColumn(prevCard, 2);
            split.Children.Add(stack);
            split.Children.Add(prevCard);
            body.Children.Add(split);
        }
        else
        {
            body.Children.Add(stack);
        }
    }
}

public enum HindiOcrPromptChoice { Cancelled, InstalledReady, SkipUseEnglish }

public sealed class HindiOcrDependencyDialog : FluentWindow
{
    public HindiOcrPromptChoice UserChoice { get; private set; } = HindiOcrPromptChoice.Cancelled;

    public HindiOcrDependencyDialog(HindiOcrDependencyStatus status, string requestedTag)
    {
        bool isUpdate = status.HasVcRuntime && status.VcRuntimeNeedsUpdate;
        Grid body = DialogChrome.CreateShell(this, isUpdate ? "Hindi OCR Runtime Update Required" : "Hindi OCR Dependency Required", 500);
        var stack = new StackPanel();

        string verPart = string.IsNullOrWhiteSpace(status.InstalledVcVersion) ? "" : $" (found v{status.InstalledVcVersion}, need v14.40+)";
        string missingList = (!status.HasVcRuntime, isUpdate, !status.HasHindiModel) switch
        {
            (true, _, true) => "• Microsoft Visual C++ 2015–2022+ Redistributable (x64)\n• Offline Hindi OCR model (tessdata\\hin.traineddata — reinstall KoraKagaz)",
            (true, _, false) => "• Microsoft Visual C++ 2015–2022+ Redistributable (x64) — required by the built-in offline Hindi OCR engine.",
            (false, true, true) => $"• Microsoft Visual C++ x64 Runtime is outdated{verPart} — update required for offline Hindi OCR.\n• Offline Hindi OCR model (tessdata\\hin.traineddata — reinstall KoraKagaz)",
            (false, true, false) => $"• Microsoft Visual C++ x64 Runtime is outdated{verPart} — update required by the built-in offline Hindi OCR engine.",
            _ => "• Offline Hindi OCR model (tessdata\\hin.traineddata) is missing from KoraKagaz's installation folder. Reinstall KoraKagaz to restore it."
        };

        stack.Children.Add(new TextBlock
        {
            Text = isUpdate
                ? "Offline Hindi (हिन्दी) OCR requires a newer Visual C++ x64 Runtime before it can run:"
                : "Offline Hindi (हिन्दी) OCR needs a required dependency before it can run:",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var infoCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 10)
        };
        infoCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        infoCard.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        infoCard.Child = new TextBlock
        {
            Text = missingList,
            FontSize = 12,
            Opacity = 0.88,
            TextWrapping = TextWrapping.Wrap
        };
        stack.Children.Add(infoCard);

        var statusText = new TextBlock
        {
            Text = isUpdate
                ? "Choose 'Update' to update the Visual C++ runtime now, or 'Skip' to continue with English OCR."
                : "Choose 'Install' to install the required runtime now, or 'Skip' to continue with English OCR.",
            FontSize = 11.5,
            Opacity = 0.76,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        };
        stack.Children.Add(statusText);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var skipBtn = new Button
        {
            Content = "Skip (Use English)",
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 8, 0),
            ToolTip = "Skip Hindi dependency installation and run OCR in English only"
        };
        var installBtn = new Button
        {
            Content = isUpdate ? "Update" : (status.HasVcRuntime ? "Re-check" : "Install"),
            IsDefault = true,
            Padding = new Thickness(18, 6, 18, 6),
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Install Microsoft Visual C++ 2015–2022 x64 Runtime for offline Hindi OCR"
        };

        skipBtn.Click += (_, _) =>
        {
            UserChoice = HindiOcrPromptChoice.SkipUseEnglish;
            DialogResult = true;
        };

        bool isClosed = false;
        Closed += (_, _) => isClosed = true;

        installBtn.Click += async (_, _) =>
        {
            installBtn.IsEnabled = false;
            skipBtn.IsEnabled = false;
            statusText.Text = "Checking / launching dependency installer...";
            try
            {
                var (_, nowReady, msg) = await PdfOcrService.InstallHindiOcrDependenciesAsync();
                if (isClosed) return;
                if (nowReady || PdfOcrService.GetHindiDependencyStatus(requestedTag).IsReady)
                {
                    UserChoice = HindiOcrPromptChoice.InstalledReady;
                    DialogResult = true;
                    return;
                }
                statusText.Text = msg;
                installBtn.Content = "Re-check";
            }
            catch (Exception ex)
            {
                AppLogger.Warn("OCR", "Hindi OCR dependency install check failed", ex.Message);
                if (!isClosed) statusText.Text = $"Check failed: {ex.Message}";
            }
            finally
            {
                if (!isClosed)
                {
                    installBtn.IsEnabled = true;
                    skipBtn.IsEnabled = true;
                }
            }
        };

        footer.Children.Add(skipBtn);
        footer.Children.Add(installBtn);
        stack.Children.Add(footer);
        body.Children.Add(stack);
    }
}
