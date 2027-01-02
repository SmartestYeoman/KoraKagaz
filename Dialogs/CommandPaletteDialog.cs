using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Wpf.Ui.Controls;
using ListBox = System.Windows.Controls.ListBox;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

public sealed record PaletteEntry(string Category, string Title, string Keywords, string? Shortcut, Action Execute, string? Icon = null, string? What = null, string? Does = null);

// ===========================================================================
// Global Ctrl+K Command Palette (520px — Exact Warm Swiss Atelier Blueprint)
// ===========================================================================
public sealed class CommandPaletteDialog : FluentWindow
{
    private const double RowHeight = 35, RowGap = 3;
    private readonly IReadOnlyList<PaletteEntry> _allEntries;
    private readonly int _maxPageCount;
    private readonly Action<int>? _jumpToPage;
    private readonly TextBox _searchBox;
    private readonly ListBox _listBox;
    private List<PaletteEntry> _filtered = [];

    public PaletteEntry? SelectedEntry { get; private set; }
    public int? JumpPageNumber { get; private set; }

    public CommandPaletteDialog(IReadOnlyList<PaletteEntry> entries, int totalPages = 0, Action<int>? jumpToPage = null)
    {
        _allEntries = entries;
        _maxPageCount = totalPages;
        _jumpToPage = jumpToPage;

        Title = "Find a Tool";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ExtendsContentIntoTitleBar = true;
        WindowBackdropType = WindowBackdropType.None;
        WindowCornerPreference = WindowCornerPreference.Round;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        var root = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            ClipToBounds = true
        };
        root.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        root.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderStrongBrush");

        var stack = new StackPanel();

        // Top Search Input Bar (.cmd-top)
        var topDock = new DockPanel { Margin = new Thickness(14, 11, 14, 11) };
        var searchIcon = AtelierIcons.Create("search", 15, "KoraKagazInk3Brush");
        searchIcon.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(searchIcon, Dock.Left);
        topDock.Children.Add(searchIcon);

        var escChip = DialogChrome.Chip("ESC", "muted", mono: true);
        escChip.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(escChip, Dock.Right);
        topDock.Children.Add(escChip);

