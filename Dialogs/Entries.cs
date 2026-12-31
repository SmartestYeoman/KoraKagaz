using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace KoraKagaz;

/// <summary>What is typed into the boxes for pages and numbers: read in one way, said at once when it is wrong, and never replaced by another value in silence.</summary>
internal static class Entries
{
    private static readonly DependencyProperty WrongProperty = DependencyProperty.RegisterAttached("Wrong", typeof(Func<bool>), typeof(Entries));

    /// <summary>"1.5" and "1,5" are the same, "1,000" is a thousand, and digits may be of any script.</summary>
    internal static bool TryNumber(string? text, out double value)
    {
        string s = string.Concat((text ?? "").Where(c => !char.IsWhiteSpace(c)).Select(c => char.IsDigit(c) ? ((int)char.GetNumericValue(c)).ToString(CultureInfo.InvariantCulture) : c.ToString()));
        int comma = s.IndexOf(',');
        if (comma >= 0)
            s = !s.Contains('.') && comma == s.LastIndexOf(',') && s.Length - comma - 1 != 3 ? s.Replace(',', '.') : s.Replace(",", "");
        return double.TryParse(s, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    internal static double Number(string? text, double otherwise) => TryNumber(text, out double v) ? v : otherwise;

    internal static bool TryWhole(string? text, out int value)
    {
        value = 0;
        if (!TryNumber(text, out double v) || v != Math.Floor(v) || Math.Abs(v) > int.MaxValue) return false;
        value = (int)v;
        return true;
    }

    /// <param name="counts">False while the choice this box belongs to is not chosen.</param>
    internal static TextBox NumberOnly(this TextBox box, double min, double max, bool whole = false, bool mayBeEmpty = false, Func<bool>? counts = null)
        => box.NumberOnly(min, () => max, whole, mayBeEmpty, counts);

    internal static TextBox NumberOnly(this TextBox box, double min, Func<double> max, bool whole = false, bool mayBeEmpty = false, Func<bool>? counts = null)
    {
        string? Wrong()
        {
            if (mayBeEmpty && string.IsNullOrWhiteSpace(box.Text)) return null;
            if (TryNumber(box.Text, out double v) && v >= min && v <= max() && (!whole || v == Math.Floor(v))) return null;
            return max() <= min ? $"Only {min:0.##} is possible" : $"A {(whole ? "whole number" : "number")} from {min:0.##} to {max():#,0.##}";
        }
        SayWhenWrong(box, Wrong);
        box.SetValue(WrongProperty, () => counts?.Invoke() != false && Wrong() is not null);
        return box;
    }

    /// <summary>A note below the box, shown as long as <paramref name="wrong"/> gives a reason.</summary>
    internal static void SayWhenWrong(TextBox box, Func<string?> wrong)
    {
        TextBlock? note = null;
        box.TextChanged += (_, _) =>
        {
            string? reason = box.IsEnabled ? wrong() : null;
            if (note is null && reason is not null && PlaceBelow(box) is var (parent, at))
            {
                note = new TextBlock { FontSize = 11.2, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(1, 3, 0, 6) };
                note.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazAccentTextBrush");
                AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
                parent.Children.Insert(at, note);
            }
            if (note is not null) (note.Text, note.Visibility) = (reason ?? "", reason is null ? Visibility.Collapsed : Visibility.Visible);
            if (reason is null) box.ClearValue(Control.BorderBrushProperty); else box.SetResourceReference(Control.BorderBrushProperty, "KoraKagazAccentBrush");
        };
    }

    // The nearest list of lines around the box, also when the box itself is in a grid or beside other things
    private static (Panel, int)? PlaceBelow(FrameworkElement at)
    {
        for (FrameworkElement? e = at; e?.Parent is FrameworkElement up; e = up)
            if (up is StackPanel { Orientation: Orientation.Vertical } list) return (list, list.Children.IndexOf(e) + 1);
        return null;
    }

    /// <summary>True, and the box gets the focus, when something in this window cannot be used as it is typed.</summary>
    internal static bool StopAtWrong(DependencyObject inWindow)
    {
        if (Window.GetWindow(inWindow) is not { } window || First(window) is not { } box) return false;
        box.BringIntoView();
        box.Focus();
        box.SelectAll();
        System.Media.SystemSounds.Beep.Play();
        return true;

        static TextBox? First(DependencyObject at)
        {
            if (at is TextBox { IsVisible: true, IsEnabled: true } b && b.GetValue(WrongProperty) is Func<bool> wrong && wrong()) return b;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++)
                if (First(VisualTreeHelper.GetChild(at, i)) is { } found) return found;
            return null;
        }
    }
}
