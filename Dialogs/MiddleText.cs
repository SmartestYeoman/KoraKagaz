using System.Windows;
using System.Windows.Controls;

namespace KoraKagaz;

/// <summary>One line of text that is shortened in the middle when there is no room, so that the start and the end of a file name stay readable. The whole text is then in the tip.</summary>
internal sealed class MiddleText : Decorator
{
    private readonly string _whole;
    private readonly TextBlock _line;

    public MiddleText(TextBlock line)
    {
        Child = _line = line;
        _whole = line.Text;
        System.Windows.Automation.AutomationProperties.SetName(line, _whole);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        double Width(string text)
        {
            _line.Text = text;
            _line.Measure(new Size(double.PositiveInfinity, constraint.Height));
            return _line.DesiredSize.Width;
        }
        if (Width(_whole) <= constraint.Width + 0.1) { ToolTip = null; return base.MeasureOverride(constraint); }
        int fits = 0, tooLong = _whole.Length;
        while (tooLong - fits > 1)
        {
            int middle = (fits + tooLong) / 2;
            if (Width(Shortened(_whole, middle)) <= constraint.Width) fits = middle; else tooLong = middle;
        }
        _line.Text = Shortened(_whole, fits);
        ToolTip = _whole;
        return base.MeasureOverride(constraint);
    }

    /// <summary>The first and last letters, <paramref name="keep"/> in all, with "…" between them. Never cuts a sign that consists of two characters.</summary>
    internal static string Shortened(string text, int keep)
    {
        if (keep >= text.Length) return text;
        int end = Math.Min(Math.Max(keep * 2 / 5, Math.Min(keep, 8)), keep), start = keep - end;
        while (start > 0 && !Whole(text, start)) start--;
        int from = text.Length - end;
        while (from < text.Length && !Whole(text, from)) from++;
        return text[..start].TrimEnd() + "…" + text[from..].TrimStart();
    }

    // Not between the halves of a sign, nor before a mark that belongs to the letter in front of it, as in Hindi
    private static bool Whole(string text, int at) => !char.IsLowSurrogate(text[at])
        && char.GetUnicodeCategory(text[at]) is not (System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark);
}