        _searchBox = new TextBox
        {
            FontSize = 13.5,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _searchBox.SetResourceReference(TextBox.ForegroundProperty, "KoraKagazInkBrush");
        _searchBox.TextChanged += (_, _) => RebuildMatches();
        topDock.Children.Add(_searchBox);

        var topBd = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = topDock };
        topBd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        topBd.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not TextBox)
            {
                try { DragMove(); }
                catch (InvalidOperationException) { /* Mouse released before DragMove dispatch */ }
            }
        };
        stack.Children.Add(topBd);

        // Eight whole rows: the last one is never cut
        _listBox = new ListBox
        {
            MaxHeight = 8 * (RowHeight + RowGap) + 12,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(6)
        };
        _listBox.MouseDoubleClick += (_, _) => CommitSelected();
        stack.Children.Add(_listBox);

        root.Child = stack;
        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                DialogResult = false;
            }
            else if (e.Key == Key.Down)
            {
                e.Handled = true;
                if (_listBox.Items.Count > 0)
                    _listBox.SelectedIndex = Math.Min(_listBox.Items.Count - 1, _listBox.SelectedIndex + 1);
                _listBox.ScrollIntoView(_listBox.SelectedItem);
            }
            else if (e.Key == Key.Up)
            {
                e.Handled = true;
                if (_listBox.Items.Count > 0)
                    _listBox.SelectedIndex = Math.Max(0, _listBox.SelectedIndex - 1);
                _listBox.ScrollIntoView(_listBox.SelectedItem);
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitSelected();
            }
        };

        Loaded += (_, _) => { RebuildMatches(); _searchBox.Focus(); };
    }

    private void RebuildMatches()
    {
        string q = (_searchBox.Text ?? string.Empty).Trim();
        _filtered = [];

        if (_maxPageCount > 0 && int.TryParse(q.TrimStart('p', 'P', '.', '#', ' '), out int pgNum) && pgNum >= 1 && pgNum <= _maxPageCount)
        {
            int target = pgNum;
            _filtered.Add(new PaletteEntry("Jump", $"Go to Page {target} of {_maxPageCount}", "page jump", "Enter", () =>
            {
                JumpPageNumber = target;
                _jumpToPage?.Invoke(target);
            }));
        }

        _filtered.AddRange(string.IsNullOrEmpty(q)
            ? _allEntries
            : _allEntries.Where(e =>
                    q.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
                        new[] { e.Title, e.Category, e.Keywords, e.What }.Any(s => s?.Contains(word, StringComparison.OrdinalIgnoreCase) == true)))
                // What is named so comes before what is only described so
                .OrderBy(e => e.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : e.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ? 1 : 2).Take(24));

        _listBox.Items.Clear();
        for (int i = 0; i < _filtered.Count; i++)
        {
            PaletteEntry entry = _filtered[i];
            var dock = new DockPanel();
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var catTb = new TextBlock { Text = entry.Category, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            catTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk3Brush");
            right.Children.Add(catTb);
            if (!string.IsNullOrEmpty(entry.Shortcut))
                right.Children.Add(DialogChrome.Chip(entry.Shortcut, "muted", mono: true));
            DockPanel.SetDock(right, Dock.Right);
            dock.Children.Add(right);

            var icon = AtelierIcons.Create(entry.Icon ?? "chevRight", 16, "KoraKagazInk2Brush");
            icon.Margin = new Thickness(0, 0, 11, 0);
            dock.Children.Add(icon);

            var titleTb = new TextBlock { Text = entry.Title, FontSize = 12.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            titleTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            dock.Children.Add(titleTb);

            var lbi = new ListBoxItem { Content = dock, Tag = entry, ToolTip = entry.What, Height = RowHeight, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(0, 0, 0, RowGap) };
            lbi.PreviewMouseLeftButtonUp += (_, _) => { SelectedEntry = entry; DialogResult = true; };
            _listBox.Items.Add(lbi);
        }

        if (_listBox.Items.Count > 0) _listBox.SelectedIndex = 0;
    }

    private void CommitSelected()
    {
        if (_listBox.SelectedItem is ListBoxItem { Tag: PaletteEntry entry })
        {
            SelectedEntry = entry;
            DialogResult = true;
        }
    }
}

// ===========================================================================
// A choice between a few ways to go on, such as the file kinds to export to
// ===========================================================================
public sealed record ToolHubOption(string Key, string Title, string Subtitle, string Icon);

public sealed class ToolHubDialog : FluentWindow
{
    public string? SelectedKey { get; private set; }

    public ToolHubDialog(string title, string subtitle, IReadOnlyList<ToolHubOption> options)
    {
        var shell = DialogChrome.CreateStudioShell(this, title, 560, null, resizable: false, iconKey: "tools");

        var sp = new StackPanel();
        var subTb = new TextBlock { Text = subtitle, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        subTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        sp.Children.Add(subTb);

        foreach (ToolHubOption opt in options)
        {
            var dock = new DockPanel();
            FrameworkElement icon = AtelierIcons.Create(opt.Icon, 18, "KoraKagazAccentTextBrush");
            icon.Margin = new Thickness(4, 0, 14, 0);
            DockPanel.SetDock(icon, Dock.Left);
            dock.Children.Add(icon);

            var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var t1 = new TextBlock { Text = opt.Title, FontSize = 12.5, FontWeight = FontWeights.SemiBold };
            t1.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
            var t2 = new TextBlock { Text = opt.Subtitle, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) };
            t2.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            txt.Children.Add(t1); txt.Children.Add(t2);
            dock.Children.Add(txt);

            var card = new Border
            {
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 7),
                Cursor = Cursors.Hand, Child = dock
            };
            card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            card.MouseEnter += (_, _) =>
            {
                card.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBrush");
                card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBorderBrush");
            };
            card.MouseLeave += (_, _) =>
            {
                card.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
                card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
            };
            string key = opt.Key;
            DialogChrome.ClickableByKeyboard(card, opt.Title, () => { SelectedKey = key; DialogResult = true; });
            sp.Children.Add(card);
        }

        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(sp));
        var cancelBtn = DialogChrome.SecondaryButton("Cancel", (_, _) => DialogResult = false, isCancel: true);
        shell.SetFooter(null, [cancelBtn]);
    }
}

