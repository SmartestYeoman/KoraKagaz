using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;
using Image = System.Windows.Controls.Image;
using TextBlock = System.Windows.Controls.TextBlock;

namespace KoraKagaz;

/// <summary>
/// After text recognition: the numbers a person should compare with the page. Each row shows the number as printed next to what was read.
/// The window stays beside the document, so that a click can show the place on the page.
/// </summary>
public sealed class OcrDoubtsWindow : FluentWindow
{
    private const int MostRows = 300;

    /// <param name="show">Shows the place on the page.</param>
    public OcrDoubtsWindow(IReadOnlyList<OcrDoubt> doubts, Action<OcrDoubt> show)
    {
        var shell = DialogChrome.CreateStudioShell(this, "Numbers to check", 560, 520, resizable: true, minWidth: 440, minHeight: 320, subtitleChip: $"{doubts.Count}", iconKey: "ocr");
        ShowInTaskbar = false;

        var list = new ListBox { BorderThickness = new Thickness(0), Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(list, "Numbers to check");
        foreach (OcrDoubt d in doubts.Take(MostRows)) list.Items.Add(Row(d));
        list.SelectionChanged += (_, _) => { if ((list.SelectedItem as ListBoxItem)?.Tag is OcrDoubt d) show(d); };

        var body = new DockPanel();
        var intro = new TextBlock
        {
            Text = "Left: the printed number. Right: what was read. Nothing was changed; select a row to see it on the page."
                + (doubts.Count > MostRows ? $" The first {MostRows} are listed." : ""),
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 0, 0, 10)
        };
        intro.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        DockPanel.SetDock(intro, Dock.Top);
        body.Children.Add(intro);
        body.Children.Add(list);
        shell.Workspace.Children.Add(DialogChrome.CreateFocusedSheetBody(body, new Thickness(16, 12, 16, 14)));

        var copy = DialogChrome.SmallButton("Copy list", (_, _) =>
            PdfViewControl.TrySetClipboardText(string.Join(Environment.NewLine, doubts.Select(d => $"Page {d.PageIndex + 1}\t{d.Word.Text}\t{d.Reason}"))));
        shell.SetFooter([copy], [DialogChrome.PrimaryButton("Close", (_, _) => Close())]);
    }

    private static ListBoxItem Row(OcrDoubt d)
    {
        var grid = new Grid { Margin = new Thickness(4, 6, 4, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        // Scans are dark on white; the white ground keeps them readable in the dark theme too.
        var paper = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 3, 6, 3), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        paper.Child = new Image { Source = d.Picture, MaxHeight = 30, MaxWidth = 210, Stretch = Stretch.Uniform };
        grid.Children.Add(paper);

        var text = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var read = new TextBlock { Text = d.Word.Text, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mono) read.FontFamily = mono;
        read.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        var why = new TextBlock { Text = $"Page {d.PageIndex + 1} · {d.Reason}", FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        why.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        text.Children.Add(read);
        text.Children.Add(why);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var item = new ListBoxItem { Content = grid, Tag = d };
        AutomationProperties.SetName(item, $"{d.Word.Text}, page {d.PageIndex + 1}, {d.Reason}");
        return item;
    }
}
