using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

public partial class MainWindow
{
    // -----------------------------------------------------------------------
    // Standard Toolbar & Keyboard Handlers
    // -----------------------------------------------------------------------

    private string? PickPdfFile(string title = "Open PDF")
    {
        var dlg = new OpenFileDialog
        {
            Title = title,
            Filter = "PDF Documents (*.pdf)|*.pdf|All Files (*.*)|*.*",
            Multiselect = false
        };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (dlg.ShowDialog(this) != true) return null;
        DialogPathMemory.RememberOpenPath(dlg.FileName);
        return dlg.FileName;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "PDF Documents (*.pdf)|*.pdf|All Files (*.*)|*.*",
            Multiselect = true
        };
        DialogPathMemory.ApplyOpenDirectory(dlg);
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            DialogPathMemory.RememberOpenPath(dlg.FileNames[0]);
            _ = OpenPdfFilesAsync(dlg.FileNames);
        }
    }

    private void OpenSplitFile_Click(object sender, RoutedEventArgs e)
    {
        string? file = PickPdfFile();
        if (file is not null) OpenPdfFile(file, intoSplit: true);
    }

    private void ToolsSidebarToggle_Click(object sender, RoutedEventArgs e)
        => SetToolsSidebarVisible(!_toolsSidebarVisible);

    private void ToolsSidebarClose_Click(object sender, RoutedEventArgs e)
        => SetToolsSidebarVisible(false);

    private void ToolsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string q = ToolsSearchBox.Text;
        ToolsSearchPlaceholder.Visibility = string.IsNullOrEmpty(q) ? Visibility.Visible : Visibility.Collapsed;
        RebuildToolsSidebar(q);
    }

    internal void SetToolsSidebarVisible(bool visible, bool refitAfter = true)
    {
        if (_toolsSidebarVisible == visible)
        {
            ToolsSidebarToggle.IsChecked = visible;
            return;
        }
        _toolsSidebarVisible = visible;
        if (visible)
        {
            if (_activeView.CommentsSidebarOpen) _activeView.SetCommentsSidebarVisible(false);
            if (_aiSidebarVisible) SetAiSidebarVisible(false, refitAfter: false);
        }

        ToolsSidebarBorder.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ToolsSidebarCol.Width = visible ? new GridLength(264) : new GridLength(0);
        ToolsSidebarToggle.IsChecked = visible;

        if (refitAfter && !_showingHome && !_showingOrganizeGrid)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                PrimaryView.RefitToCurrentLayout();
                if (_splitEnabled) SplitView.RefitToCurrentLayout();
            });
        }
    }

    private sealed record ToolSidebarEntry(
        string Category,
        string Title,
        string Keywords,
        Color BadgeColor,
        string VectorPathData,
        Action Invoke,
        string? Shortcut = null,
        bool StrokeOnly = false,
        string? Monogram = null,
        bool RequiresDocument = true,
        bool IsBeta = false);

    private void RebuildToolsSidebar(string filter = "")
    {
        ToolsSidebarPanel.Children.Clear();
        string q = (filter ?? string.Empty).Trim();

        // Wave 8 Consolidated All-Tools Catalog: 33 unified studios & tools (12 doc-independent / 21 doc-dependent).
        // Every individual format/action remains directly jumpable via Ctrl+K Command Palette and right-click menus.
        ToolSidebarEntry[] allTools =
        [
            // 1. Edit & Markup (5)
            new("Edit & Markup", "Edit Text", "edit text in-place replace typo font size color inline hindi unicode beta", Color.FromRgb(37, 99, 235),
                "M4,6 H20 M12,6 V20 M8,20 H16 M16,12 L20,16 L15,21 H11 V17 Z",
                () => EditTextMode_Click(this, new RoutedEventArgs()), "Ctrl+Shift+E", StrokeOnly: true, IsBeta: true),
            new("Edit & Markup", "Stamps & Photos...", "image photo picture logo signature crop background remove cutout reusable library saved stamps approved verified draft confidential seal", Color.FromRgb(37, 99, 235),
                "M4,5 A2,2 0 0 1 6,3 H18 A2,2 0 0 1 20,5 V19 A2,2 0 0 1 18,21 H6 A2,2 0 0 1 4,19 Z M6,17 L10.2,12.2 L13.4,15.6 L15.8,13.2 L18,17 Z M9,8.5 A1.5,1.5 0 1 0 9.01,8.5 Z",
                () => OpenStampsPhotosHub_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Edit & Markup", "Markup & Drawing", "ink pen rect line arrow typewriter text highlight draw", Color.FromRgb(2, 132, 199),
                "M3,17.25 V21 H6.75 L17.81,9.94 L14.06,6.19 Z M20.71,7.04 A1,1 0 0 0 20.71,5.63 L18.37,3.29 A1,1 0 0 0 16.96,3.29 L15.13,5.12 L18.88,8.87 Z",
                () => MarkupBar_Click(this, new RoutedEventArgs()), "M"),
            new("Edit & Markup", "Comments & Notes", "sticky note comment sidebar review markup", Color.FromRgb(14, 165, 233),
                "M4,4 H20 V16 H8 L4,20 Z M7,8 H17 M7,11.5 H14",
                () => CommentsSidebar_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Edit & Markup", "Form & Signature Designer", "create fillable form field textbox checkbox dropdown empty signature dsc box", Color.FromRgb(37, 99, 235),
                "M4,5 H20 V19 H4 Z M7,9 H13 M7,13 H17 M15,8.5 L16.5,10 L18.5,7.5",
                () => FormDesigner_Click(this, new RoutedEventArgs()), StrokeOnly: true),

            // 2. Organize Pages (5)
            new("Organize Pages", "Organize Grid", "reorder rotate delete duplicate reverse insert extract blank page thumbnail pages", Color.FromRgb(220, 38, 56),
                "M3,3 H10 V10 H3 Z M14,3 H21 V10 H14 Z M3,14 H10 V21 H3 Z M14,14 H21 V21 H14 Z",
                () => OrganizeGrid_Click(this, new RoutedEventArgs()), "Ctrl+Shift+O"),
            new("Organize Pages", "Merge PDFs", "combine join bind append multiple files", Color.FromRgb(185, 28, 44),
                "M4,4 H13 V14 H4 Z M11,10 H20 V20 H11 Z M13.5,15 H17.5 M15.5,13 V17",
                () => MergePdfs_Click(this, new RoutedEventArgs()), StrokeOnly: true, RequiresDocument: false),
            new("Organize Pages", "Annexure Compiler", "annexure compile 5mb portal duplicate dhash toc bookmarks bates filing balance", Color.FromRgb(185, 28, 44),
                "M4,4 H14 L20,10 V20 H4 Z M14,4 V10 H20 M8,13 H16 M8,16.5 H13",
                () => AnnexureCompiler_Click(this, new RoutedEventArgs()), StrokeOnly: true, RequiresDocument: false),
            new("Organize Pages", "Split PDF", "divide chunk range max size mb separate extract", Color.FromRgb(225, 29, 72),
                "M4,4 H10 V20 H4 Z M14,4 H20 V20 H14 Z M12,2 V22",
                () => SplitPdf_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Organize Pages", "Bookmarks & Links...", "bookmark outline table of contents toc add rename reorder link url uri hyperlink goto jump", Color.FromRgb(220, 38, 56),
                "M6,3 H18 V21 L12,17 L6,21 Z",
                () => OpenBookmarksLinksHub_Click(this, new RoutedEventArgs()), StrokeOnly: true),

            // 3. Page Prep & Print (3)
            new("Page Prep & Print", "Pro Print Studio", "print preview n-up duplex odd even range scaling booklet", Color.FromRgb(13, 148, 136),
                "M6,9 V3 H18 V9 M6,18 H4 V11 H20 V18 H18 M6,14 H18 V21 H6 Z",
                () => Print_Click(this, new RoutedEventArgs()), "Ctrl+P", StrokeOnly: true),
            new("Page Prep & Print", "Page Setup & Stamping...", "header footer bates page number annexure watermark confidential draft crop trim margin deskew straighten scan a4 normalize", Color.FromRgb(8, 145, 178),
                "M5,3 H19 V21 H5 Z M8,6.5 H16 M8,17.5 H16 M9,11 H15",
                () => OpenPageSetupHub_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Page Prep & Print", "Sanitize & Flatten", "clean strip author xmp bookmarks privacy flatten lock bake annotations permanent", Color.FromRgb(20, 184, 166),
                "M12,2 L14.2,8.8 L21,11 L14.2,13.2 L12,20 L9.8,13.2 L3,11 L9.8,8.8 Z",
                () => SanitizePdf_Click(this, new RoutedEventArgs())),

            // 4. Redact, Sign & Security (5)
            new("Redact, Sign & Security", "Auto-Redact PII", "pan gstin din tan mask scrub privacy permanent", Color.FromRgb(220, 38, 38),
                "M12,2 L20,5.5 V11.5 C20,16.8 16.5,20.5 12,22 C7.5,20.5 4,16.8 4,11.5 V5.5 Z M7,11 H17 V14 H7 Z",
                () => RedactPii_Click(this, new RoutedEventArgs())),
            new("Redact, Sign & Security", "Bulk Auto-Redactor", "zip folder batch redact word docx excel xlsx pdf image qr placeholder restore", Color.FromRgb(185, 28, 28),
                "M4,6 H20 V19 H4 Z M8,3 H16 V6 H8 Z M8,12 H16",
                () => BulkRedactZip_Click(this, new RoutedEventArgs()), StrokeOnly: true, RequiresDocument: false),
            new("Redact, Sign & Security", "Sign PDF (DSC)", "digital signature certificate token pfx usb", Color.FromRgb(22, 163, 74),
                "M12,3 A6,6 0 1 0 12.01,3 Z M9.5,14.5 L8,21.5 L12,19.2 L16,21.5 L14.5,14.5",
                () => SignPdf_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Redact, Sign & Security", "Verify Signatures", "check valid tamper trust certificate", Color.FromRgb(21, 128, 61),
                "M12,2 L20,5.5 V11.5 C20,16.8 16.5,20.5 12,22 C7.5,20.5 4,16.8 4,11.5 V5.5 Z M8.5,12 L11,14.5 L16,9.5",
                () => VerifySignatures_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Redact, Sign & Security", "Protect / Unlock (AES)", "password encrypt decrypt lock permissions", Color.FromRgb(185, 28, 28),
                "M6,11 H18 V20 H6 Z M8.5,11 V7.5 A3.5,3.5 0 0 1 15.5,7.5 V11",
                () => SecurityPdf_Click(this, new RoutedEventArgs()), StrokeOnly: true),

            // 5. Convert & Optimize (7)
            new("Convert & Optimize", "Compress PDF", "reduce size shrink optimize lossless dpi portal", Color.FromRgb(124, 58, 237),
                "M4,12 H10 M7.5,9.5 L10,12 L7.5,14.5 M20,12 H14 M16.5,9.5 L14,12 L16.5,14.5 M12,4 V20",
                () => CompressPdf_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Convert & Optimize", "Offline OCR", "searchable scan text recognize extract hindi bilingual multilingual devanagari", Color.FromRgb(109, 40, 217),
                "M4,7 V4 H7 M17,4 H20 V7 M4,17 V20 H7 M17,20 H20 V17 M7,12 H17 M7,9 H13 M7,15 H15",
                () => OcrPdf_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Convert & Optimize", "Create / Convert to PDF...", "convert word excel powerpoint docx xlsx pptx html markdown txt csv images jpg png tiff webp scan to pdf offline", Color.FromRgb(37, 99, 235),
                "M5,3 H15 L19,7 V21 H5 Z M9,13 H15 M12,10 V16",
                () => OpenCreatePdfHub_Click(this, new RoutedEventArgs()), StrokeOnly: true, RequiresDocument: false),
            new("Convert & Optimize", "Export PDF...", "export convert word docx excel xlsx powerpoint pptx slides html web markdown md pages png jpg dpi images", Color.FromRgb(21, 128, 61),
                "M5,3 H15 L19,7 V21 H5 Z M11,13 H20 M17,10 L20,13 L17,16",
                () => OpenExportPdfHub_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Convert & Optimize", "Convert to PDF/A (Archive)", "pdfa pdf/a iso 19005 archive compliance srgb xmp long term", Color.FromRgb(180, 83, 9),
                "M4,6 H20 V10 H4 Z M5,10 V19 H19 V10 M9,14 H15",
                () => ConvertToPdfA_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Convert & Optimize", "Copy Table (Word/Excel)", "snip region drag select copy table clipboard word excel tsv html", Color.FromRgb(16, 185, 129),
                "M4,4 H20 V20 H4 Z M4,10 H20 M4,15 H20 M10,4 V20 M15,4 V20",
                () => CopyTableSnip_Click(this, new RoutedEventArgs()), "Ctrl+Alt+T", StrokeOnly: true),
            new("Convert & Optimize", "Batch Processing Studio", "batch queue folder multiple pdf compress watermark bates ocr redact sanitize pdfa", Color.FromRgb(124, 58, 237),
                "M4,6 H20 M4,12 H20 M4,18 H14 M17,15 L20,18 L17,21",
                () => BatchStudio_Click(this, new RoutedEventArgs()), StrokeOnly: true, RequiresDocument: false),

            // 6. Compare & AI (4)
            new("Compare & Inspect", "Compare Two PDFs (Diff)", "diff compare changes visual text revisions versions", Color.FromRgb(185, 28, 44),
                "M4,4 H10 V20 H4 Z M14,4 H20 V20 H14 Z M7,9 H8 M16,9 H18 M16,13 H18",
                () => ComparePdfs_Click(this, new RoutedEventArgs()), StrokeOnly: true),
            new("Compare & Inspect", "Reconcile Documents", "reconcile reconciliation match ledger statement excel csv pdf variance audit beta", Color.FromRgb(13, 148, 136),
                "M4,7 H14 M4,12 H10 M4,17 H12 M15,11 L17.5,13.5 L21,9 M15,17 H21",
                () => ReconcileDocuments_Click(this, new RoutedEventArgs()), StrokeOnly: true, RequiresDocument: false, IsBeta: true),
            new("Compare & Inspect", "AI & MCP", "ai assistant mcp studio server chat translate red flag audit privacy firewall redact ollama gemini beta", Color.FromRgb(124, 58, 237),
                "M12,3 L14.2,9.2 L20.5,11.5 L14.2,13.8 L12,20 L9.8,13.8 L3.5,11.5 L9.8,9.2 Z",
                () => SetAiSidebarVisible(!_aiSidebarVisible), "Ctrl+Shift+A", StrokeOnly: true, RequiresDocument: false, IsBeta: true),
            new("Compare & Inspect", "Document Inspector & Images", "inspect audit properties fonts scanned extract images", Color.FromRgb(14, 165, 233),
                "M12,2 A10,10 0 1 0 12.01,2 Z M12,11 V16 M12,7.5 V8",
                () => DocumentInspector_Click(this, new RoutedEventArgs()), StrokeOnly: true),

            // 7. Workspace & Settings (4 — Updates & Dependencies live inside Settings + Status Bar + Ctrl+K)
            new("Workspace & Settings", "Command Palette", "quick jump fuzzy search launcher goto page save as new window", Color.FromRgb(99, 102, 241),
                "M4,6 L10,12 L4,18 M12,18 H20",
                () => CommandPalette_Click(this, new RoutedEventArgs()), "Ctrl+K", StrokeOnly: true, RequiresDocument: false),
            new("Workspace & Settings", "Windows Integration", "default pdf explorer open with shell register single instance", Color.FromRgb(59, 130, 246),
                "M3,5 L11,4 V11 H3 Z M13,3.8 L21,3 V11 H13 Z M3,13 H11 V20 L3,19 Z M13,13 H21 V21 L13,20.2 Z",
                () => WindowsIntegration_Click(this, new RoutedEventArgs()), RequiresDocument: false),
            new("Workspace & Settings", "Keyboard Shortcuts", "hotkeys keys help reference", Color.FromRgb(71, 85, 105),
                "M3,6 H21 V18 H3 Z M6,10 H8 M10,10 H12 M14,10 H16 M18,10 H18.5 M7,14 H17",
                () => KeyboardShortcuts_Click(this, new RoutedEventArgs()), "F1", StrokeOnly: true, RequiresDocument: false),
            new("Workspace & Settings", "Report Issue & Support Log", "bug report feedback export log diagnostics help support", Color.FromRgb(71, 85, 105),
                "M12,2 A10,10 0 1 0 12.01,2 Z M12,8 V12 M12,16 H12.01",
                () => SupportReport_Click(this, new RoutedEventArgs()), StrokeOnly: true, RequiresDocument: false),
            new("Workspace & Settings", "Settings & Privacy", "settings preferences cache memory dsc theme ocr recovery offline privacy updates changelog engines dependencies", Color.FromRgb(100, 116, 139),
                "M3.5,6.5 H6.5 M12.5,6.5 H20.5 M3.5,12 H11.5 M17.5,12 H20.5 M3.5,17.5 H7.5 M13.5,17.5 H20.5 M9.5,3.5 A3,3 0 1 0 9.51,3.5 Z M14.5,9 A3,3 0 1 0 14.51,9 Z M10.5,14.5 A3,3 0 1 0 10.51,14.5 Z",
                () => Settings_Click(this, new RoutedEventArgs()), "Ctrl+,", StrokeOnly: true, RequiresDocument: false),
        ];

        List<string> pinnedTitles = ToolUsageStore.LoadPinned();
        var pinnedSet = new HashSet<string>(pinnedTitles, StringComparer.OrdinalIgnoreCase);
        IEnumerable<ToolSidebarEntry> orderedTools = pinnedSet.Count == 0
            ? allTools
            : allTools
                .Where(x => pinnedSet.Contains(x.Title))
                .Select(x => x with { Category = "Pinned Tools" })
                .Concat(allTools.Where(x => !pinnedSet.Contains(x.Title)));

        Style? itemStyle = TryFindResource("ToolsSidebarItem") as Style;
        string? lastCat = null;
        int shown = 0;

        foreach (ToolSidebarEntry t in orderedTools)
        {
            if (q.Length > 0 &&
                !t.Title.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !t.Category.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !t.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;

            bool isCollapsed = q.Length == 0 && _collapsedToolCategories.Contains(t.Category);
            if (!string.Equals(lastCat, t.Category, StringComparison.Ordinal))
            {
                string catName = t.Category;
                var catHeader = new Border
                {
                    Background = Brushes.Transparent,
                    Cursor = Cursors.Hand,
                    Margin = new Thickness(6, lastCat is null ? 4 : 10, 6, 3),
                    Padding = new Thickness(2, 2, 2, 2),
                    ToolTip = "Click to expand or collapse this category",
                    Child = new TextBlock
                    {
                        Text = $"{(isCollapsed ? "▸" : "▾")}  {catName.ToUpperInvariant()}",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Opacity = 0.70
                    }
                };
                catHeader.MouseLeftButtonUp += (_, _) =>
                {
                    if (!_collapsedToolCategories.Add(catName))
                        _collapsedToolCategories.Remove(catName);
                    RebuildToolsSidebar(ToolsSearchBox.Text);
                };
                ToolsSidebarPanel.Children.Add(catHeader);
                lastCat = t.Category;
            }
            if (isCollapsed) continue;

            var badge = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(t.BadgeColor),
                Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            if (!string.IsNullOrEmpty(t.Monogram))
            {
                badge.Child = new TextBlock
                {
                    Text = t.Monogram,
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                var path = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(t.VectorPathData),
                    Fill = t.StrokeOnly ? Brushes.Transparent : Brushes.White,
                    Stroke = t.StrokeOnly ? Brushes.White : null,
                    StrokeThickness = t.StrokeOnly ? 1.9 : 0,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round
                };
                var canvas = new Canvas { Width = 24, Height = 24 };
                canvas.Children.Add(path);
                badge.Child = new Viewbox { Width = 14, Height = 14, Child = canvas };
            }

            var rowDock = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(badge, Dock.Left);
            rowDock.Children.Add(badge);

            if (!string.IsNullOrEmpty(t.Shortcut))
            {
                var scTxt = new TextBlock
                {
                    Text = t.Shortcut,
                    FontSize = 10.5,
                    Opacity = 0.65,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                DockPanel.SetDock(scTxt, Dock.Right);
                rowDock.Children.Add(scTxt);
            }

            if (t.IsBeta)
            {
                Border betaPill = DialogChrome.CreateBetaBadge(compact: true, margin: new Thickness(6, 0, 0, 0));
                DockPanel.SetDock(betaPill, Dock.Right);
                rowDock.Children.Add(betaPill);
            }

            rowDock.Children.Add(new TextBlock
            {
                Text = t.Title,
                FontSize = 12.2,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var btn = new Button
            {
                Content = rowDock,
                Tag = t.RequiresDocument,
                IsEnabled = !t.RequiresDocument || _activeView.Engine is not null
            };
            if (itemStyle is not null) btn.Style = itemStyle;
            Action act = t.Invoke;
            btn.Click += (_, _) => act();
            string toolTitleForPin = t.Title;
            bool isCurrentlyPinned = pinnedSet.Contains(toolTitleForPin);
            var pinMenu = new System.Windows.Controls.ContextMenu();
            var pinItem = new System.Windows.Controls.MenuItem { Header = isCurrentlyPinned ? "Unpin from Top" : "Pin to Top" };
            pinItem.Click += (_, _) =>
            {
                ToolUsageStore.TogglePinned(toolTitleForPin);
                RebuildToolsSidebar(ToolsSearchBox.Text);
                RebuildHomeQuickCards();
            };
            pinMenu.Items.Add(pinItem);
            btn.ContextMenu = pinMenu;
            ToolsSidebarPanel.Children.Add(btn);
            shown++;
        }

        if (shown == 0)
        {
            ToolsSidebarPanel.Children.Add(new TextBlock
            {
                Text = $"No tools match \"{q}\"",
                FontSize = 12,
                Opacity = 0.65,
                Margin = new Thickness(10, 14, 10, 10),
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private void HomeRail_Click(object sender, RoutedEventArgs e) => SetHomeVisible(!_showingHome || _tabs.Count == 0);
    private void SelectMode_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.SetToolMode(PdfToolMode.Select); }
    private void HandMode_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.SetToolMode(PdfToolMode.Hand); }
    private void OrganizeGrid_Click(object sender, RoutedEventArgs e) => SetOrganizeGridVisible(!_showingOrganizeGrid);
    private void SpreadMode_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        _activeView.SetLayoutMode(_activeView.LayoutMode == PdfPageLayoutMode.TwoPageSpread ? PdfPageLayoutMode.Continuous : PdfPageLayoutMode.TwoPageSpread);
    }
    private void NightPages_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        _activeView.SetNightPages(!_activeView.NightPages);
    }

    private sealed record HomeQuickToolDef(
        string Key,
        string Title,
        string Subtitle,
        bool NeedsDoc,
        string PickerPrompt,
        Action Invoke,
        bool IsBeta = false);

    private void ClearRecent_Click(object sender, RoutedEventArgs e) { RecentFilesStore.Clear(); RebuildRecentList(); }

    private void ResetQuickTools_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Reset();
        RebuildHomeQuickCards();
    }

    private bool EnsurePdfForHomeQuickTool(string promptTitle)
    {
        if (_activeView.Engine is not null)
        {
            if (_showingHome || _showingOrganizeGrid) SetHomeVisible(false);
            return true;
        }
        string? picked = PickPdfFile(promptTitle);
        if (picked is null) return false;
        OpenPdfFileSync(picked);
        return _activeView.Engine is not null;
    }

    private void HomeQuickCardsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not UniformGrid grid || e.NewSize.Width <= 0) return;
        int cols = e.NewSize.Width >= 860 ? 3 : e.NewSize.Width >= 560 ? 2 : 1;
        if (grid.Columns == cols) return;
        grid.Columns = cols;
        RebuildHomeQuickCards();
    }

    private void RebuildHomeQuickCards()
    {
        if (HomeQuickCardsGrid is null) return;
        HomeQuickCardsGrid.Children.Clear();

        var catalog = new Dictionary<string, HomeQuickToolDef>(StringComparer.OrdinalIgnoreCase)
        {
            ["merge"] = new("merge", "Merge PDFs", "Combine files & custom ranges", false, "", () => MergePdfs_Click(this, new RoutedEventArgs())),
            ["split"] = new("split", "Split PDF", "Divide by ranges, pages or size", true, "Select PDF to Split", () => SplitPdf_Click(this, new RoutedEventArgs())),
            ["compress"] = new("compress", "Compress PDF", "Shrink size for email & portals", true, "Select PDF to Compress", () => CompressPdf_Click(this, new RoutedEventArgs())),
            ["sign"] = new("sign", "Sign PDF (DSC)", "USB token / PFX digital signature", true, "Select PDF to Sign (DSC)", () => SignPdf_Click(this, new RoutedEventArgs())),
            ["redact"] = new("redact", "Auto-Redact PII", "Burn PAN, GSTIN, DIN, QR & names", true, "Select PDF to Redact", () => RedactPii_Click(this, new RoutedEventArgs())),
            ["excel"] = new("excel", "PDF to Excel (.xlsx)", "Extract tables with formulas offline", true, "Select PDF to Convert to Excel", () => ExportExcel_Click(this, new RoutedEventArgs())),
            ["word"] = new("word", "PDF to Word (.docx)", "Convert layouts & tables offline", true, "Select PDF to Convert to Word", () => ExportWord_Click(this, new RoutedEventArgs())),
            ["bulk_redact"] = new("bulk_redact", "Bulk Auto-Redactor", "Scrub ZIP, PDF, Word, Excel & images", false, "", () => BulkRedactZip_Click(this, new RoutedEventArgs())),
            ["annexure"] = new("annexure", "Annexure Compiler", "Single-PDF target fit, dedup & Bates", false, "", () => AnnexureCompiler_Click(this, new RoutedEventArgs())),
            ["ocr"] = new("ocr", "Offline OCR (HI+EN)", "Make scans searchable offline", true, "Select Scanned PDF for OCR", () => OcrPdf_Click(this, new RoutedEventArgs())),
            ["print"] = new("print", "Pro Print Studio", "Duplex spread, booklet & Eco mode", true, "Select PDF to Print", () => Print_Click(this, new RoutedEventArgs())),
            ["table_snip"] = new("table_snip", "Copy Table Snip", "Drag box over any table for Word or Excel", true, "Select PDF for Table Snip", () => CopyTableSnip_Click(this, new RoutedEventArgs())),
            ["images_to_pdf"] = new("images_to_pdf", "Images to PDF", "Combine JPG, PNG & scans into PDF", false, "", () => CreatePdfFromImages_Click(this, new RoutedEventArgs())),
            ["export_images"] = new("export_images", "Export Page Images", "Save PDF pages as crisp PNG / JPG", true, "Select PDF to Export as Images", () => ExportPagesAsImages_Click(this, new RoutedEventArgs())),
            ["security"] = new("security", "Protect / Unlock", "AES-256 encryption or remove lock", true, "Select PDF to Protect or Unlock", () => SecurityPdf_Click(this, new RoutedEventArgs())),
            ["edit_text"] = new("edit_text", "Edit Text (In-Place)", "Edit, resize or delete text inline", true, "Select PDF to Edit Text", () => EditTextMode_Click(this, new RoutedEventArgs()), IsBeta: true),
            ["office_to_pdf"] = new("office_to_pdf", "Office & Web to PDF", "Convert Word, Excel, PPTX, MD & HTML", false, "", () => OfficeToPdf_Click(this, new RoutedEventArgs())),
            ["batch_studio"] = new("batch_studio", "Batch Processing Studio", "Compress, OCR, Bates & redact folders", false, "", () => BatchStudio_Click(this, new RoutedEventArgs())),
            ["reconcile"] = new("reconcile", "Reconcile Documents", "Match PDF, Excel & CSV ledgers offline", false, "", () => ReconcileDocuments_Click(this, new RoutedEventArgs()), IsBeta: true),
            ["pdfa"] = new("pdfa", "Convert to PDF/A", "ISO 19005 archival PDF/A-1b & 2b", true, "Select PDF to Archive as PDF/A", () => ConvertToPdfA_Click(this, new RoutedEventArgs())),
            ["ai_mcp"] = new("ai_mcp", "AI & MCP Studio", "Opt-in AI chat & Redaction Firewall", false, "", () => SetAiSidebarVisible(true), IsBeta: true),
        };

        string[] defaultOrder = ["merge", "split", "compress", "sign", "redact", "excel"];
        var topUsed = ToolUsageStore.GetTopUsed(6);
        var usageMap = topUsed.ToDictionary(x => x.Key, x => x.Count, StringComparer.OrdinalIgnoreCase);

        var chosen = new List<HomeQuickToolDef>();
        var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int frequentCount = 0;

        foreach (var (key, _) in topUsed)
        {
            if (chosen.Count >= 6) break;
            if (catalog.TryGetValue(key, out HomeQuickToolDef? def) && usedKeys.Add(key))
            {
                chosen.Add(def);
                frequentCount++;
            }
        }
        foreach (string defKey in defaultOrder)
        {
            if (chosen.Count >= 6) break;
            if (catalog.TryGetValue(defKey, out HomeQuickToolDef? def) && usedKeys.Add(defKey))
                chosen.Add(def);
        }

        HomeQuickSectionTitle.Text = frequentCount > 0 ? "Quick Start & Most Used Tools" : "Quick Start Tools";
        ResetQuickToolsBtn.Visibility = frequentCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        int columns = Math.Clamp(HomeQuickCardsGrid.Columns, 1, 3);
        HomeQuickCardsGrid.Rows = (int)Math.Ceiling(chosen.Count / (double)columns);

        for (int i = 0; i < chosen.Count; i++)
        {
            HomeQuickToolDef item = chosen[i];
            int col = i % columns;
            int row = i / columns;
            double mL = col == 0 ? 0 : 6;
            double mR = col == columns - 1 ? 0 : 6;
            double mB = row < HomeQuickCardsGrid.Rows - 1 ? 10 : 0;

            var cardStack = new StackPanel();
            var topRow = new DockPanel { LastChildFill = false };
            string vecData = item.Key switch
            {
                "merge" => "M4,4 H11 V13 H4 Z M13,11 H20 V20 H13 Z M11,8 H15 V11",
                "split" => "M4,4 H10 V20 H4 Z M14,4 H20 V20 H14 Z M12,2 V22",
                "compress" => "M4,12 H10 M7.5,9.5 L10,12 L7.5,14.5 M20,12 H14 M16.5,9.5 L14,12 L16.5,14.5 M12,4 V20",
                "excel" => "M4,4 H20 V20 H4 Z M4,9.5 H20 M4,15 H20 M10,4 V20",
                "word" => "M5,3 H15 L19,7 V21 H5 Z M8,11 H16 M8,15 H16 M8,18 H13",
                "sign" => "M12,3 A7,7 0 1 0 12.01,3 Z M9,10 L11.2,12.2 L15.5,7.8 M8.5,16 L7.5,21 L12,19 L16.5,21 L15.5,16",
                "redact" or "bulk_redact" => "M5,3 H15 L19,7 V21 H5 Z M8,9 H13 M7,12.5 H17 M8,17 H15",
                "annexure" => "M5,4 H17 V18 H5 Z M8,20 H19 V7 M8,9 H14 M8,13 H14",
                "ocr" => "M4,8 V5 A1,1 0 0 1 5,4 H8 M16,4 H19 A1,1 0 0 1 20,5 V8 M4,16 V19 A1,1 0 0 0 5,20 H8 M16,20 H19 A1,1 0 0 0 20,19 V16 M7,12 H17",
                "print" => "M7,8 V3 H17 V8 M4,8 H20 V16 H17 M7,16 H4 V8 M7,13 H17 V21 H7 Z",
                "edit_text" => "M4,5.5 H16 M10,5.5 V19 M16,11.5 L20,15.5 L15,20.5 H11 V16.5 Z",
                _ => "M6,3 H14.5 L19,7.5 V20 H6 Z M14,3 V8 H19"
            };
            Color tileAccent = KoraKagazTheme.GetAccentColor(_isDark);
            var iconCanvas = new Canvas { Width = 24, Height = 24 };
            iconCanvas.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(vecData),
                Stroke = new SolidColorBrush(tileAccent),
                StrokeThickness = 1.85,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Fill = Brushes.Transparent
            });
            var iconTile = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Color.FromArgb(_isDark ? (byte)32 : (byte)20, tileAccent.R, tileAccent.G, tileAccent.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(_isDark ? (byte)70 : (byte)52, tileAccent.R, tileAccent.G, tileAccent.B)),
                BorderThickness = new Thickness(1),
                Child = new Viewbox { Width = 19, Height = 19, Child = iconCanvas }
            };
            DockPanel.SetDock(iconTile, Dock.Left);
            topRow.Children.Add(iconTile);

            bool hasMostUsed = usageMap.TryGetValue(item.Key, out int useCnt) && useCnt >= 2;
            if (hasMostUsed || item.IsBeta)
            {
                var badgeStrip = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                if (item.IsBeta)
                    badgeStrip.Children.Add(DialogChrome.CreateBetaBadge(compact: true, margin: new Thickness(0, 0, hasMostUsed ? 5 : 0, 0)));
                if (hasMostUsed)
                {
                    var mostTxt = new TextBlock
                    {
                        Text = $"Most Used • {useCnt}×",
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold
                    };
                    mostTxt.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazBetaFgBrush");
                    var mostPill = new Border
                    {
                        CornerRadius = new CornerRadius(99),
                        Padding = new Thickness(7, 1.5, 7, 1.5),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = mostTxt
                    };
                    mostPill.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBgBrush");
                    badgeStrip.Children.Add(mostPill);
                }
                DockPanel.SetDock(badgeStrip, Dock.Right);
                topRow.Children.Add(badgeStrip);
            }

            cardStack.Children.Add(topRow);
            cardStack.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 14.5,
                Margin = new Thickness(0, 8, 0, 2),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            cardStack.Children.Add(new TextBlock
            {
                Text = item.Subtitle,
                FontSize = 11.5,
                Opacity = 0.70,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var card = new Border
            {
                Margin = new Thickness(mL, 0, mR, mB),
                Padding = new Thickness(14, 11, 14, 11),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                MinHeight = 92,
                Cursor = Cursors.Hand,
                Focusable = true,
                Child = cardStack
            };
            KeyboardNavigation.SetIsTabStop(card, true);
            AutomationProperties.SetName(card, $"{item.Title}. {item.Subtitle}");
            card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            card.RequestBringIntoView += (_, re) => { if (Mouse.LeftButton == MouseButtonState.Pressed || card.IsMouseOver) re.Handled = true; };
            card.MouseEnter += (_, _) =>
            {
                card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceHoverBrush");
                card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentSoftBorderBrush");
            };
            card.MouseLeave += (_, _) =>
            {
                if (!card.IsKeyboardFocused)
                {
                    card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
                    card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
                }
            };
            card.GotKeyboardFocus += (_, _) =>
            {
                card.BorderThickness = new Thickness(2);
                card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazFocusRingBrush");
                card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceHoverBrush");
            };
            card.LostKeyboardFocus += (_, _) =>
            {
                card.BorderThickness = new Thickness(1);
                card.SetResourceReference(Border.BorderBrushProperty, card.IsMouseOver ? "KoraKagazAccentSoftBorderBrush" : "KoraKagazBorderBrush");
                if (!card.IsMouseOver) card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
            };
            void ActivateCard()
            {
                if (!item.NeedsDoc || EnsurePdfForHomeQuickTool(item.PickerPrompt))
                    item.Invoke();
            }
            card.MouseLeftButtonUp += (_, _) => ActivateCard();
            card.KeyDown += (_, e) =>
            {
                if (e.Key is Key.Enter or Key.Space)
                {
                    e.Handled = true;
                    ActivateCard();
                }
            };

            HomeQuickCardsGrid.Children.Add(card);
        }
    }

    private void SupportReport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SupportReportDialog { Owner = this };
        dlg.ShowDialog();
    }

    private void BulkRedactZip_Click(object sender, RoutedEventArgs e) => OpenBulkRedactZipDialog(null);

    internal void OpenBulkRedactZipDialog(IReadOnlyList<string>? initialPaths)
    {
        ToolUsageStore.Record("bulk_redact");
        var dlg = new MultiFormatRedactDialog(initialPaths) { Owner = this };
        dlg.ShowDialog();
    }

    private void OpenExportPdfHub_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        var dlg = new ToolHubDialog(
            "export_pdf",
            "Export PDF — Choose Output Format",
            $"Export \"{_activeView.Engine.FileName}\" 100% offline with zero cloud uploads:",
            [
                new("word", "Word Document (.docx)", "Editable layouts, fonts, tables & bilingual OCR", Color.FromRgb(29, 78, 216), "W"),
                new("excel", "Excel Workbook (.xlsx)", "Smart tables with live =SUM() & row formulas", Color.FromRgb(21, 128, 61), "X"),
                new("pptx", "PowerPoint Presentation (.pptx)", "Editable slide deck preserving page aspect", Color.FromRgb(194, 65, 12), "P"),
                new("html", "HTML Web Page (.html)", "Clean self-contained semantic HTML5", Color.FromRgb(234, 88, 12), "</>"),
                new("markdown", "Markdown Document (.md)", "Structured headings, lists & GFM tables", Color.FromRgb(71, 85, 105), "MD"),
                new("images", "Page Images (PNG / JPG)", "High-DPI lossless PNG or compressed JPEG", Color.FromRgb(13, 148, 136), "IMG"),
            ]) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        switch (dlg.SelectedKey)
        {
            case "word": ExportWord_Click(sender, e); break;
            case "excel": ExportExcel_Click(sender, e); break;
            case "pptx": ExportPowerPoint_Click(sender, e); break;
            case "html": ExportHtml_Click(sender, e); break;
            case "markdown": ExportMarkdown_Click(sender, e); break;
            case "images": ExportPagesAsImages_Click(sender, e); break;
        }
    }

    private void OpenCreatePdfHub_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ToolHubDialog(
            "create_pdf",
            "Create / Convert Files to PDF",
            "Convert Office documents, web files, or images into crisp PDFs 100% offline:",
            [
                new("office", "Office & Web Files → PDF", "Convert .docx, .xlsx, .pptx, .md, .html, .csv & .txt", Color.FromRgb(37, 99, 235), "DOC"),
                new("images", "Images → PDF", "Combine JPG, PNG, TIFF, BMP & WebP scans into one PDF", Color.FromRgb(5, 150, 105), "IMG"),
            ]) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (dlg.SelectedKey == "office") OfficeToPdf_Click(sender, e);
        else if (dlg.SelectedKey == "images") CreatePdfFromImages_Click(sender, e);
    }

    private void OpenPageSetupHub_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        var dlg = new ToolHubDialog(
            "page_setup",
            "Page Setup, Stamping & Cleanup",
            $"Prepare \"{_activeView.Engine.FileName}\" for filing, court bundles, or printing:",
            [
                new("bates", "Headers, Footers & Bates Numbering", "Add page numbers, dates, filenames & sequential Bates stamps", Color.FromRgb(8, 145, 178), "B#"),
                new("watermark", "Add Text Watermark", "Stamp CONFIDENTIAL, DRAFT, or custom diagonal overlays", Color.FromRgb(2, 132, 199), "WM"),
                new("crop", "Crop & Trim Margins", "Trim whitespace borders with live visual crop frame", Color.FromRgb(15, 118, 110), "CR"),
                new("deskew", "Deskew Scans & Normalize to A4", "Straighten tilted scans, whiten backgrounds & standardize A4", Color.FromRgb(13, 148, 136), "A4"),
            ]) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        switch (dlg.SelectedKey)
        {
            case "bates": HeaderFooter_Click(sender, e); break;
            case "watermark": Watermark_Click(sender, e); break;
            case "crop": CropPages_Click(sender, e); break;
            case "deskew": NormalizeDeskew_Click(sender, e); break;
        }
    }

    private void OpenBookmarksLinksHub_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        var dlg = new ToolHubDialog(
            "bookmarks_links",
            "Bookmarks & Clickable Hyperlinks",
            $"Edit navigation outlines and links in \"{_activeView.Engine.FileName}\":",
            [
                new("bookmarks", "Manage Bookmarks (TOC)", "Add, rename, reorder & save document outline bookmarks", Color.FromRgb(220, 38, 56), "TOC"),
                new("links", "Manage Clickable Hyperlinks", "Add, edit or delete external URLs & internal page jumps", Color.FromRgb(2, 132, 199), "URL"),
            ]) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (dlg.SelectedKey == "bookmarks") ManageBookmarks_Click(sender, e);
        else if (dlg.SelectedKey == "links") ManageLinks_Click(sender, e);
    }

    private void OpenStampsPhotosHub_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        var dlg = new ToolHubDialog(
            "stamps_photos",
            "Stamps, Seals & Photos",
            "Place date-stamped text seals, reusable saved images, or edit photos with background removal:",
            [
                new("photo", "Insert & Edit Photo / Saved Stamps Library", "Place saved seals/signatures or import with Photo Studio cutout", Color.FromRgb(37, 99, 235), "IMG"),
                new("stamp", "Place Text Stamp (Approved / Verified / Draft)", "Choose preset or custom bordered vector stamp with today's date", Color.FromRgb(59, 130, 246), "ST"),
            ]) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        if (dlg.SelectedKey == "photo") InsertImage_Click(sender, e);
        else if (dlg.SelectedKey == "stamp") StampMode_Click(sender, e);
    }

    private void CopyTableSnip_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("table_snip");
        if (!EnsureViewerActive()) return;
        _activeView.SetToolMode(_activeView.ToolMode == PdfToolMode.CopyTable ? PdfToolMode.Select : PdfToolMode.CopyTable);
        SyncToolbar();
    }

    private void QuickSumSnip_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        _activeView.SetToolMode(_activeView.ToolMode == PdfToolMode.QuickSum ? PdfToolMode.Select : PdfToolMode.QuickSum);
        SyncToolbar();
    }

    private void CopyTableToWordSnip_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("table_snip");
        if (!EnsureViewerActive()) return;
        _activeView.SetCopyTableMode(wordPreferred: true, openPreview: true);
        SyncToolbar();
    }

    private void AnnexureCompiler_Click(object sender, RoutedEventArgs e) => OpenAnnexureCompilerDialog(null);

    internal void OpenAnnexureCompilerDialog(IReadOnlyList<string>? initialPaths)
    {
        ToolUsageStore.Record("annexure");
        var dlg = new AnnexureCompilerDialog(initialPaths) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.CompiledOutputFiles.Count > 0)
        {
            string? firstPdf = dlg.CompiledOutputFiles.FirstOrDefault(f => File.Exists(f) && f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
            if (firstPdf is not null)
                OpenPdfFile(firstPdf);
            else if (File.Exists(dlg.CompiledOutputFiles[0]))
            {
                string? dir = Path.GetDirectoryName(dlg.CompiledOutputFiles[0]);
                if (!string.IsNullOrEmpty(dir))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }
    }

    private async void CreatePdfFromImages_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("images_to_pdf");
        var dlg = new ImagesToPdfDialog { Owner = this };
        if (dlg.ShowDialog() != true || dlg.SelectedImagePaths.Count == 0) return;

        var sfd = new SaveFileDialog
        {
            Title = "Save PDF Created from Images",
            FileName = Path.GetFileNameWithoutExtension(dlg.SelectedImagePaths[0]) + ".pdf",
            Filter = "PDF Document (*.pdf)|*.pdf"
        };
        if (sfd.ShowDialog(this) != true) return;

        string outPath = sfd.FileName;
        bool conflictOpen = _tabs.Any(t => string.Equals(t.Engine.FilePath, outPath, StringComparison.OrdinalIgnoreCase))
            || IsFileOpenInOtherWindow(outPath, diskHash: null, out _, out _);
        if (conflictOpen)
        {
            MessageBox.Show(this, $"\"{Path.GetFileName(outPath)}\" is currently open in a tab or window.\n\nClose that tab first or choose a different filename.", "File Open Elsewhere", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var imgPaths = dlg.SelectedImagePaths;
        var pageMode = dlg.PageMode;
        double marginPt = dlg.MarginPt;
        try
        {
            await RunBusyTaskAsync($"Building PDF from {imgPaths.Count} image(s)...", ct =>
            {
                byte[] pdfBytes = ImagePdfService.CreatePdfFromImageFiles(imgPaths, pageMode, marginPt, ct);
                ct.ThrowIfCancellationRequested();
                PdfOperations.SaveAtomic(outPath, pdfBytes);
                return true;
            });
            OpenPdfFile(outPath);
            _activeView.ShowToast($"Created {imgPaths.Count}-page PDF from images");
        }
        catch (OperationCanceledException)
        {
            _activeView.ShowToast("Images to PDF cancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Convert", "CreatePdfFromImages failed", ex);
            MessageBox.Show(this, $"Could not create PDF from images: {ex.Message}", "Images to PDF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ExportPagesAsImages_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("export_images");
        if (!EnsureViewerActive() || _activeView.Engine is null) return;
        PdfEngine eng = _activeView.Engine;

        var dlg = new ExportImagesDialog(eng.FileName, eng.PageCount, _activeView.CurrentPage) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.SelectedPages.Count == 0) return;

        var folderDlg = new OpenFolderDialog { Title = "Select Folder to Save Exported Page Images" };
        if (folderDlg.ShowDialog(this) != true) return;

        string outFolder = folderDlg.FolderName;
        string stem = Path.GetFileNameWithoutExtension(eng.FileName);
        string? pwd = eng.OpenedPassword;
        var pages = dlg.SelectedPages;
        int dpi = dlg.SelectedDpi;
        bool asJpeg = dlg.ExportAsJpeg;
        try
        {
            var imgProg = new Progress<string>(msg => UpdateTaskProgress(msg));
            List<string> saved = await RunBusyAsync($"Exporting {pages.Count} page image(s)...", async ct =>
            {
                byte[] raw = await Task.Run(() => eng.RawBytes, ct);
                return await ImagePdfService.ExportPagesToImagesAsync(raw, pwd, pages, outFolder, stem, dpi: dpi, asJpeg: asJpeg, progress: imgProg, ct: ct);
            });
            _activeView.ShowToast($"Exported {saved.Count} page image(s) at {dpi} DPI");
            if (MessageBox.Show(this, $"Exported {saved.Count} image(s) to:\n{outFolder}\n\nOpen the output folder now?", "Export Images Complete", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                    psi.ArgumentList.Add(outFolder);
                    System.Diagnostics.Process.Start(psi);
                }
                catch (Exception ex) { AppLogger.Warn("Convert", "Open exported images folder failed", ex.Message); }
            }
        }
        catch (OperationCanceledException)
        {
            _activeView.ShowToast("Image export cancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Convert", "ExportPagesAsImages failed", ex);
            MessageBox.Show(this, $"Image export failed: {ex.Message}", "Export Images", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void StatusOcrLang_Click(object sender, RoutedEventArgs e)
    {
        if (_activeView.Engine is not null)
        {
            OcrPdf_Click(this, new RoutedEventArgs());
        }
        else
        {
            var dlg = new OcrDialog("Default OCR Settings", 1, 1) { Owner = this };
            dlg.ShowDialog();
        }
        SyncToolbar();
    }

    private async void CaptureUiAudit_Click(object sender, RoutedEventArgs e)
    {
#if INCLUDE_QA_TOOLS
        try
        {
            string outDir = await UiAuditCapture.RunInteractiveCaptureAsync(this);
            MessageBox.Show(
                this,
                $"Captured UI audit snapshots and report in:\n{outDir}\n\nReview '00_UI_AUDIT_ALL_SNAPSHOTS.pdf' and 'audit_report.txt'.",
                "UI Audit Capture Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppLogger.Error("UiAudit", "Interactive UI capture failed", ex);
            MessageBox.Show(this, $"UI capture failed: {ex.Message}", "UI Audit Capture", MessageBoxButton.OK, MessageBoxImage.Error);
        }
#else
        await Task.CompletedTask;
        MessageBox.Show(this, "UI Audit Capture tools are stripped from production release builds.", "Production Build", MessageBoxButton.OK, MessageBoxImage.Information);
#endif
    }


    // -----------------------------------------------------------------------
    // Compare, Command Palette, Inspector & Shell Integration
    // -----------------------------------------------------------------------

    private void ComparePdfs_Click(object sender, RoutedEventArgs e)
    {
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;
        var others = _tabs.Select(t => t.Engine).Where(x => !ReferenceEquals(x, eng)).ToList();
        var dlg = new PdfCompareDialog(eng, others) { Owner = this };
        dlg.ShowDialog();
    }

    private void ReconcileDocuments_Click(object sender, RoutedEventArgs e)
    {
        ToolUsageStore.Record("reconcile");
        PdfEngine? active = _activeView.Engine;
        var others = _tabs.Select(t => t.Engine).Where(x => !ReferenceEquals(x, active)).ToList();
        var dlg = new ReconciliationDialog(active, others, (targetEng, pageIdx) =>
        {
            int tabIdx = _tabs.FindIndex(t => ReferenceEquals(t.Engine, targetEng));
            if (tabIdx >= 0)
            {
                if (_showingHome || _showingOrganizeGrid) SetHomeVisible(false);
                if (ReferenceEquals(SplitView.Engine, targetEng))
                    SplitView.ScrollToPage(pageIdx + 1);
                else
                {
                    if (tabIdx != _activeTabIndex) ActivateTab(tabIdx, forcePrimary: true);
                    PrimaryView.ScrollToPage(pageIdx + 1);
                }
            }
        }) { Owner = this };
        dlg.ShowDialog();
    }

    private async void DocumentInspector_Click(object sender, RoutedEventArgs e)
    {
        PdfEngine? eng = _activeView.Engine;
        if (eng is null) return;
        try
        {
            PdfDocumentInspection info = await RunBusyTaskAsync("Inspecting PDF structure...", () => PdfFormService.InspectDocument(eng));

            var dlg = new PdfInspectorDialog(info) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ExtractImagesRequested)
            {
                var folderDlg = new OpenFolderDialog { Title = "Select Folder to Save Extracted Images" };
                if (folderDlg.ShowDialog(this) != true) return;
                string outFolder = folderDlg.FolderName;
                string stem = Path.GetFileNameWithoutExtension(eng.FileName);
                string? pwd = eng.OpenedPassword;
                int count = await RunBusyTaskAsync("Extracting embedded images...", () =>
                    PdfFormService.ExtractAllEmbeddedImages(eng.RawBytes, pwd, outFolder, stem));
                _activeView.ShowToast($"Extracted {count} image(s) to {Path.GetFileName(outFolder)}");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Inspector", "Document inspection failed", ex);
            MessageBox.Show(this, $"Inspection failed: {ex.Message}", "Document Inspector", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void WindowsIntegration_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new WindowsIntegrationDialog { Owner = this };
        dlg.ShowDialog();
    }

    private void NewWindow_Click(object sender, RoutedEventArgs e)
    {
        var win = new MainWindow();
        if (win.IsDarkTheme != _isDark) win.ToggleTheme();
        win.Show();
    }

    private void CommandPalette_Click(object sender, RoutedEventArgs e)
    {
        var entries = BuildCommandPaletteEntries();
        int totalPages = _activeView.PageCount;
        var dlg = new CommandPaletteDialog(entries, totalPages, pg =>
        {
            if (EnsureViewerActive()) _activeView.ScrollToPage(pg);
        }) { Owner = this };

        if (dlg.ShowDialog() == true)
        {
            if (dlg.JumpPageNumber is int pg && EnsureViewerActive())
                _activeView.ScrollToPage(pg);
            else
                dlg.SelectedEntry?.Execute();
        }
    }

    internal List<PaletteEntry> BuildCommandPaletteEntries()
    {
        var list = new List<PaletteEntry>();
        bool hasDoc = _activeView.Engine is not null;

        for (int i = 0; i < _tabs.Count; i++)
        {
            int idx = i;
            list.Add(new PaletteEntry("Tab", $"Switch to {_tabs[i].Engine.FileName}", "tab document switch", null, () => ActivateTab(idx)));
        }

        list.Add(new PaletteEntry("File", "Open PDF...", "open file browse", "Ctrl+O", () => Open_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("File", "New KoraKagaz Window", "window detach multi", null, () => NewWindow_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("File", "Merge PDFs...", "combine join", null, () => MergePdfs_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("Convert", "Office & Web to PDF (Beta)...", "docx xlsx md html csv txt offline beta", null, () => OfficeToPdf_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("Batch", "Batch Processing Studio (Beta)...", "batch folder queue compress bates ocr redact beta", null, () => BatchStudio_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("App", "Settings & Privacy...", "settings preferences dsc cache recovery offline", "Ctrl+,", () => Settings_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("App", "Check for App Updates & Changelog...", "update upgrade release changelog beta prerelease version download", null, () => CheckForAppUpdates_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("App", "Engines & Dependencies...", "engines dependencies updater version check install vc++ tesseract pdfium", null, () => EnginesAndDependencies_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("Redact", "Bulk Auto-Redactor — ZIP & Office (Beta)...", "zip folder batch redact scrub qr placeholder beta", null, () => BulkRedactZip_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("Organize", "Annexure Compiler (Beta)...", "annexure compile 5mb duplicate dhash bates filing beta", null, () => AnnexureCompiler_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("Compare", "Reconcile Documents — PDF / Excel / CSV (Beta)...", "reconcile match ledger bank gst variance excel csv beta", null, () => ReconcileDocuments_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("AI & MCP", "AI Assistant Sidebar & Privacy Firewall (Opt-In)", "ai chat mcp server translate redact ollama gemini", "Ctrl+Shift+A", () => SetAiSidebarVisible(!_aiSidebarVisible)));
        list.Add(new PaletteEntry("AI & MCP", "Configure AI Provider & Local MCP Server...", "ai settings mcp bearer token ollama gemini firewall", null, () => AiConfigure_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("Convert", "Create PDF from Images (JPG/PNG/TIFF)...", "images to pdf scan jpg png", null, () => CreatePdfFromImages_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("System", "Windows Shell & Default PDF Integration", "register explorer default app", null, () => WindowsIntegration_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("Help", "Keyboard Shortcuts Reference", "hotkeys keys", "F1", () => KeyboardShortcuts_Click(this, new RoutedEventArgs())));
        list.Add(new PaletteEntry("Help", "Report Issue & Support Diagnostic Log", "bug report support diagnostics log", null, () => SupportReport_Click(this, new RoutedEventArgs())));

        if (hasDoc)
        {
            list.Add(new PaletteEntry("Print", "Pro Print Studio (Duplex / Booklet / Eco)", "print nup duplex booklet", "Ctrl+P", () => Print_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Edit", "Edit Text (In-Place) (Beta)", "edit text replace typo hindi unicode beta", "Ctrl+Shift+E", () => EditTextMode_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Organize", "Manage Bookmarks (TOC Editor)", "bookmarks outline toc add rename", "", () => ManageBookmarks_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Page Prep", "Deskew Scans & Normalize to A4", "deskew straighten scan a4 normalize", "", () => NormalizeDeskew_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Organize", "Manage Clickable Hyperlinks", "link url uri goto jump", "", () => ManageLinks_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Edit", "Form & Signature Designer (Beta)", "form designer empty signature box field checkbox dropdown beta", "", () => FormDesigner_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Compare", "Compare Two PDFs (Visual + Text Diff)", "diff compare revisions", null, () => ComparePdfs_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Inspect", "Document Inspector & Extract Images", "inspect images metadata", null, () => DocumentInspector_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Edit", "Insert & Edit Photo (Crop & Background Removal)", "photo image logo bg remove", null, () => InsertImage_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Copy Table to Word & Excel (Drag-Select Snip)", "snip table clipboard word excel tsv html", "Ctrl+Alt+T", () => CopyTableSnip_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Quick-Sum Tally Snip (Instant Count / Sum / Avg)", "quick sum tally total numbers calculator snip audit", "Ctrl+Alt+S", () => QuickSumSnip_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Search", "Power Search Across All Open Tabs (Snippets / Regex)", "find search all tabs regex whole word snippets", "Ctrl+Shift+F", () => { if (EnsureViewerActive()) _activeView.OpenSearchBar(allTabs: true, showResultsPanel: true); }));
            list.Add(new PaletteEntry("Convert", "Copy Table to Word (Formatted Table Snip)", "snip table word docx html clipboard", null, () => CopyTableToWordSnip_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Export PDF Pages as Images (PNG / JPG)...", "export pages png jpg dpi images", null, () => ExportPagesAsImages_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Edit", "Toggle Markup & Drawing Toolbar", "ink rect arrow text", "M", () => MarkupBar_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Organize", "Organize Pages Grid", "reorder rotate delete", "Ctrl+Shift+O", () => OrganizeGrid_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Organize", "Split PDF (Ranges / Pages / Size)", "split divide chunk", null, () => SplitPdf_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Organize", "Extract Pages...", "extract subset export pages odd even", null, () => ExtractPages_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Organize", "Insert PDF Pages...", "insert inject add pages", null, () => InsertPages_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Edit", "Place Text Stamp (Approved / Verified / Draft)", "stamp approved verified draft confidential seal", "S", () => StampMode_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Security", "Verify Digital Signatures (DSC)", "verify signatures trust tamper chain certificate", null, () => VerifySignatures_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Organize", "Detach Current Tab to New Window", "detach tear tab window", null, () => { if (_activeTabIndex >= 0) DetachTabToNewWindow(_activeTabIndex); }));
            list.Add(new PaletteEntry("Page Prep", "Headers, Footers & Bates Numbering", "bates page number", null, () => HeaderFooter_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Page Prep", "Add Text Watermark", "confidential draft", null, () => Watermark_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Page Prep", "Crop Pages / Trim Margins", "crop trim", null, () => CropPages_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Page Prep", "Flatten Annotations & Forms", "flatten lock", null, () => FlattenAnnotations_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Page Prep", "Sanitize & Clean Metadata", "privacy strip clean", null, () => SanitizePdf_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Security", "Auto-Redact PII / Keywords (Permanent)", "pan gstin din redact", null, () => RedactPii_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Security", "Sign PDF (DSC / Certificate)", "dsc sign token", null, () => SignPdf_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Security", "Protect / Unlock PDF (AES-256)", "password encrypt", null, () => SecurityPdf_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Compress PDF (Lossless / Portal Ready)", "shrink size optimize", null, () => CompressPdf_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Offline OCR (Searchable PDF)", "ocr scan text", null, () => OcrPdf_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Export to Word (.docx)", "word docx", null, () => ExportWord_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Export to Excel (.xlsx)", "excel xlsx formulas", null, () => ExportExcel_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Export to PowerPoint (.pptx)", "powerpoint pptx slides deck", null, () => ExportPowerPoint_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Export to HTML (.html)", "html web semantic", null, () => ExportHtml_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Export to Markdown (.md)", "markdown md gfm", null, () => ExportMarkdown_Click(this, new RoutedEventArgs())));
            list.Add(new PaletteEntry("Convert", "Convert to PDF/A (Archival ISO 19005)", "pdfa pdf/a archive iso compliance", null, () => ConvertToPdfA_Click(this, new RoutedEventArgs())));

            foreach (BookmarkItem bm in _activeView.Engine!.GetBookmarks().Take(12))
            {
                int targetPg = bm.PageIndex + 1;
                if (targetPg >= 1)
                    list.Add(new PaletteEntry("Bookmark", $"{bm.Title} (p.{targetPg})", "bookmark section", null, () => { if (EnsureViewerActive()) _activeView.ScrollToPage(targetPg); }));
            }
        }
        return list;
    }

    private void AuditLog_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AuditLogDialog { Owner = this };
        dlg.ShowDialog();
    }

    private void TabsScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        TabsScroller.ScrollToHorizontalOffset(Math.Max(0, TabsScroller.HorizontalOffset - e.Delta * 0.42));
    }

    private void ToolsSidebarScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        double next = Math.Clamp(ToolsSidebarScroll.VerticalOffset - e.Delta * 0.35, 0.0, ToolsSidebarScroll.ScrollableHeight);
        ToolsSidebarScroll.ScrollToVerticalOffset(next);
    }

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.SetSidebarVisible(!_activeView.SidebarVisible); }
    private void PrevPage_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.ScrollToPage(_activeView.CurrentPage - 1); }
    private void NextPage_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.ScrollToPage(_activeView.CurrentPage + 1); }
    private void Undo_Click(object sender, RoutedEventArgs e) => UndoOrRedo(isRedo: false);
    private void Redo_Click(object sender, RoutedEventArgs e) => UndoOrRedo(isRedo: true);
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_activeView.Engine is not null)
            SaveDocument(_activeView.Engine, FindTabForEngine(_activeView.Engine), saveAs: _defaultSaveAsCopy, promptSaveChoice: !_defaultSaveAsCopy);
    }
    private void ExtractPages_Click(object sender, RoutedEventArgs e) => ExtractPagesFromView(_activeView, _activeView.CurrentPage);
    private void InsertPages_Click(object sender, RoutedEventArgs e) => InsertPagesIntoView(_activeView, _activeView.CurrentPage);
    private void ZoomIn_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.SetZoom(_activeView.Zoom * 1.15); }
    private void ZoomOut_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.SetZoom(_activeView.Zoom / 1.15); }
    private void FitWidth_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.FitWidth(); }
    private void FitPage_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.FitPage(); }
    private void Rotate_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) { MotionEffects.SpinQuarterTurn(RotateIconRot); _activeView.RotateClockwise(); } }
    private void Search_Click(object sender, RoutedEventArgs e) { if (EnsureViewerActive()) _activeView.OpenSearchBar(); }
    private void Print_Click(object sender, RoutedEventArgs e) { ToolUsageStore.Record("print"); _activeView.PrintDocument(); }

    private void Highlight_Click(object sender, RoutedEventArgs e)
    {
        if (EnsureViewerActive()) _activeView.HighlightSelection(Color.FromRgb(255, 232, 68));
    }

    private void MarkupBar_Click(object sender, RoutedEventArgs e)
    {
        if (_activeView.Engine is null) { MarkupBarToggle.IsChecked = false; return; }
        if (_showingHome || _showingOrganizeGrid) SetHomeVisible(false);
        _activeView.SetMarkupBarVisible(!_activeView.MarkupBarOpen);
    }

    private void CommentsSidebar_Click(object sender, RoutedEventArgs e)
    {
        if (_activeView.Engine is null) { CommentsBarToggle.IsChecked = false; return; }
        if (_showingHome || _showingOrganizeGrid) SetHomeVisible(false);
        bool openComments = !_activeView.CommentsSidebarOpen;
        if (openComments && _toolsSidebarVisible) SetToolsSidebarVisible(false, refitAfter: false);
        if (openComments && _aiSidebarVisible) SetAiSidebarVisible(false, refitAfter: false);
        _activeView.SetCommentsSidebarVisible(openComments);
    }

    private void NoteMode_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        _activeView.SetToolMode(_activeView.ToolMode == PdfToolMode.AddNote ? PdfToolMode.Select : PdfToolMode.AddNote);
    }

    private void InsertImage_Click(object sender, RoutedEventArgs e) => InsertImageIntoView(_activeView);

    private void InsertImageIntoView(PdfViewControl view)
    {
        if (view.Engine is null) return;
        var libDlg = new SavedImageLibraryDialog { Owner = this };
        if (libDlg.ShowDialog() != true || libDlg.Action == SavedImageLibraryAction.Cancel)
            return;

        if (libDlg.Action == SavedImageLibraryAction.PlaceSaved && libDlg.SelectedBitmap is not null)
        {
            if (_showingHome || _showingOrganizeGrid) SetHomeVisible(false);
            view.StartInteractiveImagePlacement(libDlg.SelectedBitmap, libDlg.SelectedName, originalSource: libDlg.SelectedBitmap, editConfig: null);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Select Image to Insert into PDF",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var rawBmp = PdfOperations.LoadImageFromFile(dlg.FileName);
            string fileName = Path.GetFileName(dlg.FileName);
            var studio = new ImageEditorDialog(rawBmp, fileName) { Owner = this };
            if (studio.ShowDialog() != true || studio.ResultImage is null) return;

            if (_showingHome || _showingOrganizeGrid) SetHomeVisible(false);
            view.StartInteractiveImagePlacement(studio.ResultImage, fileName, originalSource: rawBmp, editConfig: studio.ResultConfig);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Annotate", $"Failed to import image '{dlg.FileName}'", ex);
            MessageBox.Show(this, $"Could not load image: {ex.Message}", "Insert Image", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void StampMode_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureViewerActive()) return;
        if (_activeView.ToolMode == PdfToolMode.AddStamp)
        {
            _activeView.SetToolMode(PdfToolMode.Select);
            return;
        }
        var dlg = new StampPickerDialog(_activeView.ActiveStamp) { Owner = this };
        if (dlg.ShowDialog() == true)
            _activeView.SetToolMode(PdfToolMode.AddStamp, dlg.ResultStamp);
        else
            StampModeToggle.IsChecked = false;
    }

}