// ===========================================================================
// Keyboard Shortcuts Reference Dialog (F1 — 680x540 Warm Swiss Atelier)
// ===========================================================================
public sealed class KeyboardShortcutsDialog : FluentWindow
{
    internal static readonly (string Section, (string Keys, string Action)[] Items)[] Groups =
    [
        ("Windows and tabs",
        [
            ("Ctrl+K / Ctrl+Shift+P", "Find a tool"),
            ("Alt+M", "Show or hide the quick tools bar"),
            ("F2", "Show or hide all tools"),
            ("F11", "Read on the full screen"),
            ("Space / Shift+Space", "One screen on / back"),
            ("Ctrl+B", "Show or hide pages and bookmarks"),
            ("Ctrl+Shift+A / Ctrl+Shift+C", "Show or hide AI assistant / comments"),
            ("Alt+Left / Alt+Right", "Back / forward after following a link"),
            ("Ctrl+Tab / Alt+1..9", "Next tab / tab 1 to 9"),
            ("Ctrl+PgDn / Ctrl+PgUp", "Next tab / tab before; with Shift the tab moves"),
            ("Ctrl+W / Ctrl+Shift+W", "Close this tab / all tabs"),
            ("Ctrl+Shift+T", "Open the last closed tab again"),
            ("Ctrl+Shift+N", "New window")
        ]),
        ("Reading",
        [
            ("Ctrl++ / Ctrl+- / Ctrl+0", "Larger / smaller / 100%"),
            ("Ctrl+1 / Ctrl+2", "Fit width / fit page"),
            ("Ctrl+F / Ctrl+Shift+F / F3", "Find / find in all tabs / next"),
            ("Ctrl+G", "Go to a page"),
            ("Ctrl+R / Ctrl+Shift+R", "Turn the view right / left"),
            ("Ctrl+P", "Print")
        ]),
        ("Editing and tools",
        [
            ("Ctrl+S / Ctrl+Shift+S", "Save / save a copy"),
            ("Ctrl+Z / Ctrl+Y", "Undo / redo"),
            ("V / H / M / N / S / T", "Select / hand / drawing tools / note / stamp / text"),
            ("Ctrl+H", "Highlight the selected text"),
            ("Ctrl+Shift+E / Ctrl+Alt+E", "Edit text / erase an area"),
            ("Ctrl+Alt+L / Ctrl+Delete", "Change the rows of a table / delete this page"),
            ("Ctrl+Shift+O / Ctrl+Alt+O", "Organize pages / read a scan"),
            ("Ctrl+Alt+A / Ctrl+Alt+C", "Build a pack / compress"),
            ("Ctrl+Alt+T / Ctrl+Alt+S", "Copy a table / add up numbers"),
            ("Ctrl+Alt+R / Ctrl+Shift+D", "Redact / sign"),
            ("Ctrl+Shift+I / Ctrl+,", "AI assistant setup / settings"),
            ("Esc", "Stop the current tool or close a panel")
        ])
    ];

    public KeyboardShortcutsDialog()
    {
        var shell = DialogChrome.CreateStudioShell(this, "Keyboard Shortcuts", 680, 540, resizable: true, minWidth: 560, minHeight: 420, iconKey: "keyboard");

        var sp = new StackPanel();
        foreach (var g in Groups)
        {
            sp.Children.Add(DialogChrome.Eyebrow(g.Section, sp.Children.Count == 0 ? 0 : 12, 6));
            foreach (var it in g.Items)
            {
                var dock = new DockPanel();
                var chip = DialogChrome.Chip(it.Keys, "muted", mono: true);
                DockPanel.SetDock(chip, Dock.Right);
                dock.Children.Add(chip);
                var lbl = new TextBlock { Text = it.Action, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                lbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
                dock.Children.Add(lbl);

                var row = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(4, 6, 4, 6), Child = dock };
                row.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
                sp.Children.Add(row);
            }
        }

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = DialogChrome.CreateFocusedSheetBody(sp) };
        shell.Workspace.Children.Add(scroll);

        var closeBtn = DialogChrome.PrimaryButton("Close", (_, _) => DialogResult = true);
        shell.SetFooter(null, [closeBtn]);
    }
}
