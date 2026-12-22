using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;

namespace KoraKagaz;

public sealed record ToolHubOption(
    string Key,
    string Title,
    string Subtitle,
    Color BadgeColor,
    string BadgeText);

/// <summary>
/// Wave 8 Unified Studio Hub Dialog — groups related multi-format / secondary tools into one clean,
/// keyboard-friendly picker while remembering the user's last selected option per hub.
/// </summary>
public sealed class ToolHubDialog : FluentWindow
{
    private static readonly Dictionary<string, string> LastSelectedByHub = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _hubId;
    private readonly List<(ToolHubOption Option, Button CardBtn)> _optionButtons = [];

    public string? SelectedKey { get; private set; }

    public ToolHubDialog(
        string hubId,
        string windowTitle,
        string subtitle,
        IReadOnlyList<ToolHubOption> options)
    {
        _hubId = hubId;
        int targetH = Math.Clamp(165 + options.Count * 62, 260, 560);
        Grid body = DialogChrome.CreateShell(this, windowTitle, 520, targetH, resizable: false);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var subTxt = new TextBlock
        {
            Text = subtitle,
            FontSize = 12,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(subTxt, 0);
        body.Children.Add(subTxt);

        string? lastKey = LastSelectedByHub.TryGetValue(hubId, out string? saved) ? saved : options.FirstOrDefault()?.Key;

        var cardsStack = new StackPanel();
        foreach (ToolHubOption opt in options)
        {
            bool isPreferred = string.Equals(opt.Key, lastKey, StringComparison.OrdinalIgnoreCase);

            var badge = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(opt.BadgeColor),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = opt.BadgeText,
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    FontSize = opt.BadgeText.Length > 2 ? 10.5 : 13,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            titleRow.Children.Add(new TextBlock
            {
                Text = opt.Title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (isPreferred && options.Count > 2)
            {
                var recentPill = new Border
                {
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = "LAST USED", FontSize = 9, FontWeight = FontWeights.Bold }
                };
                recentPill.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBgBrush");
                if (recentPill.Child is TextBlock rtb)
                    rtb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazBetaFgBrush");
                titleRow.Children.Add(recentPill);
            }
            textStack.Children.Add(titleRow);
            textStack.Children.Add(new TextBlock
            {
                Text = opt.Subtitle,
                FontSize = 11.2,
                Opacity = 0.72,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            });

            var arrow = new TextBlock
            {
                Text = "›",
                FontSize = 18,
                Opacity = 0.55,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 2, 0)
            };

            var dock = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(badge, Dock.Left);
            DockPanel.SetDock(arrow, Dock.Right);
            dock.Children.Add(badge);
            dock.Children.Add(arrow);
            dock.Children.Add(textStack);

            var cardBtn = new Button
            {
                Content = dock,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 0, 7),
                Cursor = Cursors.Hand
            };
            if (isPreferred)
                cardBtn.SetResourceReference(Button.BorderBrushProperty, "KoraKagazAccentSoftBorderBrush");

            string chosenKey = opt.Key;
            cardBtn.Click += (_, _) => Choose(chosenKey);
            _optionButtons.Add((opt, cardBtn));
            cardsStack.Children.Add(cardBtn);
        }

        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = cardsStack
        };
        Grid.SetRow(scroller, 1);
        body.Children.Add(scroller);

        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 8, 0, 0) };
        var tip = new TextBlock
        {
            Text = "Tip: Press Ctrl+K anytime to jump directly to any individual tool.",
            FontSize = 11,
            Opacity = 0.65,
            VerticalAlignment = VerticalAlignment.Center
        };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        DockPanel.SetDock(tip, Dock.Left);
        DockPanel.SetDock(cancelBtn, Dock.Right);
        footer.Children.Add(tip);
        footer.Children.Add(cancelBtn);
        Grid.SetRow(footer, 2);
        body.Children.Add(footer);

        Loaded += (_, _) =>
        {
            var preferred = _optionButtons.FirstOrDefault(x => string.Equals(x.Option.Key, lastKey, StringComparison.OrdinalIgnoreCase));
            (preferred.CardBtn ?? _optionButtons.FirstOrDefault().CardBtn)?.Focus();
        };
    }

    internal static string? GetLastSelectedKey(string hubId)
        => LastSelectedByHub.TryGetValue(hubId, out string? v) ? v : null;

    internal void Choose(string key)
    {
        SelectedKey = key;
        LastSelectedByHub[_hubId] = key;
        DialogResult = true;
        Close();
    }
}
