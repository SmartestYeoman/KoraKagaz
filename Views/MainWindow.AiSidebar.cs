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
    private CancellationTokenSource? _aiCts;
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
            getReadableFiles: () => Dispatcher.Invoke(() => _tabs.Select(t => t.Engine.FilePath).ToList()),
            onStageRedactions: (scanned, regions) =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosed || regions.Count == 0) return;
                    if (!TryStageAiRedactions(scanned, regions))
                        _activeView.ShowToast($"AI redaction boxes were not placed: '{scanned.FileName}' is no longer the document on screen.");
                });
            });

        if (_persistWindowState && _aiSettings.McpHttpEnabled)
            TryStartMcpHttpServerSafe();

        SyncAiSidebarState();
    }

    /// <summary>Places boxes only on the document they were found in; the user may have switched tabs or edited meanwhile.</summary>
    private bool TryStageAiRedactions(PdfEngine scanned, List<RedactionRegion> regions)
    {
        if (!ReferenceEquals(_activeView.Engine, scanned)) return false;
        ShowPages();
        _activeView.StagePendingRedactions(regions);
        return true;
    }

    private void ShutdownAiAndMcpSubsystem()
    {
        _aiCts?.Cancel();
        try { _mcpServer?.Dispose(); }
        catch (Exception ex) { AppLogger.Warn("MCP", "MCP server shutdown warning", ex.Message); }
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
        catch (Exception ex)
        {
            AppLogger.Warn("MCP", "Could not start local HTTP MCP listener", ex.Message);
            string why = $"Address {_aiSettings.McpHttpPort} on this computer is used by another program, perhaps by a second KoraKagaz. Close it, then switch the connection off and on again under Connect AI.";
            // At the start of the app the window is not there yet
            if (IsLoaded) SayFailed("Other AI programs cannot connect", why); else Loaded += (_, _) => SayFailed("Other AI programs cannot connect", why);
        }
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
            if (_activeView.CommentsSidebarOpen) _activeView.SetCommentsSidebarVisible(false);
        }

        AiSidebarBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        AiSidebarCol.Width = visible ? new GridLength(320) : new GridLength(0);
        if (visible) MotionEffects.PopInFromRight(AiSidebarBorder, fromX: 24.0, durationMs: 120);
        if (AiSidebarToggle is not null) AiSidebarToggle.IsChecked = visible;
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
        if (AiConnStatusText is null || AiSendBtn is null || AiTranslateBtn is null || AiAuditFlagsBtn is null || AiExtractExcelBtn is null || AiRedactSuggestBtn is null) return;
        bool connected = _aiSettings.IsAiModelConfigured;
        bool hasDoc = _activeView?.Engine is not null;

        AiConnStatusText.Text = _aiSettings.StatusLabel;
        AiConnDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, connected ? "KoraKagazSuccessBrush" : "KoraKagazInk3Brush");

        AiPrivacyToggleBtn.Content = _aiSessionRedact ? "Private details masked" : "Nothing masked";
        AiPrivacyToggleBtn.ToolTip = _aiSessionRedact
            ? "The AI gets [NAME_1], [GOV_ID_1] instead of the real values. Click to change."
            : "The AI gets the text as it is, private details included. Click to mask them again.";

        AiSendBtn.Content = _aiBusy ? "Stop" : "Ask AI";
        AiSendBtn.IsEnabled = _aiBusy || (connected && hasDoc);
        AiTranslateBtn.IsEnabled = connected && hasDoc && !_aiBusy;
        AiAuditFlagsBtn.IsEnabled = connected && hasDoc && !_aiBusy;
        AiExtractExcelBtn.IsEnabled = connected && hasDoc && !_aiBusy;
        AiRedactSuggestBtn.IsEnabled = connected && hasDoc && !_aiBusy;

        if (AiCustomPagesBox is not null)
            AiCustomPagesBox.Visibility = AiScopeCombo.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AiConfigure_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("ai");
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
                "Send private details to the AI in this chat?\n\nNames, tax numbers, bank accounts and addresses on the chosen pages will then go to the AI as they are.",
                "Stop masking?",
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
        AppendAiMessage("System", "Conversation cleared.", []);
    }

    private void AiPromptBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (e.KeyboardDevice.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            if (!_aiBusy) AiSend_Click(this, new RoutedEventArgs());
        }
    }

    private async void AiSend_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_aiBusy) { _aiCts?.Cancel(); return; }
            string q = AiPromptBox.Text.Trim();
            if (string.IsNullOrEmpty(q) || _activeView.Engine is null) return;
            AiPromptBox.Clear();
            AppendAiMessage("You", q, []);
            await ExecuteAiSidebarTaskAsync("Thinking...", async (eng, pol, prog, ct) =>
                await AiClientService.AskDocumentAsync(_aiSettings, eng, pol, Math.Max(0, _activeView.CurrentPage - 1), q, prog, ct));
        }
        catch (Exception ex)
        {
            AppLogger.Error("AI", "AI prompt failed", ex);
            if (!_isClosed) AppendAiMessage("Error", ex.Plain(), []);
        }
    }

    private async void AiTranslate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PdfEngine? sourceEngine = Settled(_activeView);
            if (_aiBusy || sourceEngine is null) return;
            string sourceFileName = sourceEngine.FileName;
            string? sourceDir = Path.GetDirectoryName(sourceEngine.FilePath);
            const string lang = "Hindi";
            AppendAiMessage("Action", $"Translate permitted pages to {lang} (layout-preserving Markdown)", []);
            AiFeatureResult? res = await ExecuteAiSidebarTaskAsync($"Translating to {lang}...", async (eng, pol, prog, ct) =>
                await AiClientService.TranslateDocumentAsync(_aiSettings, eng, pol, Math.Max(0, _activeView.CurrentPage - 1), lang, prog, ct));
            if (res is not null && !_isClosed)
            {
                string caveat = res.Caveats.Length > 0 ? res.Caveats + "\n\n" : string.Empty;
                MessageBoxResult savePdf = MessageBox.Show(this, caveat + "Translation is in the AI Sidebar. Save translated layout as a new PDF?", "AI Translator", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (savePdf == MessageBoxResult.Yes)
                {
                    var sfd = new SaveFileDialog { Filter = "PDF Document (*.pdf)|*.pdf", FileName = Path.GetFileNameWithoutExtension(sourceFileName) + "_Translated.pdf" };
                    DialogPathMemory.ApplySaveDirectory(sfd, sourceDir);
                    if (Outside.Choose(sfd, this) == true)
                    {
                        DialogPathMemory.RememberSavePath(sfd.FileName);
                        byte[] pdfBytes = OfficeToPdfService.ConvertMarkdownToPdf(res.ResponseText, "Translated Document");
                        PdfOperations.SaveAtomic(sfd.FileName, pdfBytes);
                        OpenPdfFile(sfd.FileName);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("AI", "AI translate export failed", ex);
            if (!_isClosed)
                AppendAiMessage("Error", $"Could not save translated PDF: {ex.Plain()}", []);
        }
    }

    private async void AiAuditFlags_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_aiBusy || _activeView.Engine is null) return;
            AppendAiMessage("Action", "Review key clauses, dates & risk flags", []);
            await ExecuteAiSidebarTaskAsync("Reviewing document...", async (eng, pol, prog, ct) =>
                await AiClientService.AuditRedFlagsAsync(_aiSettings, eng, pol, Math.Max(0, _activeView.CurrentPage - 1), prog, ct));
        }
        catch (Exception ex)
        {
            AppLogger.Error("AI", "AI clause review failed", ex);
            if (!_isClosed) AppendAiMessage("Error", ex.Plain(), []);
        }
    }

    private async void AiExtractExcel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_aiBusy || _activeView.Engine is null) return;
            PdfEngine eng = Settled(_activeView)!;
            var sfd = new SaveFileDialog
            {
                Title = "Save Extracted Table Workbook",
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = Path.GetFileNameWithoutExtension(eng.FileName) + "_Extracted.xlsx"
            };
            DialogPathMemory.ApplySaveDirectory(sfd, Path.GetDirectoryName(eng.FilePath));
            if (Outside.Choose(sfd, this) != true) return;
            DialogPathMemory.RememberSavePath(sfd.FileName);

            AppendAiMessage("Action", "Extract structured tables to Excel (.xlsx)", []);
            _aiBusy = true;
            SyncAiSidebarState();
            AiConnStatusText.Text = "Extracting structured rows to Excel...";
            try
            {
                var prog = new Progress<string>(m => { if (!_isClosed) AiConnStatusText.Text = m; });
                var cols = new[] { "Item / Description", "Date / Reference", "Quantity / Rate", "Amount", "Notes" };
                AiListResult found = await AiClientService.ExtractStructuredToExcelAsync(
                    _aiSettings, eng, BuildCurrentAiPolicy(), Math.Max(0, _activeView.CurrentPage - 1),
                    cols, sfd.FileName, restorePlaceholdersInLocalExcel: true, progress: prog, ct: BeginAiWork());
                AppendAiMessage(found.Count == 0 ? "Nothing exported" : "Exported", found.Count == 0
                    ? $"The AI found no table rows, so no file was written.{found.Coverage}"
                    : $"Extracted {Words.N(found.Count, "row")} ({Words.N(found.RedactedCount, "private detail")} masked for the AI) and saved locally to:\n{sfd.FileName}{(found.Coverage.Length > 0 ? "\n" + found.Coverage.Trim() : "")}", []);
            }
            finally
            {
                _aiBusy = false;
                SyncAiSidebarState();
            }
        }
        catch (OperationCanceledException) { if (!_isClosed) AppendAiMessage("System", AiStopReason(), []); }
        catch (Exception ex)
        {
            AppLogger.Error("AI", "AI extract to Excel failed", ex);
            if (!_isClosed)
            {
                AppendAiMessage("Error", $"Could not extract to Excel: {ex.Plain()}", []);
                SayFailed("Tables to Excel did not work", ex.Plain());
            }
        }
    }

    private async void AiRedactSuggest_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_aiBusy || _activeView.Engine is null) return;
            PdfEngine eng = Settled(_activeView)!;
            _aiBusy = true;
            SyncAiSidebarState();
            AiConnStatusText.Text = "Scanning for indirect confidential terms...";
            try
            {
                var prog = new Progress<string>(m => { if (!_isClosed) AiConnStatusText.Text = m; });
                AiListResult found = await AiClientService.SuggestContextRedactionsAsync(_aiSettings, eng, BuildCurrentAiPolicy(), Math.Max(0, _activeView.CurrentPage - 1), prog, BeginAiWork());
                List<string> terms = found.Terms;
                if (terms.Count == 0)
                {
                    AppendAiMessage("AI Redaction Review", $"No further confidential words found ({found.RedactedCount} private details were already masked).{found.Coverage}", []);
                }
                else
                {
                    var scanOpts = new PiiScanOptions(false, false, false, false, false, false, false, terms, Tan: false, BankPassport: false, AutoOcrScannedPages: true, ClientNamesAddresses: false, RedactQrCodes: false);
                    var (cands, _) = await PdfRedaction.ScanForPiiAsync(eng, scanOpts);
                    var regions = cands.SelectMany(c => c.Rects.Select(r => new RedactionRegion(c.PageIndex, r, $"AI Review: {c.MatchedText}"))).ToList();
                    bool staged = regions.Count == 0 || TryStageAiRedactions(eng, regions);
                    string list = $"Suggested {Words.N(terms.Count, "term")}: {string.Join(", ", terms.Take(8))}{(terms.Count > 8 ? ", ..." : "")}.";
                    AppendAiMessage("AI Redaction Review", (staged
                        ? $"{list} Placed {regions.Count} box(es) on the page for your approval."
                        : $"{list} No boxes were placed, because '{eng.FileName}' changed or is no longer the document on screen. Go back to it and run the review again.") + found.Coverage, []);
                }
            }
            finally
            {
                _aiBusy = false;
                SyncAiSidebarState();
            }
        }
        catch (OperationCanceledException) { if (!_isClosed) AppendAiMessage("System", AiStopReason(), []); }
        catch (Exception ex)
        {
            AppLogger.Error("AI", "AI redaction suggestion failed", ex);
            if (!_isClosed)
            {
                AppendAiMessage("Error", ex.Plain(), []);
                SayFailed("The search for private data did not work", ex.Plain());
            }
        }
    }

    private CancellationToken BeginAiWork()
    {
        _aiCts?.Dispose();
        _aiCts = new CancellationTokenSource();
        return _aiCts.Token;
    }

    private string AiStopReason() => _aiCts?.IsCancellationRequested == true
        ? "Stopped."
        : "The AI did not answer in time. Nothing was changed. Try again, choose fewer pages or use a faster model.";

    private async Task<AiFeatureResult?> ExecuteAiSidebarTaskAsync(
        string statusMsg,
        Func<PdfEngine, AiAccessPolicy, IProgress<string>, CancellationToken, Task<AiFeatureResult>> run)
    {
        PdfEngine? eng = Settled(_activeView);
        if (eng is null) return null;
        _aiBusy = true;
        SyncAiSidebarState();
        AiConnStatusText.Text = statusMsg;
        try
        {
            var prog = new Progress<string>(m => { if (!_isClosed) AiConnStatusText.Text = m; });
            AiFeatureResult res = await run(eng, BuildCurrentAiPolicy(), prog, BeginAiWork());
            string privacyTag = res.WasRedacted ? $"{res.RedactedPiiCount} private details masked" : "Nothing masked";
            string tokTag = res.EstimatedTokens > 0 ? $" • ~{res.EstimatedTokens:N0} tok" : string.Empty;
            string ocrTag = res.PagesOcrd > 0 ? $" • {res.PagesOcrd} OCR" : string.Empty;
            string truncTag = res.WasTruncated ? $" • {res.OmittedPageCount} pg omitted" : string.Empty;
            AppendAiMessage($"AI ({privacyTag}{tokTag}{ocrTag}{truncTag} • {res.ElapsedMs}ms)", res.Caveats.Length > 0 ? $"{res.Caveats}\n\n{res.ResponseText}" : res.ResponseText, res.CitedPages, eng);
            return res;
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed) AppendAiMessage("System", AiStopReason(), []);
            return null;
        }
        catch (Exception ex)
        {
            AppendAiMessage("Error", ex.Plain(), []);
            return null;
        }
        finally
        {
            _aiBusy = false;
            SyncAiSidebarState();
        }
    }

    private void AppendAiMessage(string role, string bodyText, List<int> citedPages, PdfEngine? source = null)
    {
        bool isUser = string.Equals(role, "You", StringComparison.OrdinalIgnoreCase);
        bool isError = string.Equals(role, "Error", StringComparison.OrdinalIgnoreCase);

        var stack = new StackPanel();
        var roleTb = new TextBlock
        {
            Text = role,
            FontSize = 9.8,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 3)
        };
        roleTb.SetResourceReference(TextBlock.ForegroundProperty, isError ? "KoraKagazAccentTextBrush" : isUser ? "KoraKagazInfoBrush" : "KoraKagazInk3Brush");
        stack.Children.Add(roleTb);

        var bodyBox = new TextBox
        {
            Text = bodyText,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            FontSize = 11.8
        };
        bodyBox.SetResourceReference(TextBox.ForegroundProperty, "KoraKagazInkBrush");
        stack.Children.Add(bodyBox);

        if (citedPages.Count > 0)
        {
            var citeWrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (int pg in citedPages.Distinct().OrderBy(x => x).Take(10))
            {
                int targetPg = pg;
                var chip = new Button
                {
                    Content = $"p.{targetPg}",
                    Height = 20,
                    Padding = new Thickness(7, 0, 7, 0),
                    FontSize = 10.5,
                    Margin = new Thickness(0, 0, 4, 4)
                };
                if (TryFindResource("AtelierSoftPillBtn") is Style s) chip.Style = s;
                chip.Click += (_, _) =>
                {
                    // The page number belongs to the document that was asked about, not to whichever tab is open now.
                    if (source is not null && !ReferenceEquals(_activeView.Engine, source))
                    {
                        int tab = _tabs.FindIndex(t => ReferenceEquals(t.Engine, source) || string.Equals(t.Engine.FilePath, source.FilePath, StringComparison.OrdinalIgnoreCase));
                        if (tab < 0) { _activeView.ShowToast("That document is no longer open."); return; }
                        ActivateTab(tab, forcePrimary: true);
                    }
                    ShowPages();
                    _activeView.ScrollToPage(targetPg);
                };
                citeWrap.Children.Add(chip);
            }
            stack.Children.Add(citeWrap);
        }

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Child = stack
        };
        card.SetResourceReference(Border.BackgroundProperty, isUser ? "KoraKagazSurfaceElevBrush" : "KoraKagazWellBrush");
        card.SetResourceReference(Border.BorderBrushProperty, isError ? "KoraKagazAccentBorderBrush" : "KoraKagazBorderBrush");

        AiChatMessagesPanel.Children.Add(card);
        MotionEffects.FadeSlideIn(card, fromY: 6.0, durationMs: 160);
        AiChatScroll.ScrollToEnd();
    }
}
