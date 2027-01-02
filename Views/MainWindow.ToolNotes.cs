using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace KoraKagaz;

/// <summary>What was chosen in a tool window, so that it can be opened again with the same choices.</summary>
internal static class ToolChoices
{
    internal static List<object?> Read(DependencyObject window) => [.. Fields(window).Select(ValueOf)];

    /// <summary>Puts the choices into a new window of the same kind. A window that is built differently this time keeps its own.</summary>
    internal static void Put(DependencyObject window, IReadOnlyList<object?> choices)
    {
        // Twice, because one choice can set others: first that one, then those
        for (int pass = 0; pass < 2; pass++)
        {
            List<FrameworkElement> fields = [.. Fields(window)];
            if (fields.Count != choices.Count) return;
            for (int i = 0; i < fields.Count; i++)
            {
                if (Equals(ValueOf(fields[i]), choices[i])) continue;
                switch (fields[i], choices[i])
                {
                    case (RadioButton r, bool on): if (on) r.IsChecked = true; break; // the others of the group go off by themselves
                    case (ToggleButton t, bool on): t.IsChecked = on; break;
                    case (ComboBox c, int at) when at < c.Items.Count: c.SelectedIndex = at; break;
                    case (Slider s, double v): s.Value = v; break;
                    case (TextBox b, string text): b.Text = text; break;
                }
            }
        }
    }

    private static object? ValueOf(FrameworkElement field) => field switch
    {
        ToggleButton t => t.IsChecked,
        ComboBox c => c.SelectedIndex,
        Slider s => s.Value,
        TextBox b => b.Text,
        _ => null,
    };

    private static IEnumerable<FrameworkElement> Fields(DependencyObject from)
    {
        foreach (object child in LogicalTreeHelper.GetChildren(from))
        {
            if (child is not DependencyObject next) continue;
            if (next is ToggleButton or ComboBox or Slider or TextBox { IsReadOnly: false }) yield return (FrameworkElement)next;
            if (next is ComboBox) continue;
            foreach (FrameworkElement deeper in Fields(next)) yield return deeper;
        }
    }
}

public partial class MainWindow
{
    /// <summary>How long a note stays that needs no answer. Only the time counts in which the user has the window in front and the mouse elsewhere.</summary>
    internal static TimeSpan NoteStays = TimeSpan.FromSeconds(20);
    /// <summary>For tests, whose windows are never in front.</summary>
    internal static bool NotesAgeUnseen = false;

    private (Type Window, List<object?> Choices, Action Unused)? _sameChoices;

    private readonly List<string> _leftOut = [];

    /// <summary>What a tool had to leave out. It can come from any thread, and the same thing for page after page: one note says it all.</summary>
    private void SayLeftOut(string what) => Dispatcher.BeginInvoke(() =>
    {
        if (_leftOut.Contains(what)) return;
        _leftOut.Add(what);
        if (_leftOut.Count == 1)
            Dispatcher.BeginInvoke(() => { SayFailed("Not everything could be done", string.Join("\n", _leftOut)); _leftOut.Clear(); }, DispatcherPriority.ApplicationIdle);
    });

    /// <summary>Says in the bar at the bottom what a tool did, with what can be done next. It goes by itself, except when there is something to read.</summary>
    /// <param name="holds">False once the note is out of date; then it goes at once.</param>
    private BackgroundJob ShowToolNote(string head, string detail, bool stays, Func<bool>? holds, params (string Label, Action Do)[] next)
    {
        foreach (BackgroundJob old in _backgroundJobs.Where(j => j.IsNote && !j.Stays).ToList()) EndJob(old, false);
        BackgroundJob job = AddCard(head, new CancellationTokenSource());
        job.IsNote = true;
        job.Stays = stays;
        job.Running = false;
        job.Bar.Visibility = Visibility.Collapsed;
        job.Detail.Text = detail;
        void Add(Button b) { Slim(b); b.Margin = new Thickness(job.Buttons.Children.Count == 0 ? 0 : 6, 0, 0, 0); job.Buttons.Children.Add(b); }
        Add(DialogChrome.SecondaryButton("Close", (_, _) => EndJob(job, false)));
        for (int i = 0; i < next.Length; i++)
        {
            Action act = next[i].Do;
            RoutedEventHandler press = (_, _) => { EndJob(job, false); act(); };
            Add(i == next.Length - 1 && next[i].Label is not ("Undo" or "Change settings") ? DialogChrome.PrimaryButton(next[i].Label, press, isDefault: false) : DialogChrome.SecondaryButton(next[i].Label, press));
        }
        AppLogger.Action("Task", $"Finished: {head}");
        TimeSpan step = TimeSpan.FromMilliseconds(250), seen = TimeSpan.Zero;
        var clock = new DispatcherTimer { Interval = step };
        clock.Tick += (_, _) =>
        {
            if (!_backgroundJobs.Contains(job)) { clock.Stop(); return; }
            if ((IsActive || NotesAgeUnseen) && !job.Card.IsMouseOver && !job.Card.IsKeyboardFocusWithin && job.Card.IsVisible) seen += step;
            if (holds?.Invoke() == false || (!stays && seen >= NoteStays)) { clock.Stop(); EndJob(job, false); }
        };
        clock.Start();
        return job;
    }

    private void SayFailed(string what, string why) => ShowToolNote(what, why, stays: true, null);

