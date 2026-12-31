using System.Windows;
using System.Windows.Controls;

namespace KoraKagaz;

/// <summary>
/// A bar above the page: first child the buttons, second child the message. The buttons stand on the right of the message,
/// and move below it when both do not fit on one line, so that nothing is squeezed or covered in a small window.
/// </summary>
public sealed class BarPanel : Panel
{
    private const double Gap = 12, RowGap = 6;
    private bool _oneRow;

    protected override Size MeasureOverride(Size available)
    {
        if (InternalChildren.Count != 2) throw new InvalidOperationException("A bar needs its buttons and its message.");
        UIElement buttons = InternalChildren[0], message = InternalChildren[1];
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        buttons.Measure(free);
        message.Measure(free);
        _oneRow = message.DesiredSize.Width + Gap + buttons.DesiredSize.Width <= available.Width;
        double width = double.IsInfinity(available.Width) ? message.DesiredSize.Width + Gap + buttons.DesiredSize.Width : available.Width;
        if (_oneRow) return new Size(width, Math.Max(message.DesiredSize.Height, buttons.DesiredSize.Height));
        var line = new Size(available.Width, double.PositiveInfinity);
        buttons.Measure(line);
        message.Measure(line);
        return new Size(width, message.DesiredSize.Height + RowGap + buttons.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        UIElement buttons = InternalChildren[0], message = InternalChildren[1];
        if (_oneRow)
        {
            double w = Math.Min(final.Width, buttons.DesiredSize.Width);
            buttons.Arrange(new Rect(final.Width - w, 0, w, final.Height));
            message.Arrange(new Rect(0, 0, Math.Max(0, final.Width - w - Gap), final.Height));
        }
        else
        {
            message.Arrange(new Rect(0, 0, final.Width, message.DesiredSize.Height));
            buttons.Arrange(new Rect(0, message.DesiredSize.Height + RowGap, final.Width, Math.Max(0, final.Height - message.DesiredSize.Height - RowGap)));
        }
        return final;
    }
}
