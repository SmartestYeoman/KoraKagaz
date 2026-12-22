using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using PasswordBox = System.Windows.Controls.PasswordBox;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

/// <summary>
/// Opt-In AI Provider, Dual-View Privacy Firewall Policy &amp; Local Loopback MCP Server Configuration Dialog.
/// </summary>
public sealed class AiSettingsDialog : FluentWindow
{
    private readonly ComboBox _providerCombo;
    private readonly TextBox _endpointBox;
    private readonly TextBox _modelBox;
    private readonly PasswordBox _apiKeyBox;
    private readonly CheckBox _chkAlwaysRedact;
    private readonly TextBox _pageScopeBox;
    private readonly TextBox _extraKeywordsBox;
    private readonly CheckBox _chkRead;
    private readonly CheckBox _chkSearch;
    private readonly CheckBox _chkTables;
    private readonly CheckBox _chkReconcile;
    private readonly CheckBox _chkStageRedact;
    private readonly CheckBox _chkMcpHttp;
    private readonly TextBox _mcpPortBox;
    private readonly TextBlock _mcpStatusText;
    private readonly string _mcpToken;

    public AiConnectionSettings ResultSettings { get; private set; }

    public AiSettingsDialog(AiConnectionSettings current, string mcpBearerToken, bool mcpCurrentlyRunning)
    {
        ResultSettings = current;
        _mcpToken = mcpBearerToken;

        Grid body = DialogChrome.CreateShell(this, "AI Assistant, Privacy Firewall & MCP Server", 680, 630, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 6, 0) };
        var stack = new StackPanel();

