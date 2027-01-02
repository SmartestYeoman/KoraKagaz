using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using Grid = System.Windows.Controls.Grid;
using PasswordBox = System.Windows.Controls.PasswordBox;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

// ===========================================================================
// Screen 8: Guided AI & Local MCP Setup Studio (1060x640 — Exact Blueprint 1:1)
// ===========================================================================
public sealed class AiSettingsDialog : FluentWindow
{
    private const string LoopbackIp = "127.0.0.1";
    private static string BuildLoopbackUrl(int port, string path)
        => new UriBuilder("http", LoopbackIp, port, path).Uri.AbsoluteUri;

    private readonly string _sessionToken;
    private readonly bool _mcpHttpRunning;
    private bool _masterEnabled;
    private int _stageIndex; // 0=Firewall, 1=Provider, 2=MCP

    // Firewall interactive chips
    private AiMaskKinds _mask;
    private bool _allowPictures;
    private bool _alwaysRedactDefault;
    private string _extraKeywordsCsv;

    // Provider state
    private AiProviderKind _selectedProvider;
    private string _endpointUrl;
    private string _modelName;
    private string _apiKeyPlain;
    private bool _showApiKey;
    private string _testBadgeText = "Not tested yet";
    private string _testBadgeVariant = "muted";

    // MCP state
    private string _mcpClient = "claude"; // claude | cursor | vscode | custom
    private bool _mcpHttpEnabled;
    private int _mcpHttpPort;
    private bool _showToken;
    private List<string> _verifiedTools = [];
    private int _verifiedToolsCount => _verifiedTools.Count;
    private string _handshakeNote = "Not tested yet";
    private bool _handshakeRunning;

    // Dynamic UI slots
    private readonly Ellipse _bannerDot;
    private readonly TextBlock _bannerTitle;
    private readonly Border _bannerSubChipHost;
    private readonly ToggleButton _masterSwitch;
    private readonly StackPanel _railPanel;
    private readonly StackPanel _mainPanel;

    private static readonly (string Name, string Safety, string Desc)[] McpTools =
    [
        ("get_document_info", "Reads", "Page count, title, page sizes"),
        ("get_document_outline", "Reads", "Bookmarks and chapters"),
        ("read_pages", "Reads", "Text of the pages, private details masked"),
        ("search_document", "Reads", "Finds words and patterns"),
        ("extract_tables", "Reads", "Tables as rows and columns"),
        ("reconcile_documents", "Reads", "Compares the entries of two PDFs"),
        ("stage_redaction_terms", "Proposes", "Proposes redactions, you approve them"),
        ("get_page_picture", "If allowed", "Picture of a page, private text covered")
    ];

    public AiConnectionSettings ResultSettings { get; private set; }

    public AiSettingsDialog(AiConnectionSettings current, string sessionBearerToken, bool mcpCurrentlyRunning)
    {
        ResultSettings = current;
        _sessionToken = string.IsNullOrWhiteSpace(sessionBearerToken) ? "kk_mcp_local_session_token" : sessionBearerToken;
        _mcpHttpRunning = mcpCurrentlyRunning;

        _masterEnabled = current.Provider != AiProviderKind.Disabled || current.McpHttpEnabled;
        _selectedProvider = current.Provider == AiProviderKind.Disabled ? AiProviderKind.LocalOllama : current.Provider;
        _endpointUrl = string.IsNullOrWhiteSpace(current.EndpointUrl) ? BuildLoopbackUrl(11434, "/v1/chat/completions") : current.EndpointUrl;
        _modelName = string.IsNullOrWhiteSpace(current.ModelName) ? "qwen2.5:7b-instruct" : current.ModelName;
        _apiKeyPlain = current.ApiKeyPlain ?? string.Empty;
        _alwaysRedactDefault = current.AlwaysRedactDefault;
        _mask = current.Mask;
        _allowPictures = current.DefaultAllowedTools.HasFlag(AiToolPermission.ReadPictures);
        _extraKeywordsCsv = current.ExtraSensitiveKeywordsCsv ?? string.Empty;
        _mcpHttpEnabled = current.McpHttpEnabled;
        _mcpHttpPort = current.McpHttpPort is >= 1024 and <= 65535 ? current.McpHttpPort : 47832;

        var shell = DialogChrome.CreateStudioShell(
            this,
            "AI Assistant Setup",
            width: 1060,
            height: 640,
            resizable: true,
            minWidth: 880,
            minHeight: 540,
            iconKey: "ai");

        var outerGrid = new Grid();
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Top Live Status Banner (.ai-banner)
        var bannerDock = new DockPanel();
        var swRow = DialogChrome.ToggleSwitchRow("Use AI with this app", _masterEnabled, on =>
        {
            _masterEnabled = on;
            RenderStudio();
        }, out _masterSwitch);
        swRow.Margin = new Thickness(0);
        DockPanel.SetDock(swRow, Dock.Right);
        bannerDock.Children.Add(swRow);

        var bannerLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _bannerDot = DialogChrome.StatusDot("muted", 7);
        _bannerDot.Margin = new Thickness(0, 0, 10, 0);
        _bannerTitle = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        _bannerTitle.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        _bannerSubChipHost = new Border { VerticalAlignment = VerticalAlignment.Center };
        bannerLeft.Children.Add(_bannerDot);
        bannerLeft.Children.Add(_bannerTitle);
        bannerLeft.Children.Add(_bannerSubChipHost);
        bannerDock.Children.Add(bannerLeft);

        var banner = new Border
        {
            Padding = new Thickness(16, 9, 16, 9),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = bannerDock
        };
        banner.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        banner.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        Grid.SetRow(banner, 0);
        outerGrid.Children.Add(banner);

        // Master-Detail Shell: 240px Left Stage Rail + Scrollable Right Main Studio
        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _railPanel = new StackPanel();
        var railBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(10, 12, 10, 12),
            Child = _railPanel
        };
        railBorder.SetResourceReference(Border.BackgroundProperty, "KoraKagazChromeBrush");
        railBorder.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        Grid.SetColumn(railBorder, 0);
        split.Children.Add(railBorder);

