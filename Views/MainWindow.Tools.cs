using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace KoraKagaz;

// All tools of the app in one list. The tools panel, the search (Ctrl+K), the quick tools bar and the home screen are made from it,
// so a tool has the same name, icon and explanation everywhere.
public partial class MainWindow
{
    internal sealed record AppTool(string Group, string Key, string Icon, string Name, string What, string Words, string? Keys, bool NeedsPdf, RoutedEventHandler Open);

    private AppTool[]? _tools;

    internal AppTool[] Tools => _tools ??=
    [
        new("Pages", "organize", "organize", "Organize Pages", "Move, turn, copy or delete pages in an overview", "reorder rotate duplicate delete grid", "Ctrl+Shift+O", true, OrganizeGrid_Click),
        new("Pages", "merge", "merge", "Merge PDFs", "Join files and arrange their pages", "combine join", null, false, MergePdfs_Click),
        new("Pages", "split", "split", "Split a PDF", "By page ranges, every few pages, or by size", "parts chunks size", null, false, SplitPdf_Click),
        new("Pages", "compress", "compress", "Compress", "Makes the file smaller and shows the result first", "shrink reduce size mb portal", "Ctrl+Alt+C", false, CompressPdf_Click),
        new("Pages", "annexure", "annexure", "Build a Pack", "Many files as one, with index, page numbers and size limit", "annexure bundle zip compile duplicates", "Ctrl+Alt+A", false, AnnexureCompiler_Click),
        new("Pages", "batch", "batch", "Many Files at Once", "The same step for a whole folder", "batch queue multi", null, false, BatchStudio_Click),
        new("Pages", "repair", "undo", "Repair a PDF", "Rebuilds a damaged file from what can still be read", "damaged broken corrupt fix recover rebuild", null, false, RepairPdf_Click),

        new("Edit", "edit_text", "editText", "Edit Text", "Click a text on the page and change it", "font replace correct", "Ctrl+Shift+E", true, EditTextMode_Click),
        new("Edit", "eraser", "eraser", "Erase an Area", "Removes what is inside a frame and keeps table lines", "whiteout clean delete", "Ctrl+Alt+E", true, EraseRegionMode_Click),
        new("Edit", "tableReflow", "tableReflow", "Delete Table Rows or Columns", "The rest of the table closes the gap", "reflow remove line", "Ctrl+Alt+L", true, TableReflowMode_Click),
        new("Edit", "picture", "image", "Picture or Signature Image", "Place a photo, a seal or a picture of a signature", "photo insert seal png jpg saved stamp", null, true, InsertImage_Click),
        new("Edit", "stamp", "stamp", "Text Stamp", "Approved, Verified, Draft or your own words", "seal date approved verified", null, true, StampMode_Click),
        new("Edit", "forms", "form", "Form Fields", "Add boxes to fill in, to tick or to sign", "acroform checkbox dropdown signature field", null, true, FormDesigner_Click),
        new("Edit", "bookmarks", "bookmark", "Bookmarks", "The list of contents at the side", "toc outline chapters", null, true, ManageBookmarks_Click),
        new("Edit", "links", "link", "Links", "To a web page or another page of this PDF", "url hyperlink jump", null, true, ManageLinks_Click),

        new("Convert", "table", "table", "Copy a Table", "Draw a frame around it, then paste into Excel or Word", "snip excel word cells", "Ctrl+Alt+T", true, CopyTableSnip_Click),
        new("Convert", "sum", "quickSum", "Add Up Numbers", "Draw a frame around a column to see its total", "sum total average count", "Ctrl+Alt+S", true, QuickSumSnip_Click),
        new("Convert", "ocr", "ocr", "Read a Scan (OCR)", "Makes scanned text searchable, English and Hindi", "text recognition searchable", "Ctrl+Alt+O", false, OcrPdf_Click),
        new("Convert", "export", "export", "Export to Word, Excel and More", "Also PowerPoint, web page, Markdown, pictures and PDF/A", "docx xlsx pptx html md images pdfa archive", null, true, OpenExportPdfHub_Click),
        new("Convert", "office", "createPdf", "Office or Web to PDF", "Word, Excel, PowerPoint, HTML and text", "create docx xlsx pptx html csv", null, false, OfficeToPdf_Click),
        new("Convert", "scan", "scanner", "Scan to PDF", "Pages from your scanner as one PDF", "paper device flatbed adf", null, false, ScanToPdf_Click),
        new("Convert", "images", "photos", "Images to PDF", "Photos and scans as one PDF", "create photo jpg png tiff", null, false, CreatePdfFromImages_Click),

        new("Protect", "redact", "redact", "Redact This PDF", "Finds private data and blacks it out for good", "pii pan aadhaar gstin remove", "Ctrl+Alt+R", true, RedactPii_Click),
        new("Protect", "redact_many", "bulkRedact", "Redact Many Files", "Folders and ZIP files with PDF, Word and Excel", "pii bulk zip docx xlsx", null, false, BulkRedactZip_Click),
        new("Protect", "sign", "dsc", "Sign with a Certificate", "With a USB token or a certificate file", "dsc digital signature pfx", "Ctrl+Shift+D", true, SignPdf_Click),
        new("Protect", "verify", "verifySig", "Check Signatures", "Who signed, and was anything changed afterwards", "verify dsc certificate trust", null, true, VerifySignatures_Click),
        new("Protect", "password", "lock", "Password", "Set or remove a password", "protect unlock encrypt decrypt aes permissions", null, true, SecurityPdf_Click),
        new("Protect", "clean", "sanitize", "Remove Hidden Data", "Author, dates, attached files and scripts", "sanitize metadata clean strip", null, true, SanitizePdf_Click),
        new("Protect", "flatten", "flatten", "Make Notes and Forms Permanent", "Nobody can move or change them afterwards", "flatten annotations lock burn", null, true, FlattenAnnotations_Click),

        new("Finish pages", "numbers", "pageSetup", "Headers and Page Numbers", "Also dates, file names and running numbers", "bates footer numbering", null, true, HeaderFooter_Click),
        new("Finish pages", "watermark", "watermark", "Watermark", "Words across every page, such as Draft", "confidential copy overlay", null, true, Watermark_Click),
        new("Finish pages", "crop", "crop", "Crop", "Cut off the margins", "trim border", null, true, CropPages_Click),
        new("Finish pages", "straighten", "straighten", "Straighten Scans", "Turns tilted pages upright and brings them to A4", "deskew normalize whiten tilt", null, true, NormalizeDeskew_Click),

        new("Compare and more", "compare", "diff", "Compare Two PDFs", "Shows what differs between two versions", "diff revision changes", null, true, ComparePdfs_Click),
        new("Compare and more", "reconcile", "reconcile", "Reconcile", "Compares two statements entry by entry", "ledger bank figures match excel csv", null, false, ReconcileDocuments_Click),
        new("Compare and more", "fullscreen", "fullscreen", "Read on the Full Screen", "Only the pages, nothing else. Esc ends it", "presentation present slideshow f11", "F11", true, FullScreen_Click),
        new("Compare and more", "details", "inspector", "Document Details", "Page sizes, fonts and pictures in this PDF", "inspect structure images properties", null, true, DocumentInspector_Click),
        new("Compare and more", "ai", "ai", "AI Assistant Setup", "Choose the AI and what it may see", "mcp ollama gemini openai claude", "Ctrl+Shift+I", false, AiConfigure_Click)
    ];