        var banner = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 12),
            BorderBrush = new SolidColorBrush(Color.FromRgb(22, 163, 74))
        };
        banner.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        banner.Child = new TextBlock
        {
            Text = "Privacy-First Opt-In Architecture: Zero AI code or network traffic runs unless you connect a provider or start the local MCP server. API keys are encrypted locally using Windows DPAPI.",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        stack.Children.Add(banner);

        stack.Children.Add(DialogChrome.SectionLabel("1. AI Provider Connection (Opt-In):"));
        _providerCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        _providerCombo.Items.Add("Disabled — 100% Offline Only (Default)");
        _providerCombo.Items.Add("Local Ollama (127.0.0.1 — 100% Private Local AI)");
        _providerCombo.Items.Add("OpenAI-Compatible API (OpenAI / Groq / OpenRouter / LM Studio)");
        _providerCombo.Items.Add("Google Gemini API (generativelanguage.googleapis.com)");
        _providerCombo.Items.Add("MCP Server Only (Drive KoraKagaz from External AI Client)");
        _providerCombo.SelectedIndex = Math.Clamp((int)current.Provider, 0, 4);
        stack.Children.Add(_providerCombo);

        var epGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        epGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
        epGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        epGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        var epStack = new StackPanel();
        epStack.Children.Add(new TextBlock { Text = "Endpoint URL:", FontSize = 11.5, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 3) });
        _endpointBox = new TextBox { Text = current.EndpointUrl, FontSize = 12 };
        epStack.Children.Add(_endpointBox);
        Grid.SetColumn(epStack, 0);
        epGrid.Children.Add(epStack);

        var mdlStack = new StackPanel();
        mdlStack.Children.Add(new TextBlock { Text = "Model Name:", FontSize = 11.5, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 3) });
        _modelBox = new TextBox { Text = current.ModelName, FontSize = 12 };
        mdlStack.Children.Add(_modelBox);
        Grid.SetColumn(mdlStack, 2);
        epGrid.Children.Add(mdlStack);
        stack.Children.Add(epGrid);

        stack.Children.Add(new TextBlock { Text = "API Key (encrypted locally via Windows DPAPI — optional for Local Ollama):", FontSize = 11.5, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 3) });
        _apiKeyBox = new PasswordBox { Password = current.ApiKeyPlain ?? string.Empty, FontSize = 12, Margin = new Thickness(0, 0, 0, 12) };
        stack.Children.Add(_apiKeyBox);

        _providerCombo.SelectionChanged += (_, _) =>
        {
            if (_providerCombo.SelectedIndex == 1 && !_endpointBox.Text.Contains("11434", StringComparison.Ordinal))
            {
                _endpointBox.Text = "http://127.0.0.1:11434/v1/chat/completions";
                if (string.IsNullOrWhiteSpace(_modelBox.Text) || _modelBox.Text.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
                    _modelBox.Text = "llama3.1";
            }
            else if (_providerCombo.SelectedIndex == 2 && _endpointBox.Text.Contains("11434", StringComparison.Ordinal))
            {
                _endpointBox.Text = "https://api.openai.com/v1/chat/completions";
                _modelBox.Text = "gpt-4o-mini";
            }
            else if (_providerCombo.SelectedIndex == 3)
            {
                _endpointBox.Text = "https://generativelanguage.googleapis.com";
                if (string.IsNullOrWhiteSpace(_modelBox.Text) || !_modelBox.Text.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
                    _modelBox.Text = "gemini-2.5-flash";
            }
        };

        stack.Children.Add(DialogChrome.SectionLabel("2. Dual-View Privacy Firewall & Granular Permissions:"));
        _chkAlwaysRedact = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "Always protect client PII (you see unredacted PDF; AI/MCP receives [PAN_1], [NAME_1] placeholders)",
                TextWrapping = TextWrapping.Wrap
            },
            IsChecked = current.AlwaysRedactDefault,
            Margin = new Thickness(0, 0, 0, 8)
        };
        stack.Children.Add(_chkAlwaysRedact);

        var scopeGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        scopeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        scopeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        scopeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });

        var psStack = new StackPanel();
        psStack.Children.Add(new TextBlock { Text = "Allowed Pages (All / Current / 1-5):", FontSize = 11.5, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 3) });
        _pageScopeBox = new TextBox { Text = current.DefaultPageScope, FontSize = 12 };
        psStack.Children.Add(_pageScopeBox);
        Grid.SetColumn(psStack, 0);
        scopeGrid.Children.Add(psStack);

        var kwStack = new StackPanel();
        kwStack.Children.Add(new TextBlock { Text = "Extra Confidential Terms to Redact (comma-separated):", FontSize = 11.5, Opacity = 0.8, Margin = new Thickness(0, 0, 0, 3) });
        _extraKeywordsBox = new TextBox { Text = current.ExtraSensitiveKeywordsCsv, FontSize = 12 };
        kwStack.Children.Add(_extraKeywordsBox);
        Grid.SetColumn(kwStack, 2);
        scopeGrid.Children.Add(kwStack);
        stack.Children.Add(scopeGrid);

        var permsPanel = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        _chkRead = new CheckBox { Content = "Read Pages", IsChecked = (current.DefaultAllowedTools & AiToolPermission.ReadPages) != 0, Margin = new Thickness(0, 0, 14, 4) };
        _chkSearch = new CheckBox { Content = "Search PDF", IsChecked = (current.DefaultAllowedTools & AiToolPermission.Search) != 0, Margin = new Thickness(0, 0, 14, 4) };
        _chkTables = new CheckBox { Content = "Extract Tables", IsChecked = (current.DefaultAllowedTools & AiToolPermission.ExtractTables) != 0, Margin = new Thickness(0, 0, 14, 4) };
        _chkReconcile = new CheckBox { Content = "Reconcile Files", IsChecked = (current.DefaultAllowedTools & AiToolPermission.Reconcile) != 0, Margin = new Thickness(0, 0, 14, 4) };
        _chkStageRedact = new CheckBox { Content = "Stage Redaction Boxes", IsChecked = (current.DefaultAllowedTools & AiToolPermission.StageRedactions) != 0, Margin = new Thickness(0, 0, 14, 4) };
        permsPanel.Children.Add(_chkRead);
        permsPanel.Children.Add(_chkSearch);
        permsPanel.Children.Add(_chkTables);
        permsPanel.Children.Add(_chkReconcile);
        permsPanel.Children.Add(_chkStageRedact);
        stack.Children.Add(permsPanel);

        stack.Children.Add(DialogChrome.SectionLabel("3. Local Loopback MCP Server (127.0.0.1 Only — JSON-RPC 2.0):"));
        var mcpRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6), LastChildFill = false };
        _chkMcpHttp = new CheckBox { Content = "Enable Local HTTP MCP Server on 127.0.0.1 Port:", IsChecked = current.McpHttpEnabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _mcpPortBox = new TextBox { Text = current.McpHttpPort.ToString(CultureInfo.InvariantCulture), Width = 68, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var copyMcpBtn = new Button { Content = "Copy MCP Client JSON", Padding = new Thickness(10, 4, 10, 4), FontSize = 11.5 };
        copyMcpBtn.Click += (_, _) => CopyMcpConfigJson();
        DockPanel.SetDock(_chkMcpHttp, Dock.Left);
        DockPanel.SetDock(_mcpPortBox, Dock.Left);
        DockPanel.SetDock(copyMcpBtn, Dock.Right);
        mcpRow.Children.Add(_chkMcpHttp);
        mcpRow.Children.Add(_mcpPortBox);
        mcpRow.Children.Add(copyMcpBtn);
        stack.Children.Add(mcpRow);

        _mcpStatusText = new TextBlock
        {
            Text = mcpCurrentlyRunning
                ? $"Status: Listening locally on http://127.0.0.1:{current.McpHttpPort}/mcp/ (Bearer token active) • CLI stdio also supported via: KoraKagaz.exe --mcp-server --pdf <file>"
                : "Status: Stopped (zero open ports) • Headless stdio clients can also launch: KoraKagaz.exe --mcp-server --pdf <file>",
            FontSize = 11.2,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        stack.Children.Add(_mcpStatusText);

        scroll.Content = stack;
        Grid.SetRow(scroll, 0);
        body.Children.Add(scroll);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0) };
        var saveBtn = new Button { Content = "Save AI & MCP Settings", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        saveBtn.Click += (_, _) =>
        {
            AiToolPermission perms = AiToolPermission.None;
            if (_chkRead.IsChecked == true) perms |= AiToolPermission.ReadPages;
            if (_chkSearch.IsChecked == true) perms |= AiToolPermission.Search;
            if (_chkTables.IsChecked == true) perms |= AiToolPermission.ExtractTables;
            if (_chkReconcile.IsChecked == true) perms |= AiToolPermission.Reconcile;
            if (_chkStageRedact.IsChecked == true) perms |= AiToolPermission.StageRedactions;

            int port = int.TryParse(_mcpPortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) ? Math.Clamp(p, 1024, 65535) : 47832;
            ResultSettings = new AiConnectionSettings(
                Provider: (AiProviderKind)Math.Clamp(_providerCombo.SelectedIndex, 0, 4),
                EndpointUrl: _endpointBox.Text.Trim(),
                ModelName: _modelBox.Text.Trim(),
                ApiKeyPlain: _apiKeyBox.Password ?? string.Empty,
                AlwaysRedactDefault: _chkAlwaysRedact.IsChecked == true,
                DefaultPageScope: string.IsNullOrWhiteSpace(_pageScopeBox.Text) ? "All" : _pageScopeBox.Text.Trim(),
                DefaultAllowedTools: perms,
                McpHttpEnabled: _chkMcpHttp.IsChecked == true,
                McpHttpPort: port,
                ExtraSensitiveKeywordsCsv: _extraKeywordsBox.Text.Trim());
            DialogResult = true;
        };
        footer.Children.Add(cancelBtn);
        footer.Children.Add(saveBtn);
        Grid.SetRow(footer, 1);
        body.Children.Add(footer);
    }

    private void CopyMcpConfigJson()
    {
        int port = int.TryParse(_mcpPortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) ? Math.Clamp(p, 1024, 65535) : 47832;
        string exe = Environment.ProcessPath ?? "KoraKagaz.exe";
        var cfg = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["korakagaz-stdio"] = new JsonObject
                {
                    ["command"] = exe,
                    ["args"] = new JsonArray("--mcp-server", "--pdf", "<path-to-your.pdf>")
                },
                ["korakagaz-local-http"] = new JsonObject
                {
                    ["url"] = $"http://127.0.0.1:{port}/mcp/",
                    ["headers"] = new JsonObject
                    {
                        ["Authorization"] = $"Bearer {_mcpToken}"
                    }
                }
            }
        };
        try
        {
            Clipboard.SetText(cfg.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            MessageBox.Show(this, "Copied MCP client JSON configuration (both stdio and authenticated 127.0.0.1 HTTP) to clipboard.", "MCP Config Copied", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Clipboard copy failed: {ex.Message}", "MCP Config", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