    /// <summary>A tool changed the open document: it is there at once, and can be taken back or made again with other settings.</summary>
    private void NoteApplied(TabDoc tab, string head, string detail, Window dialog, RoutedEventHandler tool, bool stays = false, (string Label, Action Do)? more = null)
    {
        int revision = tab.CurrentRevision;
        bool Holds() => _tabs.Contains(tab) && tab.CurrentRevision == revision;
        bool Back()
        {
            if (!Holds() || !GoToTab(tab)) return false;
            UndoOrRedo(isRedo: false);
            return tab.CurrentRevision != revision;
        }
        // Nothing new was made: the change comes back, unless the document went another way meanwhile (then it is not the next step any more)
        void Forward()
        {
            if (!_tabs.Contains(tab) || tab.RedoStack.Count == 0 || tab.RedoStack[^1].Revision != revision) return;
            (bool home, TabDoc? front) = (_showingHome, FindTabForEngine(_activeView.Engine));
            if (!GoToTab(tab)) return;
            UndoOrRedo(isRedo: true, quiet: true);
            if (front is not null && !ReferenceEquals(front, tab)) GoToTab(front);
            if (home) SetHomeVisible(true);
            if (tab.CurrentRevision == revision) ShowUnlessNewer(Show);
        }
        List<object?> choices = ToolChoices.Read(dialog);
        List<(string, Action)> next = [];
        void Show() => ShowToolNote(head, detail, stays, Holds, [.. next]);
        next.Add(("Change settings", () => { if (Back()) Again(tab, dialog.GetType(), choices, tool, Forward); }));
        next.Add(("Undo", () => Back()));
        if (more is { } m) next.Add(m);
        Show();
    }

    /// <summary>A tool made a file of its own: it is saved, and can be opened, found or made again with other settings.</summary>
    /// <param name="tab">The document it was made from, null when that is not open.</param>
    private void NoteSaved(string path, string head, string detail, TabDoc? tab, Window dialog, RoutedEventHandler tool, bool stays = false, bool openHere = true, bool folderOnly = false)
    {
        List<object?> choices = ToolChoices.Read(dialog);
        List<(string, Action)> next = [];
        if (tab is not null) next.Add(("Change settings", () => Again(tab, dialog.GetType(), choices, tool, () => ShowUnlessNewer(Show))));
        next.Add(("Show in folder", () => ShowInFolder(path)));
        if (!folderOnly) next.Add(("Open", () => OpenMade(path, openHere)));
        void Show() => ShowToolNote(head, detail, stays, null, [.. next]);
        Show();
    }

    /// <summary>A tool found nothing to do.</summary>
    private void NoteUnchanged(string head, string detail, TabDoc? tab, Window dialog, RoutedEventHandler tool)
    {
        List<object?> choices = ToolChoices.Read(dialog);
        void Show() => ShowToolNote(head, detail, stays: false, null, tab is null ? [] : [("Change settings", () => Again(tab, dialog.GetType(), choices, tool, () => ShowUnlessNewer(Show)))]);
        Show();
    }

    /// <summary>A note that comes back does not push away the note of a tool that finished meanwhile.</summary>
    private void ShowUnlessNewer(Action show)
    {
        if (!_backgroundJobs.Any(j => j.IsNote && !j.Stays)) show();
    }

    private bool GoToTab(TabDoc tab)
    {
        int at = _tabs.IndexOf(tab);
        if (at < 0) return false;
        if (_showingHome) SetHomeVisible(false);
        if (!ReferenceEquals(_activeView.Engine, tab.Engine)) ActivateTab(at);
        return ReferenceEquals(_activeView.Engine, tab.Engine);
    }

    /// <param name="unused">Brings back what was there, for when the window is closed or stopped without a new result.</param>
    private void Again(TabDoc tab, Type window, List<object?> choices, RoutedEventHandler tool, Action unused)
    {
        if (!GoToTab(tab)) return;
        _sameChoices = (window, choices, unused);
        tool(this, new RoutedEventArgs());
    }

    private void ShowInFolder(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) { TellGone(path); return; }
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(Directory.Exists(path) ? path : "/select," + path);
            Outside.Start(psi);
        }
        catch (Exception ex) { AppLogger.Warn("Shell", "Could not show the file in its folder", ex.Message); TellNotOpened(path, ex); }
    }

    private void OpenMade(string path, bool here)
    {
        if (!File.Exists(path)) { TellGone(path); return; }
        if (here) { OpenPdfFile(path); return; }
        try { Outside.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { AppLogger.Warn("Convert", "Could not open the exported file", ex.Message); TellNotOpened(path, ex); }
    }

    private void TellGone(string path) =>
        MessageBox.Show(this, $"\"{Path.GetFileName(path)}\" is not there any more. It was moved, renamed or deleted.", "File Not Found", MessageBoxButton.OK, MessageBoxImage.Information);

    private void TellNotOpened(string path, Exception ex) =>
        MessageBox.Show(this, $"The file is saved, but Windows could not open it: {ex.Plain()}\n\n{path}", "Open File", MessageBoxButton.OK, MessageBoxImage.Information);

    /// <summary>While the user drags, or a question is open, nothing may change under their hands.</summary>
    private static bool HandsBusy() => System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed || System.Windows.Interop.ComponentDispatcher.IsThreadModal;
}
