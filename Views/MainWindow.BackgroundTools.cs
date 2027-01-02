using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace KoraKagaz;

public partial class MainWindow
{
    /// <summary>A tool that goes on working while the user reads or edits: a place in the bar at the bottom, first with its progress, then with its result. Never over the page.</summary>
    internal sealed class BackgroundJob
    {
        internal required string Title { get; init; }
        internal required CancellationTokenSource Cancel { get; init; }
        internal required Border Card { get; init; }
        internal required TextBlock Head { get; init; }
        internal required TextBlock Detail { get; init; }
        internal required ProgressBar Bar { get; init; }
        internal required StackPanel Buttons { get; init; }
        internal PdfEngine? Engine;
        /// <summary>The result belongs into the open document.</summary>
        internal bool ResultNotSaved;
        /// <summary>Whether the result needs an answer first, such as where to save it.</summary>
        internal Func<bool>? AsksFirst;
        /// <summary>The tool says itself what it did, so there is nothing to ask.</summary>
        internal bool SaysItself;
        /// <summary>Not a running tool but a message about a finished one.</summary>
        internal bool IsNote;
        internal bool Stays;
        /// <summary>What came out, when there is more to say than "saved".</summary>
        internal string? Outcome;
        /// <summary>There is no result to look at: the card goes away by itself.</summary>
        internal bool NothingToShow;
        internal bool Running = true;
        /// <summary>The user asked for the result, so it may come to the front.</summary>
        internal bool Pressed;
        /// <summary>True once the user asks for the result, false when there is none or it is not wanted.</summary>
        internal readonly TaskCompletionSource<bool> Taken = new();

        internal void Report(string message, double? percent)
        {
            if (!Running || Cancel.IsCancellationRequested) return;
            if (!string.IsNullOrWhiteSpace(message)) Detail.Text = message;
            Bar.IsIndeterminate = percent is null;
            if (percent is double p) Bar.Value = p;
        }
    }

    private readonly List<BackgroundJob> _backgroundJobs = [];
    internal IReadOnlyList<BackgroundJob> BackgroundJobs => _backgroundJobs;

    /// <summary>Shows a tool window. When its work takes longer it goes on in the background, and this waits until the user asks for the result.</summary>
    internal async Task<bool> ShowToolAsync(Window dialog, PdfEngine? document = null, bool resultNotSaved = false, Func<bool>? asksFirst = null, bool saysItself = false)
    {
        Action? unused = null;
        if (_sameChoices is { } same && same.Window == dialog.GetType())
        {
            unused = same.Unused;
            dialog.Loaded += (_, _) => ToolChoices.Put(dialog, same.Choices);
        }
        _sameChoices = null;
        bool taken = await ShowAndWaitAsync(dialog, document, resultNotSaved, asksFirst, saysItself);
        if (taken || unused is null) return taken;
        while (IsLoaded && HandsBusy()) await Task.Delay(200);
        if (IsLoaded) unused();
        return false;
    }

    private async Task<bool> ShowAndWaitAsync(Window dialog, PdfEngine? document, bool resultNotSaved, Func<bool>? asksFirst, bool saysItself)
    {
        if (dialog.ShowDialog() == true) return true;
        if (DialogChrome.ShellOf(dialog)?.Background is not { } job) return false;
        job.Engine = document;
        job.ResultNotSaved = resultNotSaved;
        job.AsksFirst = asksFirst;
        job.SaysItself = saysItself;
        bool taken = await job.Taken.Task;
        if (taken && job.Pressed && FindTabForEngine(document) is { } tab && _tabs.IndexOf(tab) is var at && at != _activeTabIndex) ActivateTab(at);
        return taken;
    }

    /// <summary>Puts a result that was made in the background into its document. Was the document changed meanwhile, the result opens beside it and nothing is lost.</summary>
    private bool TakeResult(PdfEngine document, string fileName, byte[] result, string actionLabel)
    {
        if (FindTabForEngine(document) is not null) return ApplyEditToView(_activeView, result, expectedEngine: document, actionLabel: actionLabel);
        string name = $"{System.IO.Path.GetFileNameWithoutExtension(fileName)} ({actionLabel}).pdf";
        OpenEngine(PdfEngine.OpenBytes(result, name, name));
        _tabs[^1].IsModified = true;
        RebuildTabStrip();
        _activeView.ShowToast("The document was changed or closed meanwhile, so the result is a document of its own");
        return false;
    }

    internal BackgroundJob MoveToBackground(string title, CancellationTokenSource cancel, Task<bool> work, string stopLabel = "Stop")
    {
        BackgroundJob job = AddCard(title, cancel);
        Button stop = DialogChrome.SecondaryButton(stopLabel, (_, _) => { });
        Slim(stop);
        stop.Click += (_, _) => { stop.IsEnabled = false; job.Detail.Text = "Stopping..."; try { cancel.Cancel(); } catch (ObjectDisposedException) { /* it finished in the same moment */ } };
        job.Buttons.Children.Add(stop);
        AppLogger.Action("Task", $"Goes on in the background: {title}");
        _ = FollowAsync(job, work);
        return job;
    }