        _mainPanel = new StackPanel();
        var mainScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(20, 16, 20, 16),
            Content = _mainPanel
        };
        var mainBorder = new Border { Child = mainScroll };
        mainBorder.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        Grid.SetColumn(mainBorder, 1);
        split.Children.Add(mainBorder);

        Grid.SetRow(split, 1);
        outerGrid.Children.Add(split);
        shell.Workspace.Children.Add(outerGrid);

        // Footer
        var footLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var fDot = DialogChrome.StatusDot("success", 6); fDot.Margin = new Thickness(0, 0, 7, 0);
        var fTxt = new TextBlock { Text = "Off until you switch it on. Keys are stored encrypted for your Windows account.", FontSize = 11.5 };
        fTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        footLeft.Children.Add(fDot);
        footLeft.Children.Add(fTxt);

        var resetBtn = DialogChrome.SecondaryButton("Switch Everything Off", (_, _) =>
        {
            _masterEnabled = false;
            _masterSwitch.IsChecked = false;
            _mcpHttpEnabled = false;
            _verifiedTools = [];
            _testBadgeText = "Not tested yet";
            _testBadgeVariant = "muted";
            RenderStudio();
        });
        var saveBtn = DialogChrome.PrimaryButton("Save", (_, _) =>
        {
            ResultSettings = BuildCurrentSettings();
            DialogResult = true;
        });
        shell.SetFooter([footLeft], [resetBtn, saveBtn]);

        RenderStudio();
    }

    private AiConnectionSettings BuildCurrentSettings()
    {
        AiProviderKind effectiveProvider = !_masterEnabled
            ? AiProviderKind.Disabled
            : _selectedProvider;

        return ResultSettings with
        {
            Provider = effectiveProvider,
            EndpointUrl = _endpointUrl.Trim(),
            ModelName = _modelName.Trim(),
            ApiKeyPlain = _apiKeyPlain.Trim(),
            AlwaysRedactDefault = _alwaysRedactDefault,
            McpHttpEnabled = _masterEnabled && _mcpHttpEnabled,
            McpHttpPort = _mcpHttpPort,
            ExtraSensitiveKeywordsCsv = _extraKeywordsCsv.Trim(),
            Mask = _mask,
            DefaultAllowedTools = _allowPictures ? ResultSettings.DefaultAllowedTools | AiToolPermission.ReadPictures : ResultSettings.DefaultAllowedTools & ~AiToolPermission.ReadPictures
        };
    }

    private readonly Dictionary<AiProviderKind, string> _modelOf = [];

    /// <summary>Every provider keeps the model that was typed for it: the name of one means nothing to another.</summary>
    private void UseProvider(AiProviderKind next, string usualModel)
    {
        _modelOf[_selectedProvider] = _modelName;
        _selectedProvider = next;
        _modelName = _modelOf.TryGetValue(next, out string? own) && !string.IsNullOrWhiteSpace(own) ? own : usualModel;
    }

    private void RenderStudio()
    {
        // Everything is drawn anew, so the keyboard focus has to find its place again
        string focused = Keyboard.FocusedElement is Border { Focusable: true } b ? System.Windows.Automation.AutomationProperties.GetName(b) : "";
        UpdateBanner();
        RenderRail();
        RenderMainStage();
        if (focused.Length > 0) Dispatcher.BeginInvoke(() => DialogChrome.FocusNamed(this, focused));
    }

    private void UpdateBanner()
    {
        string dotKey, title, sub;
        if (!_masterEnabled)
        {
            dotKey = "KoraKagazInk3Brush";
            title = "AI is off";
            sub = "Nothing is sent";
        }
        else if (_stageIndex == 2)
        {
            dotKey = "KoraKagazSuccessBrush";
            title = _mcpHttpEnabled ? $"Ready for other AI programs · {LoopbackIp}:{_mcpHttpPort}" : "Ready for other AI programs";
            sub = "They can read and propose, never save";
        }
        else if (_selectedProvider == AiProviderKind.LocalOllama)
        {
            dotKey = "KoraKagazSuccessBrush";
            title = "AI on this computer (Ollama)";
            sub = "Nothing leaves this computer";
        }
        else
        {
            dotKey = "KoraKagazInfoBrush";
            title = "AI on the internet";
            sub = _alwaysRedactDefault ? "Private details are masked before sending" : "Private details are NOT masked";
        }

        _bannerDot.SetResourceReference(Shape.FillProperty, dotKey);
        _bannerTitle.Text = title;
        _bannerSubChipHost.Child = DialogChrome.Chip(sub, "muted", mono: true);
    }

    private void RenderRail()
    {
        _railPanel.Children.Clear();
        var eb = DialogChrome.Eyebrow("Set up", 2, 8);
        eb.Margin = new Thickness(6, 2, 6, 8);
        _railPanel.Children.Add(eb);

        int activeFilters = System.Numerics.BitOperations.PopCount((uint)_mask);
        string provName = _selectedProvider switch
        {
            AiProviderKind.LocalOllama => "On this computer (Ollama)",
            AiProviderKind.Gemini => "Google Gemini",
            AiProviderKind.OpenAiCompatible => "OpenAI or compatible",
            _ => "None"
        };

        var stages = new (int Idx, string Title, string Sub, string Dot)[]
        {
            (0, "1. What the AI may see", $"{activeFilters} of 5 kinds masked", activeFilters > 0 ? "success" : "warn"),
            (1, "2. AI inside this app", provName, _testBadgeVariant == "success" ? "success" : "info"),
            (2, "3. Claude, Cursor, VS Code", _mcpHttpEnabled ? $"{LoopbackIp}:{_mcpHttpPort}" : "They start it themselves", _verifiedToolsCount == McpTools.Length ? "success" : "accent")
        };

        foreach (var s in stages)
        {
            bool active = _stageIndex == s.Idx;
            var dock = new DockPanel();
            var dot = DialogChrome.StatusDot(_masterEnabled ? s.Dot : "muted", 6);
            DockPanel.SetDock(dot, Dock.Right);
            dock.Children.Add(dot);

            var txt = new StackPanel();
            var t1 = new TextBlock { Text = s.Title, FontSize = 12, FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium };
            t1.SetResourceReference(TextBlock.ForegroundProperty, active ? "KoraKagazInkBrush" : "KoraKagazInk2Brush");
            var t2 = new TextBlock { Text = s.Sub, FontSize = 10.5, Margin = new Thickness(0, 1, 0, 0) };
            t2.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk3Brush");
            txt.Children.Add(t1); txt.Children.Add(t2);
            dock.Children.Add(txt);

            var card = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 9, 10, 9),
                Margin = new Thickness(0, 0, 0, 4),
                Cursor = Cursors.Hand,
                Child = dock
            };
            card.SetResourceReference(Border.BackgroundProperty, active ? "KoraKagazSurfaceBrush" : "KoraKagazChromeBrush");
            card.SetResourceReference(Border.BorderBrushProperty, active ? "KoraKagazBorderBrush" : "KoraKagazChromeBrush");
            int target = s.Idx;
            DialogChrome.ClickableByKeyboard(card, s.Title, () => { _stageIndex = target; RenderStudio(); });
            _railPanel.Children.Add(card);
        }

        // Safety Guarantee Card
        var safetySp = new StackPanel();
        safetySp.Children.Add(DialogChrome.Eyebrow("Your files", 0, 3));
        var safetyTxt = new TextBlock
        {
            Text = "An AI can read and propose. It can never save or change your PDF.",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        };
        safetyTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        safetySp.Children.Add(safetyTxt);

        var safetyCard = new Border
        {
            Margin = new Thickness(0, 22, 0, 0),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Child = safetySp
        };
        safetyCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        safetyCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        _railPanel.Children.Add(safetyCard);
    }

    private void RenderMainStage()
    {
        _mainPanel.Children.Clear();
        if (_stageIndex == 0) RenderFirewallStage();
        else if (_stageIndex == 1) RenderProviderStage();
        else RenderMcpStage();
    }

    private void RenderFirewallStage()
    {
        var headDock = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var hStack = new StackPanel();
        var h1 = new TextBlock { Text = "What the AI may see", FontSize = 14.5, FontWeight = FontWeights.Bold };
        h1.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        var h2 = new TextBlock { Text = "Private details are replaced on this computer, before any text goes to an AI. The answers are filled in again with the real values here.", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        h2.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        hStack.Children.Add(h1); hStack.Children.Add(h2);
        headDock.Children.Add(hStack);
        _mainPanel.Children.Add(headDock);

        _mainPanel.Children.Add(DialogChrome.Eyebrow("Mask these", 0, 6));
        var chipWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        void AddFilterChip(string label, bool isOn, Action toggle)
        {
            var tb = new TextBlock { Text = $"{(isOn ? "✓" : "+")}  {label}", FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            tb.SetResourceReference(TextBlock.ForegroundProperty, isOn ? "KoraKagazSuccessBrush" : "KoraKagazInk2Brush");
            var bd = new Border
            {
                CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 6),
                Cursor = Cursors.Hand, Child = tb
            };
            bd.SetResourceReference(Border.BackgroundProperty, isOn ? "KoraKagazSuccessSoftBrush" : "KoraKagazSurfaceElevBrush");
            bd.SetResourceReference(Border.BorderBrushProperty, isOn ? "KoraKagazSuccessBorderBrush" : "KoraKagazBorderStrongBrush");
            DialogChrome.ClickableByKeyboard(bd, label, () => { toggle(); RenderStudio(); });
            chipWrap.Children.Add(bd);
        }
        foreach (var (label, kind) in new[]
        {
            ("Names", AiMaskKinds.Names), ("PAN, Aadhaar, tax numbers", AiMaskKinds.GovernmentIds), ("Bank accounts, cards", AiMaskKinds.Bank),
            ("Email, phone", AiMaskKinds.Contact), ("Addresses", AiMaskKinds.Addresses)
        })
            AddFilterChip(label, _mask.HasFlag(kind), () => _mask ^= kind);
        _mainPanel.Children.Add(chipWrap);
        var pictures = DialogChrome.ToggleSwitchRow("Let the AI ask for pictures of pages", _allowPictures, on => _allowPictures = on, out _);
        pictures.ToolTip = "Private text is covered in the picture. Faces, signatures and handwriting are not recognised and stay visible.";
        pictures.Margin = new Thickness(0, 0, 0, 2);
        _mainPanel.Children.Add(pictures);
        var pictureNote = new TextBlock { Text = "Faces, signatures and handwriting cannot be covered and stay visible.", FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        pictureNote.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        _mainPanel.Children.Add(pictureNote);

        // Live Raw vs Masked Simulator
        var simGrid = new Grid();
        simGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        simGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        simGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Inline TokenRun(bool masked, string raw, string mask)
        {
            var tb = new TextBlock { Text = masked ? mask : raw, FontSize = 10.8, FontWeight = FontWeights.SemiBold };
            if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf) tb.FontFamily = mf;
            tb.SetResourceReference(TextBlock.ForegroundProperty, masked ? "KoraKagazSuccessBrush" : "KoraKagazWarnBrush");
            var pill = new Border
            {
                CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1),
                Padding = new Thickness(4, 0, 4, 0), Margin = new Thickness(1, 0, 1, -2),
                Child = tb
            };
            pill.SetResourceReference(Border.BackgroundProperty, masked ? "KoraKagazSuccessSoftBrush" : "KoraKagazWarnSoftBrush");
            pill.SetResourceReference(Border.BorderBrushProperty, masked ? "KoraKagazSuccessBorderBrush" : "KoraKagazWarnBorderBrush");
            return new InlineUIContainer(pill);
        }

        Border BuildSimPane(string eyebrow, bool applyMask)
        {
            var sp = new StackPanel();
            sp.Children.Add(DialogChrome.Eyebrow(eyebrow, 0, 5));
            var tb = new TextBlock { FontSize = 11.8, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            tb.Inlines.Add(new Run("Prepared for "));
            tb.Inlines.Add(TokenRun(applyMask && _mask.HasFlag(AiMaskKinds.Names), "Elena Vance", "[NAME_1]"));
            tb.Inlines.Add(new Run(" (ID "));
            tb.Inlines.Add(TokenRun(applyMask && _mask.HasFlag(AiMaskKinds.GovernmentIds), "ID-8492-XK", "[GOV_ID_1]"));
            tb.Inlines.Add(new Run("), billing account "));
            tb.Inlines.Add(TokenRun(applyMask && _mask.HasFlag(AiMaskKinds.Bank), "4532-8910-4421", "[ACCOUNT_1]"));
            tb.Inlines.Add(new Run(". Contact: "));
            tb.Inlines.Add(TokenRun(applyMask && _mask.HasFlag(AiMaskKinds.Contact), "elena.vance@northstar.io", "[EMAIL_1]"));
            tb.Inlines.Add(new Run(" / "));
            tb.Inlines.Add(TokenRun(applyMask && _mask.HasFlag(AiMaskKinds.Contact), "+1-415-555-0194", "[PHONE_1]"));
            tb.Inlines.Add(new Run(", "));
            tb.Inlines.Add(TokenRun(applyMask && _mask.HasFlag(AiMaskKinds.Addresses), "742 Evergreen Terrace, Suite 4B", "[ADDRESS_1]"));
            tb.Inlines.Add(new Run(". Contract renewal approved for Q4."));
            sp.Children.Add(tb);

            var bd = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(12, 10, 12, 10), Child = sp };
            bd.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
            bd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            return bd;
        }

        var rawPane = BuildSimPane("Example: your document", applyMask: false);
        var maskPane = BuildSimPane("What the AI gets", applyMask: true);
        Grid.SetColumn(rawPane, 0); Grid.SetColumn(maskPane, 2);
        simGrid.Children.Add(rawPane); simGrid.Children.Add(maskPane);

        var simWrap = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(11), Margin = new Thickness(0, 0, 0, 12), Child = simGrid };
        simWrap.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        simWrap.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        _mainPanel.Children.Add(simWrap);

        _mainPanel.Children.Add(DialogChrome.ToggleSwitchRow("Mask private details in every new chat", _alwaysRedactDefault, on => _alwaysRedactDefault = on, out _));

        _mainPanel.Children.Add(DialogChrome.FieldLabel("Also mask these words (separate them with commas)", 4));
        var kwBox = new TextBox { Text = _extraKeywordsCsv, Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
        System.Windows.Automation.AutomationProperties.SetName(kwBox, "Also mask these words");
        kwBox.TextChanged += (_, _) => _extraKeywordsCsv = kwBox.Text;
        _mainPanel.Children.Add(kwBox);
    }

    private void RenderProviderStage()
    {
        var h1 = new TextBlock { Text = "AI inside this app", FontSize = 14.5, FontWeight = FontWeights.Bold };
        h1.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        var h2 = new TextBlock { Text = "Used for questions about a PDF, translation, checks and tables.", FontSize = 11.5, Margin = new Thickness(0, 2, 0, 14) };
        h2.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        _mainPanel.Children.Add(h1);
        _mainPanel.Children.Add(h2);

        var rbOllama = new RadioButton { GroupName = "AiProvGrp", IsChecked = _selectedProvider == AiProviderKind.LocalOllama };
        var rbGemini = new RadioButton { GroupName = "AiProvGrp", IsChecked = _selectedProvider == AiProviderKind.Gemini };
        var rbOpenAi = new RadioButton { GroupName = "AiProvGrp", IsChecked = _selectedProvider == AiProviderKind.OpenAiCompatible };

        rbOllama.Checked += (_, _) =>
        {
            UseProvider(AiProviderKind.LocalOllama, "qwen2.5:7b-instruct");
            if (!_endpointUrl.Contains("11434")) _endpointUrl = BuildLoopbackUrl(11434, "/v1/chat/completions");
            _testBadgeText = "Not tested yet"; _testBadgeVariant = "muted";
            RenderStudio();
        };
        rbGemini.Checked += (_, _) =>
        {
            UseProvider(AiProviderKind.Gemini, "gemini-2.5-flash");
            _testBadgeText = "Not tested yet"; _testBadgeVariant = "muted";
            RenderStudio();
        };
        rbOpenAi.Checked += (_, _) =>
        {
            UseProvider(AiProviderKind.OpenAiCompatible, "gpt-4o-mini");
            if (_endpointUrl.Contains("11434")) _endpointUrl = "https://api.openai.com/v1/chat/completions";
            _testBadgeText = "Not tested yet"; _testBadgeVariant = "muted";
            RenderStudio();
        };

        _mainPanel.Children.Add(DialogChrome.OptionTile(rbOllama, "On this computer (Ollama)",
            "Nothing leaves this computer. Needs the free Ollama program and a downloaded model.",
            rightBadge: DialogChrome.Chip("Recommended", "success")));
        _mainPanel.Children.Add(DialogChrome.OptionTile(rbGemini, "Google Gemini",
            "Needs your own key. Text goes to Google, masked as set in step 1.",
            rightBadge: DialogChrome.Chip("Internet", "muted")));
        _mainPanel.Children.Add(DialogChrome.OptionTile(rbOpenAi, "OpenAI or a compatible service",
            "Needs your own key. Text goes to the address you enter, masked as set in step 1.",
            rightBadge: DialogChrome.Chip("Internet", "muted"), bottomMargin: 14));

        var cfgStack = new StackPanel();
        var pair = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        FontFamily? mono = Application.Current?.TryFindResource("AtelierCodeFont") as FontFamily;

        var leftCol = new StackPanel();
        if (_selectedProvider == AiProviderKind.Gemini)
        {
            leftCol.Children.Add(DialogChrome.FieldLabel("Model"));
            var mBox = new TextBox { Text = _modelName, Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
            if (mono is not null) mBox.FontFamily = mono;
            mBox.TextChanged += (_, _) => _modelName = mBox.Text;
            leftCol.Children.Add(mBox);
        }
        else
        {
            leftCol.Children.Add(DialogChrome.FieldLabel(_selectedProvider == AiProviderKind.LocalOllama ? "Address of Ollama" : "Address"));
            var epBox = new TextBox { Text = _endpointUrl, Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
            if (mono is not null) epBox.FontFamily = mono;
            epBox.TextChanged += (_, _) => _endpointUrl = epBox.Text;
            leftCol.Children.Add(epBox);
        }
        Grid.SetColumn(leftCol, 0);
        pair.Children.Add(leftCol);

        var rightCol = new StackPanel();
        if (_selectedProvider == AiProviderKind.LocalOllama)
        {
            rightCol.Children.Add(DialogChrome.FieldLabel("Model"));
            var mBox = new TextBox { Text = _modelName, Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
            if (mono is not null) mBox.FontFamily = mono;
            mBox.TextChanged += (_, _) => _modelName = mBox.Text;
            rightCol.Children.Add(mBox);
        }
        else
        {
            rightCol.Children.Add(DialogChrome.FieldLabel("Key (stored encrypted)"));
            var keyDock = new DockPanel();
            var eyeBtn = new Button { Width = 30, Height = 30, Margin = new Thickness(5, 0, 0, 0), ToolTip = "Show or hide the key", Content = AtelierIcons.Create("eye", 14, "KoraKagazInk2Brush") };
            if (Application.Current?.TryFindResource("AtelierBtn") is Style bs) eyeBtn.Style = bs;
            eyeBtn.Click += (_, _) => { _showApiKey = !_showApiKey; RenderStudio(); };
            DockPanel.SetDock(eyeBtn, Dock.Right);
            keyDock.Children.Add(eyeBtn);

            if (_showApiKey)
            {
                var kTxt = new TextBox { Text = _apiKeyPlain, Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
                if (mono is not null) kTxt.FontFamily = mono;
                kTxt.TextChanged += (_, _) => _apiKeyPlain = kTxt.Text;
                keyDock.Children.Add(kTxt);
            }
            else
            {
                var kPwd = new PasswordBox { Password = _apiKeyPlain, Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
                kPwd.PasswordChanged += (_, _) => _apiKeyPlain = kPwd.Password;
                keyDock.Children.Add(kPwd);
            }
            rightCol.Children.Add(keyDock);
        }
        Grid.SetColumn(rightCol, 2);
        pair.Children.Add(rightCol);
        cfgStack.Children.Add(pair);

        if (_selectedProvider == AiProviderKind.OpenAiCompatible)
        {
            cfgStack.Children.Add(DialogChrome.FieldLabel("Model"));
            var mBox = new TextBox { Text = _modelName, Height = 30, Padding = new Thickness(10, 4, 10, 4), FontSize = 12, Margin = new Thickness(0, 0, 0, 10) };
            if (mono is not null) mBox.FontFamily = mono;
            mBox.TextChanged += (_, _) => _modelName = mBox.Text;
            cfgStack.Children.Add(mBox);
        }

        var testDock = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 2, 0, 0) };
        var testBtn = DialogChrome.PrimaryButton("Test Connection", async (_, _) => await RunConnectionTestAsync(), isDefault: false);
        testBtn.Height = 26;
        testBtn.Padding = new Thickness(11, 0, 11, 0);
        testBtn.FontSize = 11.5;
        DockPanel.SetDock(testBtn, Dock.Right);
        testDock.Children.Add(testBtn);
        var testChip = DialogChrome.Chip(_testBadgeText, _testBadgeVariant, mono: true);
        DockPanel.SetDock(testChip, Dock.Left);
        testDock.Children.Add(testChip);
        cfgStack.Children.Add(testDock);

        var cfgCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(14, 12, 14, 12), Child = cfgStack };
        cfgCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazChromeBrush");
        cfgCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        _mainPanel.Children.Add(cfgCard);
    }

    private async Task RunConnectionTestAsync()
    {
        _masterEnabled = true;
        _masterSwitch.IsChecked = true;
        _testBadgeText = "Checking connection...";
        _testBadgeVariant = "info";
        RenderStudio();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            AiConnectionSettings probe = BuildCurrentSettings();
            if (!AiClientService.CanExecuteAi(probe, out string reason))
            {
                _testBadgeText = reason;
                _testBadgeVariant = "warn";
            }
            else
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                string reply = await AiClientService.CompleteAsync(probe, new AiChatRequest("Reply with OK.", "Ping", 16), cts.Token);
                sw.Stop();
                _testBadgeText = string.IsNullOrWhiteSpace(reply) ? $"Connected · {sw.ElapsedMilliseconds}ms" : $"Connected · {sw.ElapsedMilliseconds}ms · Ready";
                _testBadgeVariant = "success";
            }
        }
        catch (Exception ex)
        {
            _testBadgeText = $"Error: {ex.Plain()}";
            _testBadgeVariant = "accent";
        }
        RenderStudio();
    }

    /// <summary>The text for the settings file of the other program. VS Code calls its list "servers", the others "mcpServers".</summary>
    internal static string ConnectorText(string client, bool http, string url, string token, string exe)
    {
        bool code = client == "vscode";
        var entry = new Dictionary<string, object>();
        if (code) entry["type"] = http ? "http" : "stdio";
        if (http)
        {
            entry["url"] = url;
            entry["headers"] = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" };
        }
        else
        {
            entry["command"] = exe;
            entry["args"] = new[] { "--mcp-server" };
        }
        return JsonSerializer.Serialize(new Dictionary<string, object> { [code ? "servers" : "mcpServers"] = new Dictionary<string, object> { ["korakagaz"] = entry } },
            new JsonSerializerOptions { WriteIndented = true });
    }

    private void RenderMcpStage()
    {
        FontFamily? mono = Application.Current?.TryFindResource("AtelierCodeFont") as FontFamily;

        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var clientSeg = BuildSegmentedBar(
            [("Claude Desktop", "claude"), ("Cursor", "cursor"), ("VS Code", "vscode"), ("Custom", "custom")],
            _mcpClient,
            val => { _mcpClient = val; RenderStudio(); });
        DockPanel.SetDock(clientSeg, Dock.Right);
        topDock.Children.Add(clientSeg);

        var hStack = new StackPanel();
        var h1 = new TextBlock { Text = "Use your PDFs in Claude, Cursor or VS Code", FontSize = 14.5, FontWeight = FontWeights.Bold };
        h1.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        var h2 = new TextBlock { Text = "They can then read PDFs through this app, masked as set in step 1.", FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0) };
        h2.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        hStack.Children.Add(h1); hStack.Children.Add(h2);
        topDock.Children.Add(hStack);
        _mainPanel.Children.Add(topDock);

        var trDock = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        string cfgPath = _mcpClient switch
        {
            "cursor" => @"%USERPROFILE%\.cursor\mcp.json",
            "vscode" => @".vscode\mcp.json (Workspace)",
            "custom" => "The MCP settings of your program",
            _ => @"%APPDATA%\Claude\claude_desktop_config.json"
        };
        var pathTb = new TextBlock { Text = cfgPath, FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center };
        if (mono is not null) pathTb.FontFamily = mono;
        pathTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        DockPanel.SetDock(pathTb, Dock.Right);
        trDock.Children.Add(pathTb);

        var trSeg = BuildSegmentedBar(
            [("Starts by itself (recommended)", "stdio"), ("Over a local address", "http")],
            _mcpHttpEnabled ? "http" : "stdio",
            val => { _mcpHttpEnabled = val == "http"; RenderStudio(); });
        if (_mcpClient == "claude") trSeg.Visibility = Visibility.Hidden; // Claude Desktop only starts programs, it takes no address here
        trDock.Children.Add(trSeg);
        _mainPanel.Children.Add(trDock);

        string mcpUrl = BuildLoopbackUrl(_mcpHttpPort, "/mcp");
        bool http = _mcpHttpEnabled && _mcpClient != "claude";

        if (http)
        {
            var httpPair = new Grid();
            httpPair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            httpPair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            httpPair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var c1 = new StackPanel();
            c1.Children.Add(DialogChrome.FieldLabel("Address"));
            var addrBox = new TextBox { Text = mcpUrl, IsReadOnly = true, Height = 28, FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3) };
            if (mono is not null) addrBox.FontFamily = mono;
            c1.Children.Add(addrBox);
            Grid.SetColumn(c1, 0);

            var c2 = new StackPanel();
            c2.Children.Add(DialogChrome.FieldLabel($"Access token ({(_mcpHttpRunning ? "running" : "starts when you save")})"));
            var tokDock = new DockPanel();
            var revBtn = DialogChrome.SmallButton(_showToken ? "Hide" : "Reveal", (_, _) => { _showToken = !_showToken; RenderStudio(); });
            revBtn.Margin = new Thickness(5, 0, 0, 0);
            DockPanel.SetDock(revBtn, Dock.Right);
            tokDock.Children.Add(revBtn);
            var tokBox = new TextBox { Text = _showToken ? _sessionToken : "kk_mcp_••••••••••••••••", IsReadOnly = true, Height = 28, FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3) };
            if (mono is not null) tokBox.FontFamily = mono;
            tokDock.Children.Add(tokBox);
            c2.Children.Add(tokDock);
            Grid.SetColumn(c2, 2);

            httpPair.Children.Add(c1); httpPair.Children.Add(c2);
            var httpCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 9, 12, 10), Margin = new Thickness(0, 0, 0, 10), Child = httpPair };
            httpCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazChromeBrush");
            httpCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            _mainPanel.Children.Add(httpCard);
        }

        string exePath = Environment.ProcessPath ?? @"C:\Program Files\KoraKagaz\KoraKagaz.exe";
        string rawJson = ConnectorText(_mcpClient, http, mcpUrl, _sessionToken, exePath);

        // 3-Step Setup Strip
        var stepsGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        stepsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stepsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        stepsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stepsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        stepsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Border MakeStep(string stepNum, string title, UIElement bottomEl)
        {
            var sp = new StackPanel();
            sp.Children.Add(DialogChrome.Eyebrow(stepNum, 0, 2));
            var t = new TextBlock { Text = title, FontSize = 11.8, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 5) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            sp.Children.Add(t);
            sp.Children.Add(bottomEl);
            var bd = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(11, 9, 11, 9), Child = sp };
            bd.SetResourceReference(Border.BackgroundProperty, "KoraKagazChromeBrush");
            bd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            return bd;
        }

        var st1Txt = new TextBlock { Text = _masterEnabled ? "It is on" : "Use the switch at the top right", FontSize = 10.8 };
        st1Txt.SetResourceReference(TextBlock.ForegroundProperty, _masterEnabled ? "KoraKagazSuccessBrush" : "KoraKagazInk2Brush");

        Button copyJsonBtn = null!;
        copyJsonBtn = DialogChrome.PrimaryButton("Copy", (_, _) =>
        {
            try { Outside.Copy(rawJson); copyJsonBtn.Content = "Copied"; }
            catch (Exception ex)
            {
                AppLogger.Warn("AI", "Copy MCP JSON to clipboard failed", ex.Message);
                copyJsonBtn.Content = "Not copied, try again";
            }
        }, isDefault: false);
        copyJsonBtn.Height = 25; copyJsonBtn.FontSize = 11; copyJsonBtn.HorizontalAlignment = HorizontalAlignment.Left;

        var hsBtn = DialogChrome.SmallButton(
            _handshakeRunning ? "Testing..." : _verifiedToolsCount == McpTools.Length ? "✓ Works" : "Test",
            (_, _) => _ = RunMcpHandshakeAsync());
        hsBtn.Height = 25; hsBtn.HorizontalAlignment = HorizontalAlignment.Left;

        var s1 = MakeStep("Step 1", "Switch it on", st1Txt); Grid.SetColumn(s1, 0);
        var s2 = MakeStep("Step 2", "Copy this into the file named above", copyJsonBtn); Grid.SetColumn(s2, 2);
        var s3 = MakeStep("Step 3", "Test the connection", hsBtn); Grid.SetColumn(s3, 4);
        stepsGrid.Children.Add(s1); stepsGrid.Children.Add(s2); stepsGrid.Children.Add(s3);
        _mainPanel.Children.Add(stepsGrid);

        // JSON Config Box
        var codeBox = new TextBox
        {
            Text = rawJson,
            IsReadOnly = true,
            FontSize = 11,
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 12),
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        if (mono is not null) codeBox.FontFamily = mono;
        codeBox.SetResourceReference(TextBox.BackgroundProperty, "KoraKagazChromeBrush");
        codeBox.SetResourceReference(TextBox.BorderBrushProperty, "KoraKagazBorderStrongBrush");
        _mainPanel.Children.Add(codeBox);

        // Exposed MCP Capabilities Grid
        var capDock = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var verLbl = new TextBlock
        {
            Text = _verifiedToolsCount > 0 ? $"{_verifiedToolsCount} of {McpTools.Length} answered" : _handshakeNote,
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (mono is not null) verLbl.FontFamily = mono;
        verLbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazSuccessBrush");
        DockPanel.SetDock(verLbl, Dock.Right);
        capDock.Children.Add(verLbl);
        capDock.Children.Add(DialogChrome.Eyebrow("What they can do", 0, 0));
        _mainPanel.Children.Add(capDock);

        var toolsGrid = new UniformGrid { Columns = 2 };
        for (int i = 0; i < McpTools.Length; i++)
        {
            var tool = McpTools[i];
            bool ver = _verifiedTools.Contains(tool.Name);
            var dock = new DockPanel();
            var chip = DialogChrome.Chip(tool.Safety, tool.Safety == "Reads" ? "success" : "warn");
            DockPanel.SetDock(chip, Dock.Right);
            dock.Children.Add(chip);

            var sp = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            var nt = new TextBlock { Text = (ver ? "✓ " : "") + tool.Name, FontSize = 11, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
            if (mono is not null) nt.FontFamily = mono;
            nt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            var dt = new TextBlock { Text = tool.Desc, FontSize = 10.4, TextTrimming = TextTrimming.CharacterEllipsis };
            dt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            sp.Children.Add(nt); sp.Children.Add(dt);
            dock.Children.Add(sp);

            var card = new Border
            {
                CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(i % 2 == 0 ? 0 : 3, 0, i % 2 == 0 ? 3 : 0, 6),
                Child = dock
            };
            card.SetResourceReference(Border.BackgroundProperty, ver ? "KoraKagazSuccessSoftBrush" : "KoraKagazSurfaceElevBrush");
            card.SetResourceReference(Border.BorderBrushProperty, ver ? "KoraKagazSuccessBorderBrush" : "KoraKagazBorderBrush");
            toolsGrid.Children.Add(card);
        }
        _mainPanel.Children.Add(toolsGrid);
    }

    /// <summary>Really asks the connector for its tools and calls each one on a sample document.</summary>
    internal async Task RunMcpHandshakeAsync()
    {
        if (_handshakeRunning) return;
        _masterEnabled = true;
        _masterSwitch.IsChecked = true;
        _handshakeRunning = true;
        _verifiedTools = [];
        _handshakeNote = "Testing...";
        RenderStudio();
        try
        {
            _verifiedTools = await KoraKagazMcpServer.VerifyToolsAsync();
            if (_verifiedTools.Count == 0) _handshakeNote = "The connector did not answer";
        }
        catch (Exception ex)
        {
            AppLogger.Error("MCP", "Connection test failed", ex);
            _handshakeNote = "Test failed, details are in the log";
        }
        _handshakeRunning = false;
        RenderStudio();
    }

    internal int VerifiedToolCount => _verifiedTools.Count;

    private static Border BuildSegmentedBar(IReadOnlyList<(string Label, string Key)> items, string selectedKey, Action<string> onPick)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        Style? segStyle = Application.Current?.TryFindResource("AtelierSegBtn") as Style;
        foreach (var it in items)
        {
            string k = it.Key;
            var btn = new ToggleButton { Content = it.Label, IsChecked = k == selectedKey, Padding = new Thickness(9, 4, 9, 4) };
            if (segStyle is not null) btn.Style = segStyle;
            btn.Click += (_, _) => onPick(k);
            sp.Children.Add(btn);
        }
        var bd = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(2), Child = sp };
        bd.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        bd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        return bd;
    }
}
