using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace KoraKagaz;

public partial class MainWindow
{
    private bool _aiSidebarVisible;
    private AiConnectionSettings _aiSettings = new();
    private KoraKagazMcpServer? _mcpServer;
    private bool _aiBusy;
    private bool _aiSessionRedact = true;

    internal bool IsAiSidebarVisible => _aiSidebarVisible;

    private void InitializeAiAndMcpSubsystem()
    {
        if (_persistWindowState)
            _aiSettings = AiConfigStore.Load();
        _aiSessionRedact = _aiSettings.AlwaysRedactDefault;

        _mcpServer = new KoraKagazMcpServer(
            getActiveEngine: () => _activeView?.Engine,
            getCurrentPageIndex: () => Math.Max(0, (_activeView?.CurrentPage ?? 1) - 1),
            getPolicy: BuildCurrentAiPolicy,
            onStageRedactions: regions =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosed || _activeView.Engine is null || regions.Count == 0) return;
                    if (_showingHome || _showingOrganizeGrid) SetHomeVisible(false);
                    _activeView.StagePendingRedactions(regions);
                });
            });

        if (_persistWindowState && _aiSettings.McpHttpEnabled)
            TryStartMcpHttpServerSafe();

        SyncAiSidebarState();
    }

    private void ShutdownAiAndMcpSubsystem()
    {
        try { _mcpServer?.Dispose(); } catch (Exception) { /* Best-effort resource teardown */ }
        _mcpServer = null;
    }

    private AiAccessPolicy BuildCurrentAiPolicy()
    {
        string scope = AiScopeCombo?.SelectedIndex switch
        {
            1 => "Current",
            2 => string.IsNullOrWhiteSpace(AiCustomPagesBox?.Text) ? "All" : AiCustomPagesBox.Text.Trim(),
            _ => "All"
        };
        return _aiSettings.BuildPolicy(redactOverride: _aiSessionRedact, pageScopeOverride: scope);
    }

    private void TryStartMcpHttpServerSafe()
    {
        if (_mcpServer is null) return;
        try { _mcpServer.StartLocalHttpServer(_aiSettings.McpHttpPort); }
        catch (Exception ex) { AppLogger.Warn("MCP", "Could not start local HTTP MCP listener", ex.Message); }
    }

    private void AiSidebarToggle_Click(object sender, RoutedEventArgs e)
        => SetAiSidebarVisible(!_aiSidebarVisible);

    private void AiSidebarClose_Click(object sender, RoutedEventArgs e)
        => SetAiSidebarVisible(false);

    internal void SetAiSidebarVisible(bool visible, bool refitAfter = true)
    {
        if (_aiSidebarVisible == visible)
        {
            if (AiSidebarToggle is not null) AiSidebarToggle.IsChecked = visible;
            return;
        }
        _aiSidebarVisible = visible;
        if (visible)
        {
            if (_toolsSidebarVisible) SetToolsSidebarVisible(false, refitAfter: false);
            if (_activeView?.CommentsSidebarOpen == true) _activeView.SetCommentsSidebarVisible(false);
            if (_activeView?.Engine is not null && _aiSessionRedact)
                DocumentOcrIndexService.SchedulePreIndex(_activeView.Engine, Math.Max(0, _activeView.CurrentPage - 1), forcePriority: true);
        }

        if (AiSidebarBorder is not null)
            AiSidebarBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (AiSidebarCol is not null)
            AiSidebarCol.Width = visible ? new GridLength(320) : new GridLength(0);
        if (AiSidebarToggle is not null)
            AiSidebarToggle.IsChecked = visible;

        SyncAiSidebarState();

        if (refitAfter && !_showingHome && !_showingOrganizeGrid)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                PrimaryView.RefitToCurrentLayout();
                if (_splitEnabled) SplitView.RefitToCurrentLayout();
            });
        }
    }

    private void SyncAiSidebarState()
    {
        if (AiConnStatusText is null || AiSendBtn is null || AiTranslateBtn is null || AiAuditFlagsBtn is null || AiExtractExcelBtn is null || AiRedactSuggestBtn is null || AiScopeCombo is null) return;
        bool connected = AiClientService.CanExecuteAi(_aiSettings, out _);
        bool hasDoc = _activeView?.Engine is not null;

        AiConnStatusText.Text = _aiSettings.StatusLabel;
        AiConnDot.Fill = new SolidColorBrush(connected ? Color.FromRgb(22, 163, 74) : Color.FromRgb(148, 163, 184));

        AiPrivacyToggleBtn.Content = _aiSessionRedact ? "🔒 Firewall: Redacted" : "⚠ Full Unredacted";
        AiPrivacyToggleBtn.ToolTip = _aiSessionRedact
            ? "Client PII is replaced with [PAN_1], [NAME_1] before sending to AI while you view the original PDF. Click to toggle."
            : "WARNING: Full unredacted text from permitted pages will be sent to the connected AI. Click to re-enable Privacy Firewall.";

        AiSendBtn.IsEnabled = connected && hasDoc && !_aiBusy;
        AiTranslateBtn.IsEnabled = connected && hasDoc && !_aiBusy;
        AiAuditFlagsBtn.IsEnabled = connected && hasDoc && !_aiBusy;
        AiExtractExcelBtn.IsEnabled = connected && hasDoc && !_aiBusy;
        AiRedactSuggestBtn.IsEnabled = connected && hasDoc && !_aiBusy;

        if (AiCustomPagesBox is not null)
            AiCustomPagesBox.Visibility = AiScopeCombo.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AiConfigure_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AiSettingsDialog(_aiSettings, _mcpServer?.SessionBearerToken ?? string.Empty, _mcpServer?.IsHttpRunning == true) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        _aiSettings = dlg.ResultSettings;
        _aiSessionRedact = _aiSettings.AlwaysRedactDefault;
        if (_persistWindowState) AiConfigStore.Save(_aiSettings);

        if (_aiSettings.McpHttpEnabled)
            TryStartMcpHttpServerSafe();
        else
            _mcpServer?.StopLocalHttpServer();

        SyncAiSidebarState();
    }

    private void AiPrivacyToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_aiSessionRedact)
        {
            MessageBoxResult res = MessageBox.Show(
                this,
                "Switch to Full Unredacted Context for this AI session?\n\nWith the Privacy Firewall disabled, unredacted text from your selected page range will be sent directly to the connected AI model.",
                "Disable AI Privacy Firewall?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes) return;
        }
        _aiSessionRedact = !_aiSessionRedact;
        SyncAiSidebarState();
    }

    private void AiScopeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => SyncAiSidebarState();

    private void AiClearChat_Click(object sender, RoutedEventArgs e)
    {
        AiChatMessagesPanel.Children.Clear();
        AppendAiMessage("System", "Conversation cleared. Your original PDF stays unredacted on screen while the Privacy Firewall guards AI context.", []);
    }

    private void AiPromptBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            AiSend_Click(this, new RoutedEventArgs());
        }
    }

    private async void AiSend_Click(object sender, RoutedEventArgs e)
    {
        string q = AiPromptBox.Text.Trim();
        if (string.IsNullOrEmpty(q) || _aiBusy || _activeView.Engine is null) return;
        AiPromptBox.Clear();
        AppendAiMessage("You", q, []);
        await ExecuteAiSidebarTaskAsync("Thinking...", async (eng, pol, prog, ct) =>
            await AiClientService.AskDocumentAsync(_aiSettings, eng, pol, Math.Max(0, _activeView.CurrentPage - 1), q, prog, ct));
    }

    private async void AiTranslate_Click(object sender, RoutedEventArgs e)
    {
        if (_aiBusy || _activeView.Engine is null) return;
        string lang = "Hindi";
        AppendAiMessage("Action", $"Translate permitted pages to {lang} (layout-preserving Markdown)", []);
        AiFeatureResult? res = await ExecuteAiSidebarTaskAsync($"Translating to {lang}...", async (eng, pol, prog, ct) =>
            await AiClientService.TranslateDocumentAsync(_aiSettings, eng, pol, Math.Max(0, _activeView.CurrentPage - 1), lang, prog, ct));
        if (res is not null)
        {
            MessageBoxResult savePdf = MessageBox.Show(this, "Translation complete in the AI Sidebar. Save translated layout as a new PDF?", "AI Translator", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (savePdf == MessageBoxResult.Yes)
            {
                var sfd = new SaveFileDialog { Filter = "PDF Document (*.pdf)|*.pdf", FileName = Path.GetFileNameWithoutExtension(_activeView.Engine.FileName) + "_Translated.pdf" };
                if (sfd.ShowDialog(this) == true)
                {
                    byte[] pdfBytes = OfficeToPdfService.ConvertMarkdownToPdf(res.ResponseText, "Translated Document");
                    PdfOperations.SaveAtomic(sfd.FileName, pdfBytes);
                    OpenPdfFile(sfd.FileName);
                }
            }
        }
    }

    private async void AiAuditFlags_Click(object sender, RoutedEventArgs e)
    {
        if (_aiBusy || _activeView.Engine is null) return;
        AppendAiMessage("Action", "Run Smart Clause, Date & Red-Flag Audit", []);
        await ExecuteAiSidebarTaskAsync("Auditing document red flags...", async (eng, pol, prog, ct) =>
            await AiClientService.AuditRedFlagsAsync(_aiSettings, eng, pol, Math.Max(0, _activeView.CurrentPage - 1), prog, ct));
    }

    private async void AiExtractExcel_Click(object sender, RoutedEventArgs e)
    {
        if (_aiBusy || _activeView.Engine is null) return;
        var sfd = new SaveFileDialog
        {
            Filter = "Excel Workbook (*.xlsx)|*.xlsx",
            FileName = Path.GetFileNameWithoutExtension(_activeView.Engine.FileName) + "_AI_Extracted.xlsx"
        };
        if (sfd.ShowDialog(this) != true) return;

        string colsInput = string.IsNullOrWhiteSpace(AiPromptBox.Text) ? "Date, Reference, Description, Amount" : AiPromptBox.Text.Trim();
        var cols = colsInput.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        if (cols.Count == 0) cols = ["Date", "Reference", "Description", "Amount"];

        _aiBusy = true;
        SyncAiSidebarState();
        try
        {
            var prog = new Progress<string>(m => { if (!_isClosed) AiConnStatusText.Text = m; });
            var (rows, red) = await AiClientService.ExtractStructuredToExcelAsync(_aiSettings, _activeView.Engine, BuildCurrentAiPolicy(), Math.Max(0, _activeView.CurrentPage - 1), cols, sfd.FileName, true, prog);
            AppendAiMessage("AI Extractor", $"Extracted {rows} structured row(s) to '{Path.GetFileName(sfd.FileName)}' ({red} PII items guarded by firewall).", []);
        }
        catch (Exception ex)
        {
            AppendAiMessage("Error", ex.Message, []);
        }
        finally
        {
            _aiBusy = false;
            SyncAiSidebarState();
        }
    }

    private async void AiRedactSuggest_Click(object sender, RoutedEventArgs e)
    {
        if (_aiBusy || _activeView.Engine is null) return;
        PdfEngine eng = _activeView.Engine;
        AiAccessPolicy pol = BuildCurrentAiPolicy();
        _aiBusy = true;
        SyncAiSidebarState();
        try
        {
            var prog = new Progress<string>(m => { if (!_isClosed) AiConnStatusText.Text = m; });
            var (terms, alreadyRed) = await AiClientService.SuggestContextRedactionsAsync(_aiSettings, eng, pol, Math.Max(0, _activeView.CurrentPage - 1), prog);
            if (terms.Count == 0)
            {
                AppendAiMessage("AI Redaction Review", $"No additional indirect confidential terms found ({alreadyRed} PII items already protected).", []);
            }
            else
            {
                var scanOpts = new PiiScanOptions(false, false, false, false, false, false, false, terms, Tan: false, BankPassport: false, AutoOcrScannedPages: true, ClientNamesAddresses: false, RedactQrCodes: false);
                var (cands, _) = await PdfRedaction.ScanForPiiAsync(eng, scanOpts);
                var regions = cands.SelectMany(c => c.Rects.Select(r => new RedactionRegion(c.PageIndex, r, $"AI Review: {c.MatchedText}"))).ToList();
                if (regions.Count > 0)
                    _activeView.StagePendingRedactions(regions);
                AppendAiMessage("AI Redaction Review", $"Suggested {terms.Count} term(s) ({string.Join(", ", terms.Take(8))}) and staged {regions.Count} box(es) on the page for your manual approval.", []);
            }
        }
        catch (Exception ex)
        {
            AppendAiMessage("Error", ex.Message, []);
        }
        finally
        {
            _aiBusy = false;
            SyncAiSidebarState();
        }
    }

    private async Task<AiFeatureResult?> ExecuteAiSidebarTaskAsync(
        string statusMsg,
        Func<PdfEngine, AiAccessPolicy, IProgress<string>, CancellationToken, Task<AiFeatureResult>> run)
    {
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return null;
        _aiBusy = true;
        SyncAiSidebarState();
        AiConnStatusText.Text = statusMsg;
        try
        {
            var prog = new Progress<string>(m => { if (!_isClosed) AiConnStatusText.Text = m; });
            AiFeatureResult res = await run(eng, BuildCurrentAiPolicy(), prog, CancellationToken.None);
            string privacyTag = res.WasRedacted ? $"🔒 {res.RedactedPiiCount} PII redacted" : "⚠ Full context";
            string tokTag = res.EstimatedTokens > 0 ? $" • ~{res.EstimatedTokens:N0} tok" : string.Empty;
            string ocrTag = res.PagesOcrd > 0 ? $" • {res.PagesOcrd} OCR" : string.Empty;
            string truncTag = res.WasTruncated ? $" • ⚠ {res.OmittedPageCount} pg omitted (narrow Scope)" : string.Empty;
            AppendAiMessage($"AI ({privacyTag}{tokTag}{ocrTag}{truncTag} • {res.ElapsedMs}ms)", res.ResponseText, res.CitedPages);
            return res;
        }
        catch (Exception ex)
        {
            AppendAiMessage("Error", ex.Message, []);
            return null;
        }
        finally
        {
            _aiBusy = false;
            SyncAiSidebarState();
        }
    }

    private void AppendAiMessage(string role, string bodyText, List<int> citedPages)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 0, 0, 8)
        };
        card.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = role, FontSize = 11, FontWeight = FontWeights.SemiBold, Opacity = 0.72, Margin = new Thickness(0, 0, 0, 3) });
        sp.Children.Add(new TextBlock { Text = bodyText, FontSize = 12, TextWrapping = TextWrapping.Wrap });

        if (citedPages.Count > 0)
        {
            var cites = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (int pg in citedPages.Take(10))
            {
                int targetPg = pg;
                var jumpBtn = new Button { Content = $"Jump p.{targetPg}", Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(0, 0, 5, 3), FontSize = 11 };
                jumpBtn.Click += (_, _) =>
                {
                    if (EnsureViewerActive()) _activeView.ScrollToPage(targetPg);
                };
                cites.Children.Add(jumpBtn);
            }
            sp.Children.Add(cites);
        }

        card.Child = sp;
        AiChatMessagesPanel.Children.Add(card);
        AiChatScroll.ScrollToEnd();
    }
}