    private BackgroundJob AddCard(string title, CancellationTokenSource cancel)
    {
        var head = new TextBlock { Text = title.TrimEnd('.'), FontSize = 11, FontWeight = FontWeights.SemiBold, MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        head.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        var detail = new TextBlock { FontSize = 11, Margin = new Thickness(8, 0, 0, 0), MaxWidth = 230, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Text = "You can go on working" };
        detail.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = detail });
        detail.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        var bar = new ProgressBar { Height = 5, Width = 90, Minimum = 0, Maximum = 100, IsIndeterminate = true, Margin = new Thickness(9, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        bar.SetResourceReference(ForegroundProperty, "KoraKagazAccentBrush");
        bar.SetResourceReference(BackgroundProperty, "KoraKagazWellBrush");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(9, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var card = new Border { Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center, Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { head, detail, bar, buttons } } };
        System.Windows.Automation.AutomationProperties.SetName(card, title);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(head, System.Windows.Automation.AutomationLiveSetting.Polite);

        var job = new BackgroundJob { Title = title, Cancel = cancel, Card = card, Head = head, Detail = detail, Bar = bar, Buttons = buttons };
        _backgroundJobs.Add(job);
        BackgroundJobsPanel.Children.Add(card);
        SyncJobsBar();
        MotionEffects.PopInFromRight(card, 24, 180);
        return job;
    }

    private async Task FollowAsync(BackgroundJob job, Task<bool> work)
    {
        bool done = false;
        try { done = await work; }
        catch (Exception ex) { AppLogger.Error("Task", $"Background tool failed: {job.Title}", ex); }
        job.Running = false;
        if (!done || !IsLoaded) { EndJob(job, false); return; }
        bool asks = job.AsksFirst?.Invoke() == true;
        if (job.SaysItself && !asks) { EndJob(job, true); return; }
        if (job.ResultNotSaved && !asks)
        {
            job.Detail.Text = "Putting it into the document...";
            while (IsLoaded && HandsBusy()) await Task.Delay(200);
            if (!IsLoaded) { EndJob(job, false); return; }
            DrainPendingViewEditsSynchronously(); // what is being typed into a form is a change of the document as well
            // Signatures are lost with any change, and a changed document may not be written over: only then the user is asked
            if (FindTabForEngine(job.Engine) is { Engine.SignatureCount: 0 }) { EndJob(job, true); return; }
        }
        bool elsewhere = job.ResultNotSaved && !asks && FindTabForEngine(job.Engine) is null;

        job.Head.Text = "Done: " + job.Title.TrimEnd('.');
        job.Detail.Text = job.Outcome ?? (elsewhere ? "The document was changed or closed meanwhile" : job.ResultNotSaved ? "Not saved yet" : "The file is saved");
        job.Bar.IsIndeterminate = false;
        job.Bar.Visibility = Visibility.Collapsed;
        job.Buttons.Children.Clear();
        Button close = DialogChrome.SecondaryButton(job.ResultNotSaved ? "Discard" : "Close", (_, _) => EndJob(job, false));
        Button show = DialogChrome.PrimaryButton(elsewhere ? "Open the result beside it" : asks ? "Save..." : job.ResultNotSaved ? "Use the result" : "Show result", (_, _) => { job.Pressed = true; EndJob(job, true); }, isDefault: false);
        Slim(close); Slim(show);
        close.Margin = new Thickness(0, 0, 6, 0);
        job.Buttons.Children.Add(close);
        if (!job.NothingToShow) { job.Buttons.Children.Add(show); return; }
        await Task.Delay(8000);
        EndJob(job, false);
    }

    private static void Slim(Button b) { b.Height = 20; b.MinWidth = 0; b.MinHeight = 0; b.Padding = new Thickness(8, 0, 8, 0); b.FontSize = 10.5; }

    /// <summary>Puts the running tools where the user is, and shows as many as there is room for: the last one first, the others behind a button.</summary>
    private void SyncJobsBar()
    {
        ContentControl host = _showingHome ? HomeJobsHost : WorkspaceJobsHost;
        if (!ReferenceEquals(host.Content, JobsBar)) { (_showingHome ? WorkspaceJobsHost : HomeJobsHost).Content = null; host.Content = JobsBar; }
        int room = ActualWidth >= 1500 ? 2 : 1, hidden = Math.Max(0, _backgroundJobs.Count - room);
        for (int i = 0; i < _backgroundJobs.Count; i++) _backgroundJobs[i].Card.Visibility = i >= hidden ? Visibility.Visible : Visibility.Collapsed;
        MoreJobsBtn.Content = $"+{hidden} more";
        MoreJobsBtn.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
        HomeJobsStrip.Visibility = _backgroundJobs.Count > 0 || StatusProgressPanel.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MoreJobs_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreJobsBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        foreach (BackgroundJob job in _backgroundJobs.Where(j => j.Card.Visibility != Visibility.Visible))
        {
            var entry = new System.Windows.Controls.MenuItem { Header = $"{job.Head.Text}  ·  {job.Detail.Text}" };
            entry.Click += (_, _) => { if (_backgroundJobs.Remove(job)) { _backgroundJobs.Add(job); BackgroundJobsPanel.Children.Remove(job.Card); BackgroundJobsPanel.Children.Add(job.Card); SyncJobsBar(); } };
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }

    private void EndJob(BackgroundJob job, bool take)
    {
        if (!_backgroundJobs.Remove(job)) return;
        BackgroundJobsPanel.Children.Remove(job.Card);
        SyncJobsBar();
        job.Taken.TrySetResult(take);
    }
}