    private AppTool Tool(string key) => Tools.First(t => t.Key == key);

    // ----- Tools panel at the right -----

    private bool _toolsPanelBuilt;
    private readonly List<(TextBlock Header, List<(AppTool Tool, Button Row)> Rows)> _toolGroups = [];
    private readonly TextBlock _noToolText = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 24, 0, 0), Visibility = Visibility.Collapsed };

    private static bool Fits(string search, params string?[] texts)
        => search.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => texts.Any(t => t?.Contains(word, StringComparison.OrdinalIgnoreCase) == true));

    private void RebuildToolsSidebar(string filter = "")
    {
        if (ToolsSidebarPanel is null) return;
        if (!_toolsPanelBuilt)
        {
            _toolsPanelBuilt = true;
            foreach (IGrouping<string, AppTool> group in Tools.GroupBy(t => t.Group))
            {
                TextBlock header = HomeText(group.Key, 11, "KoraKagazInk3Brush", FontWeights.SemiBold);
                ToolsSidebarPanel.Children.Add(header);
                var rows = new List<(AppTool, Button)>();
                foreach (AppTool tool in group)
                {
                    Button row = ToolRow(tool.Icon, tool.Name, tool.What, "KoraKagazInk2Brush", (_, _) => RunTool(tool), tool.Keys);
                    ToolsSidebarPanel.Children.Add(row);
                    rows.Add((tool, row));
                }
                _toolGroups.Add((header, rows));
            }
            _noToolText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            ToolsSidebarPanel.Children.Add(_noToolText);
        }

        string q = filter.Trim();
        bool any = false;
        foreach (var (header, rows) in _toolGroups)
        {
            bool shown = false;
            foreach (var (tool, row) in rows)
            {
                bool fits = Fits(q, tool.Name, tool.What, tool.Words, tool.Group);
                row.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
                shown |= fits;
            }
            header.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            header.Margin = new Thickness(8, any ? 12 : 4, 0, 4);
            any |= shown;
        }
        _noToolText.Text = $"No tool found for \"{q}\"";
        _noToolText.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>One line with icon and name; what the tool does is in the tooltip. For the tools panel and the home screen.</summary>
    private Button ToolRow(string icon, string name, string what, string colour, RoutedEventHandler open, string? keys = null)
    {
        Viewbox sign = AtelierIcons.Create(icon, 17, colour);
        sign.Tag = $"icon:{icon}";
        TextBlock text = HomeText(name, 12.8, "KoraKagazInkBrush");
        text.Margin = new Thickness(11, 0, 0, 0);
        var line = new DockPanel { Children = { sign, text } };
        var row = new Button
        {
            Style = (Style)FindResource("AtelierDrawerToolBtn"), Height = 33, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 0, 1),
            Content = line, ToolTip = keys is null ? what : $"{what} ({keys})", Focusable = true, FocusVisualStyle = (Style)FindResource("AtelierFocusRing")
        };
        ToolTipService.SetShowOnDisabled(row, true);
        AutomationProperties.SetName(row, name);
        row.Click += open;
        return row;
    }

    // The two kinds of stamps, offered where the button is
    private void StampChoice_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Right };
        foreach (AppTool tool in new[] { Tool("stamp"), Tool("picture") })
        {
            var entry = new System.Windows.Controls.MenuItem { Header = tool.Name, ToolTip = tool.What };
            entry.Click += tool.Open;
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }

    // ----- Search with Ctrl+K -----

    /// <summary>
    /// Everything the app can do, for Ctrl+K. A tool that works on a PDF is there without one too and then asks for the file.
    /// A new button needs a line here, or one in the list of the test CheckPaletteIsComplete that says where it is found.
    /// </summary>
    internal List<PaletteEntry> BuildCommandPaletteEntries()
    {
        PdfEngine? pdf = _activeView?.Engine;
        var list = Tools.Select(t => new PaletteEntry(t.Group, t.Name, t.Words, t.Keys, () => RunTool(t), t.Icon, t.What, t.Open.Method.Name)).ToList();
        void Add(string group, string icon, string name, string words, string? keys, RoutedEventHandler open, bool needsPdf = false) =>
            list.Add(new(group, name, words, keys, () => RunTool(name, needsPdf, open), icon, null, open.Method.Name));
        // What looks at or changes the open page; without one there is nothing to ask for
        void Page(string group, string icon, string name, string words, string? keys, string does, Action<PdfViewControl> act)
        {
            if (pdf is not null) list.Add(new(group, name, words, keys, () => { if (EnsureViewerActive()) act(_activeView!); }, icon, null, does));
        }
        void OnPage(string group, string icon, string name, string words, string? keys, RoutedEventHandler open) { if (pdf is not null) Add(group, icon, name, words, keys, open); }

        Add("File", "open", "Open a PDF", "browse file", "Ctrl+O", Open_Click);
        OnPage("File", "save", "Save", "write", "Ctrl+S", Save_Click);
        OnPage("File", "save", "Save a Copy", "save as another name place", "Ctrl+Shift+S", SaveCopy_Click);
        Add("File", "print", "Print", "duplex booklet paper", "Ctrl+P", Print_Click, true);
        OnPage("Edit", "undo", "Undo", "take back step", "Ctrl+Z", Undo_Click);
        OnPage("Edit", "redo", "Redo", "step again", "Ctrl+Y", Redo_Click);

        Add("Pages", "plus", "Insert Pages from Another PDF", "append add", null, InsertPages_Click, true);
        Add("Pages", "export", "Save Some Pages as a New PDF", "extract subset", null, ExtractPages_Click, true);
        Page("Pages", "rotate", "Turn This Page for Good", "rotate permanent", null, "SidebarRotatePage_Click", v => v.RotatePagePermanent(v.CurrentPage - 1, 90));
        Page("Pages", "trash", "Delete This Page", "remove", "Ctrl+Del", "SidebarDeletePage_Click", v => v.DeleteCurrentPage());

        Add("Convert", "export", "Export to Word (.docx)", "docx", null, ExportWord_Click, true);
        Add("Convert", "export", "Export to Excel (.xlsx)", "xlsx", null, ExportExcel_Click, true);
        Add("Convert", "export", "Export to PowerPoint (.pptx)", "slides", null, ExportPowerPoint_Click, true);
        Add("Convert", "export", "Export to a Web Page (.html)", "html", null, ExportHtml_Click, true);
        Add("Convert", "export", "Export to Markdown (.md)", "text", null, ExportMarkdown_Click, true);
        Add("Convert", "image", "Export Pages as Pictures", "images png jpg", null, ExportPagesAsImages_Click, true);
        Add("Convert", "archive", "Convert to PDF/A for Archives", "pdfa iso", null, ConvertToPdfA_Click, true);
        Add("Convert", "table", "Copy a Table to Word", "snip", null, CopyTableToWordSnip_Click, true);

        OnPage("Mark", "highlight", "Highlight the Selected Text", "marker yellow colour", "Ctrl+H", Highlight_Click);
        Page("Mark", "markup", "Underline the Selected Text", "line under", null, "QuickUnderline_Click", v => v.AddTextMarkupSelection(PdfAnnotKind.Underline, Color.FromRgb(30, 136, 229)));
        Page("Mark", "markup", "Strike Out the Selected Text", "strikethrough cross", null, "QuickStrikeout_Click", v => v.AddTextMarkupSelection(PdfAnnotKind.Strikeout, Color.FromRgb(229, 57, 53)));
        Page("Edit", "close", "Delete the Selected Text", "remove words", "Del", "QuickDeleteText_Click", v => v.DeleteSelectedPdfText());
        Add("Mark", "note", "Note on the Page", "sticky comment", "N", NoteMode_Click, true);
        Add("Mark", "markup", "Show or Hide Drawing Tools", "markup highlight ink colour width", "M", MarkupBar_Click, true);
        foreach (var (name, icon, words, keys, does, mode) in new (string, string, string, string?, string, PdfToolMode)[]
        {
            ("Draw with a Pen", "markup", "ink freehand", null, "MarkupInk_Click", PdfToolMode.DrawInk),
            ("Draw a Box", "crop", "rectangle frame shape", null, "MarkupRect_Click", PdfToolMode.DrawRect),
            ("Draw a Line", "minus", "shape", null, "MarkupLine_Click", PdfToolMode.DrawLine),
            ("Draw an Arrow", "chevRight", "shape point", null, "MarkupArrow_Click", PdfToolMode.DrawArrow),
            ("Write on the Page", "editText", "typewriter text box add words", "T", "MarkupText_Click", PdfToolMode.AddTypewriter)
        }) Page("Mark", icon, name, words, keys, does, v => v.SetToolMode(mode));
        Add("Protect", "redact", "Black Out an Area by Hand", "redact frame box", null, RedactMode_Click, true);

        OnPage("View", "search", "Find in This PDF", "search text words", "Ctrl+F", Search_Click);
        Page("View", "search", "Search in All Open Tabs", "find multi", "Ctrl+Shift+F", "AllTabsSearch_Click", v => v.OpenSearchBar(allTabs: true));
        Page("View", "command", "Go to a Page", "jump number", "Ctrl+G", "GoToPage", _ => Dispatcher.BeginInvoke(() => { PageBox.Focus(); PageBox.SelectAll(); }));
        OnPage("View", "chevLeft", "Page Before", "previous back", null, PrevPage_Click);
        OnPage("View", "chevRight", "Next Page", "forward", null, NextPage_Click);
        OnPage("View", "plus", "Zoom In", "larger bigger", "Ctrl++", ZoomIn_Click);
        OnPage("View", "minus", "Zoom Out", "smaller", "Ctrl+-", ZoomOut_Click);
        Page("View", "eye", "Show at 100%", "zoom actual real size", "Ctrl+0", "ActualSize", v => v.SetZoom(1));
        OnPage("View", "eye", "Fit the Width", "zoom window", "Ctrl+1", FitWidth_Click);
        OnPage("View", "eye", "Fit the Whole Page", "zoom window", "Ctrl+2", FitPage_Click);
        OnPage("View", "rotate", "Turn the View Right", "rotate clockwise", "Ctrl+R", Rotate_Click);
        Page("View", "rotate", "Turn the View Left", "rotate counter", "Ctrl+Shift+R", "TurnLeft", v => v.RotateCounterClockwise());
        OnPage("View", "spread", "Two Pages Side by Side", "spread book layout", null, SpreadMode_Click);
        OnPage("View", "splitview", "Two PDFs Side by Side", "split view", null, SplitView_Click);
        OnPage("View", "nightPage", "Dark Pages for the Night", "invert", null, NightPages_Click);
        OnPage("View", "select", "Select Text", "cursor pointer normal", "V", SelectMode_Click);
        OnPage("View", "hand", "Move the Page by Hand", "pan drag", "H", HandMode_Click);
        OnPage("View", "sidebar", "Show or Hide Pages and Bookmarks", "sidebar thumbnails", "Ctrl+B", ToggleSidebar_Click);
        OnPage("View", "comments", "Show or Hide Comments", "notes annotations", "Ctrl+Shift+C", CommentsSidebar_Click);
        Add("View", "ai", "Show or Hide the AI Assistant", "chat summarize ask", "Ctrl+Shift+A", AiSidebarToggle_Click);
        if (pdf is not null) foreach (var (name, words, open) in new (string, string, RoutedEventHandler)[]
        {
            ("Translate with AI", "language hindi english", AiTranslate_Click), ("Look for Risks and Dates with AI", "review clauses audit flags", AiAuditFlags_Click),
            ("Tables to Excel with AI", "extract", AiExtractExcel_Click), ("Suggest What to Redact with AI", "private data", AiRedactSuggest_Click)
        }) list.Add(new("AI", name, words, null, () => { SetAiSidebarVisible(true); open(this, new RoutedEventArgs()); }, "ai", null, open.Method.Name));
        Add("View", "tools", "Show or Hide All Tools", "panel side", "F2", ToolsSidebarToggle_Click);
        Add("View", "tools", "Show or Hide the Quick Tools Bar", "mode layout", "Alt+M", StatusWorkspaceMode_Click);
        Add("View", "nightPage", "Switch Between Light and Dark", "theme", null, ToggleTheme_Click);
        Add("App", "home", "Home Screen", "start recent", null, HomeLogo_Click);
        Add("App", "windows", "New Window", "multi", "Ctrl+Shift+N", NewWindow_Click);
        Add("App", "settings", "Settings", "preferences", "Ctrl+,", Settings_Click);
        Add("App", "keyboard", "Keyboard Shortcuts", "hotkeys", "F1", KeyboardShortcuts_Click);
        Add("App", "star", "What's New", "release notes changes", null, HomeWhatsNew_Click);
        Add("App", "info", "Look for Updates", "version", null, CheckForAppUpdates_Click);
        Add("App", "windows", "Open PDFs with KoraKagaz by Default", "standard viewer explorer", null, WindowsIntegration_Click);
        Add("App", "auditLog", "Log of This Session", "history errors messages", null, AuditLog_Click);
        Add("App", "inspector", "Parts of the App", "engines pdfium qpdf ocr runtime dependencies", null, EnginesAndDependencies_Click);
        Add("App", "warning", "Report for Support", "diagnostics bug", null, SupportReport_Click);

        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
        {
            Add("Tabs", "close", "Close This Tab", "", "Ctrl+W", (_, _) => CloseTab(_activeTabIndex));
            if (_tabs.Count > 1) Add("Tabs", "close", "Close the Other Tabs", "", null, (_, _) => CloseOtherTabs(_activeTabIndex));
            Add("Tabs", "close", "Close All Tabs", "", "Ctrl+Shift+W", (_, _) => CloseAllTabs());
        }
        if (_closedTabPaths.Count > 0)
            Add("Tabs", "undo", "Open the Last Closed Tab Again", "reopen", "Ctrl+Shift+T", (_, _) => ReopenLastClosedTab());

        if (pdf is not null)
            foreach (BookmarkItem mark in (pdf.CachedBookmarks ?? pdf.GetBookmarks()).Where(b => b.PageIndex >= 0).Take(12))
                Add("Bookmark", "bookmark", $"{mark.Title} (page {mark.PageIndex + 1})", "section", null, (_, _) => { if (EnsureViewerActive()) _activeView?.ScrollToPage(mark.PageIndex + 1); });
        return list;
    }
}
