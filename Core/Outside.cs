using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace KoraKagaz;

/// <summary>
/// The one way out of the app: starting other programs, web pages and folders, and writing to the clipboard. In one place, so that a test that
/// presses every button sees where each one leads without opening windows or emptying the clipboard of the person at the computer.
/// </summary>
internal static class Outside
{
    internal static Action<string>? Instead { get; set; }

    /// <summary>Answers a question instead of the person at the computer: text, title, buttons.</summary>
    internal static Func<string, string, MessageBoxButton, MessageBoxResult>? Answer { get; set; }

    /// <summary>Fills in a window that asks for a file or folder. False: cancelled.</summary>
    internal static Func<CommonItemDialog, bool>? Pick { get; set; }

    /// <summary>Says whether a file is open in a tab of any window, other than the document given.</summary>
    internal static Func<string, PdfEngine?, bool>? IsOpen { get; set; }

    /// <summary>
    /// Asks for a file or folder. A file that is open in a tab is not taken as the place to save: the tab would go on showing the old content, and
    /// saving that tab later would destroy the new file.
    /// </summary>
    /// <param name="mayReplace">The document the tool works on, when its own file may be replaced. The tool then has to show the new content.</param>
    internal static bool? Choose(CommonItemDialog dialog, Window? owner = null, PdfEngine? mayReplace = null)
    {
        while (true)
        {
            bool? chosen = Pick is { } pick ? pick(dialog) : owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
            if (chosen != true || dialog is not SaveFileDialog save || IsOpen?.Invoke(save.FileName, mayReplace) != true) return chosen;
            MessageBox.Show(owner, $"\"{System.IO.Path.GetFileName(save.FileName)}\" is open in a tab.\n\nPlease choose another name, or close that tab first.", "File Is Open", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    internal static Process? Start(ProcessStartInfo what)
    {
        if (Instead is not { } note) return Process.Start(what);
        note($"start {what.FileName} {what.Arguments}{string.Join(' ', what.ArgumentList)}".Trim());
        return null;
    }

    internal static void Copy(string text)
    {
        if (Instead is { } note) note($"copy {text.Length} letters");
        else Clipboard.SetText(text);
    }

    internal static void Copy(IDataObject data)
    {
        if (Instead is { } note) note("copy " + string.Join(", ", data.GetFormats()));
        else Clipboard.SetDataObject(data, true);
    }
}

/// <summary>The message box of Windows. Its own name is taken here on purpose, so that no question in the app can go past <see cref="Outside.Answer"/>.</summary>
internal static class MessageBox
{
    internal static MessageBoxResult Show(string text, string title = "", MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None, MessageBoxResult first = MessageBoxResult.None) =>
        Show(null, text, title, buttons, icon, first);

    internal static MessageBoxResult Show(Window? owner, string text, string title = "", MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.None, MessageBoxResult first = MessageBoxResult.None) =>
        Outside.Answer is { } answer ? answer(text, title, buttons)
        : owner is null ? System.Windows.MessageBox.Show(text, title, buttons, icon, first) : System.Windows.MessageBox.Show(owner, text, title, buttons, icon, first);
}

/// <summary>Where the mouse is and which keys are held down. A test can put its own hands here, so that drawing and dragging on a page can be tried without the mouse of the person at the computer.</summary>
internal static class Hands
{
    internal static Func<IInputElement, Point>? Mouse { get; set; }
    internal static ModifierKeys? Keys { get; set; }

    internal static Point At(this MouseEventArgs e, IInputElement seenFrom) => Mouse?.Invoke(seenFrom) ?? e.GetPosition(seenFrom);
    internal static bool LeftDown(this MouseEventArgs e) => Mouse is not null || e.LeftButton == MouseButtonState.Pressed;
    internal static ModifierKeys Held => Keys ?? Keyboard.Modifiers;
}
