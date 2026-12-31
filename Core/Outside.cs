using System.Diagnostics;
using System.Windows;

namespace KoraKagaz;

/// <summary>
/// The one way out of the app: starting other programs, web pages and folders, and writing to the clipboard. In one place, so that a test that
/// presses every button sees where each one leads without opening windows or emptying the clipboard of the person at the computer.
/// </summary>
internal static class Outside
{
    internal static Action<string>? Instead { get; set; }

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
