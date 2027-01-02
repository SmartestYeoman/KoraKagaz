using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using Grid = System.Windows.Controls.Grid;
using ListBox = System.Windows.Controls.ListBox;
using ListBoxItem = System.Windows.Controls.ListBoxItem;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;

namespace KoraKagaz;

/// <summary>
/// KoraKagaz v3.0 — Warm Swiss Atelier Dialog Design System (Built From Scratch).
/// Implements the exact 4 dialog archetypes from the blueprint:
/// 1. StudioShell (38px --surface header, full-bleed workspace, 48px --surface pinned footer)
/// 2. Master-Detail (full-height --chrome left queue + 360px --surface right rail)
/// 3. Split Inspector (345px --surface left controls + --chrome live preview stage)
/// 4. Focused Sheet (540px --surface single-column task sheet, zero preview chrome)
/// </summary>
internal static class DialogChrome
{
    public sealed record InDialogTaskContext(Window Dialog, StudioShell Shell);

    /// <summary>Extracts a 0-100 progress percentage from common status strings like "(3/10)", "Page 4 of 20", or "62%".</summary>
    public static bool TryExtractPercent(string? label, out double percent)
    {
        percent = 0;
        if (string.IsNullOrWhiteSpace(label)) return false;

        Match pctMatch = Regex.Match(label, @"(?<!\d)(\d{1,3}(?:\.\d+)?)\s*%");
        if (pctMatch.Success && double.TryParse(pctMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double p))
        {
            percent = Math.Clamp(p, 0, 100);
            return true;
        }

        Match fracMatch = Regex.Match(label, @"(?:\(|^|\s)(\d+)\s*(?:/|of)\s*(\d+)(?:\)|$|\s|[:.,])", RegexOptions.IgnoreCase);
        if (fracMatch.Success &&
            int.TryParse(fracMatch.Groups[1].Value, out int done) &&
            int.TryParse(fracMatch.Groups[2].Value, out int total) &&
            total > 0 && done <= total)
        {
            percent = Math.Clamp(done * 100.0 / total, 0, 100);
            return true;
        }
        return false;
    }

    public sealed class StudioShell
    {
        public Grid Workspace { get; }
        public Border HeaderBar { get; }
        public StackPanel HeaderRight { get; }
        public Border FooterBar { get; }
        public Grid FooterGrid { get; }

        private readonly Window _window;
        private readonly Grid _progressOverlay;
        private readonly TextBlock _progressTitleText;
        private readonly TextBlock _progressDetailText;
        private readonly ProgressBar _progressBar;
        private readonly TextBlock _progressMetaText;
        private readonly Button _progressCancelBtn;
        private readonly Border _closeGuardPanel;
        private readonly Button _guardKeepBtn;
        private readonly Button _guardCancelOnlyBtn;
        private readonly Button _guardCancelCloseBtn;

        private bool _isTaskRunning;
        private string _activeTaskTitle = string.Empty;
        private CancellationTokenSource? _activeTaskCts;
        private bool _closeAfterCancel;
        private bool _hasExplicitPercent;
        private double _lastPercent;

        public bool IsTaskRunning => _isTaskRunning;

        /// <summary>Set once the work goes on without this window.</summary>
        internal MainWindow.BackgroundJob? Background { get; private set; }

        /// <summary>How long a tool may keep its window before it goes on in the background.</summary>
        internal static TimeSpan KeepsWindow = TimeSpan.FromMilliseconds(300);

        /// <summary>Follows the work of a tool. What is not done after a moment goes on in the background and gives the document free.</summary>
        internal async Task<bool> Track(Task<bool> work)
        {
            if (_window.Owner is MainWindow main && !MotionEffects.SuppressForAudit && await Task.WhenAny(work, Task.Delay(KeepsWindow)) != work
                && _isTaskRunning && _activeTaskCts is { IsCancellationRequested: false } cts && _closeGuardPanel.Visibility != Visibility.Visible
                && !_window.OwnedWindows.Cast<Window>().Any())
            {
                Background = main.MoveToBackground(_activeTaskTitle, cts, work);
                _window.Close();
            }
            return await work;
        }

        internal StudioShell(
            Window window,
            Grid workspace,
            Border headerBar,
            StackPanel headerRight,
            Border footerBar,
            Grid footerGrid,
            Grid progressOverlay,
            TextBlock progressTitleText,
            TextBlock progressDetailText,
            ProgressBar progressBar,
            TextBlock progressMetaText,
            Button progressCancelBtn,
            Border closeGuardPanel,
            Button guardKeepBtn,
            Button guardCancelOnlyBtn,
            Button guardCancelCloseBtn)
        {
            _window = window;
            Workspace = workspace;
            HeaderBar = headerBar;
            HeaderRight = headerRight;
            FooterBar = footerBar;
            FooterGrid = footerGrid;
            _progressOverlay = progressOverlay;
            _progressTitleText = progressTitleText;
            _progressDetailText = progressDetailText;
            _progressBar = progressBar;
            _progressMetaText = progressMetaText;
            _progressCancelBtn = progressCancelBtn;
            _closeGuardPanel = closeGuardPanel;
            _guardKeepBtn = guardKeepBtn;
            _guardCancelOnlyBtn = guardCancelOnlyBtn;
            _guardCancelCloseBtn = guardCancelCloseBtn;

            _progressCancelBtn.Click += (_, _) => RequestCancelActiveTask(closeAfterCancel: false);
            _guardKeepBtn.Click += (_, _) => HideInlineCloseGuard();
            _guardCancelOnlyBtn.Click += (_, _) =>
            {
                HideInlineCloseGuard();
                RequestCancelActiveTask(closeAfterCancel: false);
            };
            _guardCancelCloseBtn.Click += (_, _) =>
            {
                HideInlineCloseGuard();
                RequestCancelActiveTask(closeAfterCancel: true);
            };
            _window.Closing += OnWindowClosing;
        }

        private void HideInlineCloseGuard()
        {
            _closeGuardPanel.Visibility = Visibility.Collapsed;
        }

        internal void ShowInlineCloseGuard()
        {
            if (!_isTaskRunning) return;
            if (_activeTaskCts?.IsCancellationRequested == true)
            {
                _closeAfterCancel = true;
                return;
            }
            _closeGuardPanel.Visibility = Visibility.Visible;
        }

        private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_isTaskRunning || Background is not null || MotionEffects.SuppressForAudit) return;

            e.Cancel = true;
            ShowInlineCloseGuard();
        }

        public void RequestCancelActiveTask(bool closeAfterCancel = false)
        {
            if (!_isTaskRunning || _activeTaskCts is null) return;
            if (closeAfterCancel) _closeAfterCancel = true;
            if (_activeTaskCts.IsCancellationRequested) return;
            _progressCancelBtn.IsEnabled = false;
            _progressCancelBtn.Content = "Cancelling...";
            _progressDetailText.Text = closeAfterCancel
                ? "Cancelling operation and closing — please wait..."
                : "Cancelling operation safely — please wait...";
            try { _activeTaskCts.Cancel(); }
            catch (ObjectDisposedException) { /* Document or window closed while this was running */ }
        }

        /// <summary>
        /// Runs an async background operation while keeping the dialog open with a live progress bar,
        /// elapsed timer, Cancel button, and non-blocking inline close-guard protection.
        /// </summary>
        public async Task<T> RunInDialogAsync<T>(
            string title,
            Func<Action<string, double?>, CancellationToken, Task<T>> work,
            string? initialDetail = null)
        {
            if (_isTaskRunning)
                throw new InvalidOperationException("Another task is already running in this dialog.");

            using var cts = new CancellationTokenSource();
            _isTaskRunning = true;
            _activeTaskTitle = title;
            _activeTaskCts = cts;
            _closeAfterCancel = false;
            _hasExplicitPercent = false;
            _lastPercent = 0;

            _progressTitleText.Text = title;
            _progressDetailText.Text = string.IsNullOrWhiteSpace(initialDetail) ? "Working offline..." : initialDetail;
            _progressBar.IsIndeterminate = true;
            _progressBar.Value = 0;
            _progressCancelBtn.Visibility = Visibility.Visible;
            _progressCancelBtn.Content = "Cancel";
            _progressCancelBtn.IsEnabled = true;
            _progressMetaText.Text = "Elapsed 00:00";
            _closeGuardPanel.Visibility = Visibility.Collapsed;
            _progressOverlay.Visibility = Visibility.Visible;

            MainWindow? ownerMain = _window.Owner as MainWindow;
            ownerMain?.BeginTaskProgress(title, cts: cts, inDialog: true);

            var sw = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            void SyncMeta()
            {
                string elapsed = $"{(int)sw.Elapsed.TotalMinutes:00}:{sw.Elapsed.Seconds:00}";
                _progressMetaText.Text = _hasExplicitPercent
                    ? $"Elapsed {elapsed}  ·  {Math.Round(_lastPercent):0}%"
                    : $"Elapsed {elapsed}";
            }
            timer.Tick += (_, _) => SyncMeta();
            timer.Start();

            void Report(string msg, double? pct)
            {
                void ApplyUi()
                {
                    if (!_isTaskRunning) return;
                    if (!cts.IsCancellationRequested && !string.IsNullOrWhiteSpace(msg))
                        _progressDetailText.Text = msg;

                    double? resolvedPct = pct;
                    if (resolvedPct is null && TryExtractPercent(msg, out double parsed))
                        resolvedPct = parsed;

                    if (resolvedPct is double v)
                    {
                        _hasExplicitPercent = true;
                        _lastPercent = Math.Clamp(v, 0, 100);
                        _progressBar.IsIndeterminate = false;
                        _progressBar.Value = _lastPercent;
                    }
                    SyncMeta();
                    ownerMain?.UpdateTaskProgress(string.IsNullOrWhiteSpace(msg) ? title : msg, resolvedPct);
                    Background?.Report(msg, resolvedPct);
                }

                if (_window.Dispatcher.CheckAccess()) ApplyUi();
                else _window.Dispatcher.BeginInvoke(ApplyUi);
            }

            bool completedNormally = false;
            try
            {
                T result = await work(Report, cts.Token);
                completedNormally = true;
                return result;
            }
            finally
            {
                timer.Stop();
                sw.Stop();
                // If the task finished cleanly before the user cancelled, auto-dismiss the guard and keep the completed result.
                bool shouldClose = !completedNormally && _closeAfterCancel;
                _isTaskRunning = false;
                    _activeTaskTitle = string.Empty;
                _activeTaskCts = null;
                _closeAfterCancel = false;
                _closeGuardPanel.Visibility = Visibility.Collapsed;
                _progressOverlay.Visibility = Visibility.Collapsed;
                _progressBar.IsIndeterminate = true;
                _progressBar.Value = 0;
                ownerMain?.EndTaskProgress(cts, inDialog: true);

                if (shouldClose && _window.IsLoaded)
                {
                    try { _window.DialogResult = false; } catch { /* DialogResult throws when the window was not opened with ShowDialog. */ _window.Close(); }
                }
            }
        }

        public void SetFooter(UIElement[]? leftItems, UIElement[] rightItems)
        {
            FooterGrid.Children.Clear();
            FooterGrid.ColumnDefinitions.Clear();
            FooterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            FooterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (leftItems is { Length: > 0 })
            {
                // In a narrow window the buttons go on a second line instead of under the ones on the right
                var leftPanel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
                for (int i = 0; i < leftItems.Length; i++)
                {
                    // The gap stands on the right, so that a second line begins where the first does
                    if (leftItems[i] is FrameworkElement fe && fe.Margin == new Thickness(0))
                        fe.Margin = new Thickness(0, 2, 8, 2);
                    leftPanel.Children.Add(leftItems[i]);
                }
                Grid.SetColumn(leftPanel, 0);
                FooterGrid.Children.Add(leftPanel);
            }

            if (rightItems.Length > 0)
            {
                var rightPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                for (int i = 0; i < rightItems.Length; i++)
                {
                    if (rightItems[i] is FrameworkElement fe && i > 0 && fe.Margin == new Thickness(0))
                        fe.Margin = new Thickness(8, 0, 0, 0);
                    rightPanel.Children.Add(rightItems[i]);
                }
                Grid.SetColumn(rightPanel, 1);
                FooterGrid.Children.Add(rightPanel);
            }
        }
    }

    public sealed record SplitPanes(Grid Root, Border LeftPane, Border RightPane);

    /// <summary>
    /// Creates an exact Warm Swiss Atelier window shell:
    /// - 38px --surface header bar with title, optional badge chip, header-right slot & close button
    /// - Full-bleed workspace grid
    /// - 48px --surface pinned footer bar with hairline top border
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, StudioShell> Shells = [];
    internal static StudioShell? ShellOf(Window window) => Shells.TryGetValue(window, out StudioShell? shell) ? shell : null;

    public static StudioShell CreateStudioShell(
        FluentWindow win,
        string title,
        double width,
        double? height = null,
        bool resizable = true,
        double? minWidth = null,
        double? minHeight = null,
        string? subtitleChip = null,
        string? iconKey = null,
        bool showLogo = false)
    {
        win.Title = title;
        double maxW = Math.Max(480.0, SystemParameters.WorkArea.Width - 36.0);
        double maxH = Math.Max(380.0, SystemParameters.WorkArea.Height - 36.0);
        win.Width = Math.Min(width, maxW);
        if (height is double h)
            win.Height = Math.Min(h, maxH);
        else
        {
            win.MinHeight = Math.Min(minHeight ?? 180.0, maxH);
            win.SizeToContent = SizeToContent.Height;
        }

        if (minWidth is double mw) win.MinWidth = Math.Min(mw, maxW);
        else win.MinWidth = Math.Min(Math.Min(width, 360.0), maxW);
        if (minHeight is double mh) win.MinHeight = Math.Min(mh, maxH);

        win.ResizeMode = resizable ? ResizeMode.CanResizeWithGrip : ResizeMode.NoResize;
        win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        win.Loaded += (_, _) => NameInputs(win);
        win.PreviewGotKeyboardFocus += (_, e) => { if (e.NewFocus is Visual v && VisualTreeHelper.GetParent(v) is { } around) NameInputs(around); }; // parts built later
        SetKeyboardInside(win, true);
        win.ExtendsContentIntoTitleBar = true;
        win.WindowBackdropType = WindowBackdropType.None;
        win.WindowCornerPreference = WindowCornerPreference.Round;
        win.UseLayoutRounding = true;
        win.SnapsToDevicePixels = false;
        RenderOptions.SetBitmapScalingMode(win, BitmapScalingMode.HighQuality);
        RenderOptions.SetEdgeMode(win, EdgeMode.Unspecified);
        TextOptions.SetTextFormattingMode(win, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(win, TextRenderingMode.ClearType);

        var root = new Grid();
        root.SetResourceReference(Panel.BackgroundProperty, "KoraKagazChromeBrush");
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 52 });

        // 38px Warm Swiss Atelier Header Bar (.dlg-head)
        var headerBar = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 0, 0, 0)
        };
        headerBar.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        headerBar.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");

        var headerDock = new DockPanel();
        var headerRight = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var closeBtn = new Button
        {
            Content = "\uE8BB",    // the close sign of the Windows icon font that the style sets
            Height = 38,
            ToolTip = "Close"
        };
        if (Application.Current?.TryFindResource("AtelierWinCloseBtn") is Style closeStyle)
            closeBtn.Style = closeStyle;
        StudioShell? shellRef = null;
        void TryCloseDialog()
        {
            if (shellRef?.IsTaskRunning == true)
            {
                win.Close();
                return;
            }
            try { win.DialogResult = false; } catch { /* DialogResult throws when the window was not opened with ShowDialog. */ win.Close(); }
        }
        System.Windows.Automation.AutomationProperties.SetName(closeBtn, "Close");
        closeBtn.Click += (_, _) => TryCloseDialog();

        var rightHost = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        WindowChrome.SetIsHitTestVisibleInChrome(rightHost, true);
        rightHost.Children.Add(headerRight);
        rightHost.Children.Add(closeBtn);
        DockPanel.SetDock(rightHost, Dock.Right);
        headerDock.Children.Add(rightHost);

        // The title comes last, so that it gets the room that icon and label leave, and is shortened instead of pushing them out
        var titleLeft = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        if (showLogo)
        {
            var mark = KoraKagazBrand.CreateLogoMark(17, animated: false);
            mark.Margin = new Thickness(0, 0, 8, 0);
            titleLeft.Children.Add(mark);
        }
        else if (!string.IsNullOrEmpty(iconKey))
        {
            var icEl = AtelierIcons.Create(iconKey, 15, "KoraKagazAccentTextBrush");
            icEl.Margin = new Thickness(0, 0, 8, 0);
            titleLeft.Children.Add(icEl);
        }

        var titleTb = new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");

        if (!string.IsNullOrEmpty(subtitleChip))
        {
            var chip = Chip(subtitleChip, "muted");
            chip.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(chip, Dock.Right);
            titleLeft.Children.Add(chip);
        }
        titleLeft.Children.Add(new MiddleText(titleTb));

        headerDock.Children.Add(titleLeft);
        headerBar.Child = headerDock;

        // Allow dragging dialog by clicking anywhere on the header bar
        headerBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed && e.OriginalSource is not Button)
            {
                try { win.DragMove(); }
                catch (InvalidOperationException) { /* Mouse released before DragMove dispatch */ }
            }
        };

        Grid.SetRow(headerBar, 0);
        root.Children.Add(headerBar);

        // Full-bleed Workspace
        var workspace = new Grid();
        Grid.SetRow(workspace, 1);
        root.Children.Add(workspace);

        // 52px Pinned Footer Bar (.dlg-foot)
        var footerGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        var footerBar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 6, 16, 6),
            Child = footerGrid
        };
        footerBar.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        footerBar.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        Grid.SetRow(footerBar, 2);
        root.Children.Add(footerBar);

        // Built-in In-Dialog Task Progress Overlay (Collapsed when idle — zero layout impact on resting dialogs)
        var progressTitleTb = new TextBlock { Text = "Working...", FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        progressTitleTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");

        var progressDetailTb = new TextBlock { Text = "Processing offline...", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 12) };
        progressDetailTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");

        var progressBar = new ProgressBar { Height = 8, Minimum = 0, Maximum = 100, IsIndeterminate = true };
        progressBar.SetResourceReference(ProgressBar.ForegroundProperty, "KoraKagazAccentBrush");
        progressBar.SetResourceReference(ProgressBar.BackgroundProperty, "KoraKagazWellBrush");

        var progressMetaTb = new TextBlock { Text = "Elapsed 00:00", FontSize = 11.2, VerticalAlignment = VerticalAlignment.Center };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily monoF) progressMetaTb.FontFamily = monoF;
        progressMetaTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");

        var progressCancelBtn = SecondaryButton("Cancel", (_, _) => { });
        progressCancelBtn.Height = 28;
        progressCancelBtn.Padding = new Thickness(12, 0, 12, 0);

        var progressFoot = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(progressCancelBtn, Dock.Right);
        progressFoot.Children.Add(progressCancelBtn);
        progressFoot.Children.Add(progressMetaTb);

        var progressBody = new StackPanel();
        progressBody.Children.Add(progressTitleTb);
        progressBody.Children.Add(progressDetailTb);
        progressBody.Children.Add(progressBar);
        progressBody.Children.Add(progressFoot);

        // Non-blocking inline Close Guard (auto-dismisses if task finishes while user is deciding)
        var guardMsg = new TextBlock
        {
            Text = "Task is still running. Stop it or keep going?",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 9)
        };
        guardMsg.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");

        var guardKeepBtn = PrimaryButton("Keep Running", (_, _) => { });
        guardKeepBtn.Height = 27;
        guardKeepBtn.Padding = new Thickness(10, 0, 10, 0);
        guardKeepBtn.FontSize = 11.2;

        var guardCancelOnlyBtn = SecondaryButton("Cancel Task", (_, _) => { });
        guardCancelOnlyBtn.Height = 27;
        guardCancelOnlyBtn.Padding = new Thickness(10, 0, 10, 0);
        guardCancelOnlyBtn.FontSize = 11.2;
        guardCancelOnlyBtn.Margin = new Thickness(6, 0, 0, 0);

        var guardCancelCloseBtn = SecondaryButton("Cancel & Close", (_, _) => { });
        guardCancelCloseBtn.Height = 27;
        guardCancelCloseBtn.Padding = new Thickness(10, 0, 10, 0);
        guardCancelCloseBtn.FontSize = 11.2;
        guardCancelCloseBtn.Margin = new Thickness(6, 0, 0, 0);

        var guardBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        guardBtns.Children.Add(guardKeepBtn);
        guardBtns.Children.Add(guardCancelOnlyBtn);
        guardBtns.Children.Add(guardCancelCloseBtn);

        var guardStack = new StackPanel();
        guardStack.Children.Add(guardMsg);
        guardStack.Children.Add(guardBtns);

        var closeGuardPanel = new Border
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 14, 0, 0),
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Child = guardStack
        };
        closeGuardPanel.SetResourceReference(Border.BackgroundProperty, "KoraKagazWarnSoftBrush");
        closeGuardPanel.SetResourceReference(Border.BorderBrushProperty, "KoraKagazWarnBorderBrush");
        progressBody.Children.Add(closeGuardPanel);

        var progressCard = new Border
        {
            MaxWidth = 440,
            MinWidth = 320,
            Margin = new Thickness(24),
            Padding = new Thickness(20, 18, 20, 16),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1.2),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = progressBody
        };
        progressCard.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceElevBrush");
        progressCard.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBorderBrush");

        var progressOverlay = new Grid { Visibility = Visibility.Collapsed };
        progressOverlay.SetResourceReference(Panel.BackgroundProperty, "KoraKagazDimBrush");
        Panel.SetZIndex(progressOverlay, 90);
        Grid.SetRow(progressOverlay, 1);
        Grid.SetRowSpan(progressOverlay, 2);
        progressOverlay.Children.Add(progressCard);
        root.Children.Add(progressOverlay);

        // PreviewKeyDown intercepts Escape BEFORE any hidden footer button's IsCancel=True can fire!
        win.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && shellRef?.IsTaskRunning == true)
            {
                e.Handled = true;
                shellRef.ShowInlineCloseGuard();
            }
        };

        win.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !e.Handled)
            {
                e.Handled = true;
                TryCloseDialog();
            }
        };

        win.Content = root;
        shellRef = new StudioShell(
            win, workspace, headerBar, headerRight, footerBar, footerGrid,
            progressOverlay, progressTitleTb, progressDetailTb, progressBar, progressMetaTb, progressCancelBtn,
            closeGuardPanel, guardKeepBtn, guardCancelOnlyBtn, guardCancelCloseBtn);
        Shells.AddOrUpdate(win, shellRef);
        return shellRef;
    }

    /// <summary>Archetype B: Master-Detail (full-height --chrome left queue + right --surface config rail).</summary>
    public static SplitPanes CreateMasterDetail(double rightWidth = 360)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(rightWidth) });

        var leftPane = new Border();
        leftPane.SetResourceReference(Border.BackgroundProperty, "KoraKagazChromeBrush");
        Grid.SetColumn(leftPane, 0);

        var rightPane = new Border
        {
            BorderThickness = new Thickness(1, 0, 0, 0),
            Padding = new Thickness(16, 14, 16, 14)
        };
        rightPane.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        rightPane.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        Grid.SetColumn(rightPane, 1);

        grid.Children.Add(leftPane);
        grid.Children.Add(rightPane);
        return new SplitPanes(grid, leftPane, rightPane);
    }

    /// <summary>Archetype C: Split Inspector (left --surface controls rail + right --chrome preview stage).</summary>
    public static SplitPanes CreateSplitInspector(double leftWidth = 345)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(leftWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftPane = new Border
        {
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(16, 14, 16, 14)
        };
        leftPane.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        leftPane.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        Grid.SetColumn(leftPane, 0);

        var rightPane = new Border();
        rightPane.SetResourceReference(Border.BackgroundProperty, "KoraKagazChromeBrush");
        Grid.SetColumn(rightPane, 1);

        grid.Children.Add(leftPane);
        grid.Children.Add(rightPane);
        return new SplitPanes(grid, leftPane, rightPane);
    }

    /// <summary>Archetype D: Focused Sheet (540px --surface body, zero preview chrome).</summary>
    public static Border CreateFocusedSheetBody(UIElement content, Thickness? padding = null)
    {
        var bd = new Border
        {
            Padding = padding ?? new Thickness(18, 16, 18, 16),
            Child = content
        };
        bd.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        return bd;
    }

    // =========================================================================
    // Shared Warm Swiss Atelier Primitives (Exact Blueprint CSS 1:1)
    // =========================================================================

    public static TextBlock Eyebrow(string text, double topMargin = 0, double bottomMargin = 8)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, topMargin, 0, bottomMargin)
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        return tb;
    }

    public static TextBlock FieldLabel(string text, double bottomMargin = 4)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(0, 0, 0, bottomMargin)
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        return tb;
    }

    public static Border HairlineDivider(double topMargin = 12, double bottomMargin = 12)
    {
        var b = new Border { Height = 1, Margin = new Thickness(0, topMargin, 0, bottomMargin) };
        b.SetResourceReference(Border.BackgroundProperty, "KoraKagazBorderBrush");
        return b;
    }

    public static Ellipse StatusDot(string variant = "success", double size = 6)
    {
        var e = new Ellipse { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        string key = variant switch
        {
            "accent" => "KoraKagazAccentTextBrush",
            "info"   => "KoraKagazInfoBrush",
            "warn"   => "KoraKagazWarnBrush",
            "muted"  => "KoraKagazInk3Brush",
            _        => "KoraKagazSuccessBrush"
        };
        e.SetResourceReference(Shape.FillProperty, key);
        return e;
    }

    /// <summary>
    /// Buttons, switches and sliders inside take the keyboard. On in windows and on the home screen; off on the toolbars over a page,
    /// where the arrow keys must go on moving the page after a click.
    /// </summary>
    public static readonly DependencyProperty KeyboardInsideProperty = DependencyProperty.RegisterAttached(
        "KeyboardInside", typeof(bool), typeof(DialogChrome), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetKeyboardInside(DependencyObject at) => (bool)at.GetValue(KeyboardInsideProperty);
    public static void SetKeyboardInside(DependencyObject at, bool value) => at.SetValue(KeyboardInsideProperty, value);

    /// <summary>A drawn tile or chip that works with the mouse, with Tab plus Space or Enter, and for screen readers.</summary>
    public static void ClickableByKeyboard(Border tile, string name, Action click)
    {
        tile.Focusable = true;
        tile.FocusVisualStyle = Application.Current?.TryFindResource("AtelierFocusRing") as Style;
        System.Windows.Automation.AutomationProperties.SetName(tile, name);
        tile.MouseLeftButtonDown += (_, _) => { tile.Focus(); click(); };
        tile.KeyDown += (_, e) =>
        {
            if (e.Key is not (System.Windows.Input.Key.Space or System.Windows.Input.Key.Enter)) return;
            e.Handled = true;
            click();
        };
    }

    /// <summary>Says at once, below the box, when the pages typed in it do not exist. Not only after the button was pressed.</summary>
    public static void SayIfNoPages(System.Windows.Controls.TextBox box, Func<int> pageCount)
    {
        Entries.SayWhenWrong(box, () => PdfOperations.TryParsePageRanges(box.Text, pageCount(), out string reason) is null ? reason : null);
    }

    /// <summary>A list, box or slider without a name of its own is called what is written above or beside it, so that a screen reader can say it.</summary>
    internal static void NameInputs(DependencyObject at)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(at, i);
            if (child is ComboBox or System.Windows.Controls.TextBox or System.Windows.Controls.PasswordBox or Slider && System.Windows.Automation.AutomationProperties.GetName(child).Length == 0
                && ((FrameworkElement)child).TemplatedParent is null && WrittenBeside((FrameworkElement)child) is { } text)
                System.Windows.Automation.AutomationProperties.SetName(child, text);
            NameInputs(child);
        }
    }

    private static string? WrittenBeside(FrameworkElement input)
    {
        FrameworkElement at = input;
        for (int up = 0; up < 3 && at.Parent is FrameworkElement parent; up++, at = parent)
            if (parent is Panel p)
                for (int i = p.Children.IndexOf(at) - 1; i >= 0; i--)
                    if (p.Children[i] is TextBlock { Text.Length: > 1 } t) return t.Text;
        return null;
    }

    public static void FocusNamed(DependencyObject root, string name)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement { Focusable: true } b && System.Windows.Automation.AutomationProperties.GetName(b) == name) { b.Focus(); return; }
            FocusNamed(child, name);
        }
    }

    public static Border Chip(string text, string variant = "muted", bool mono = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (mono && Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf)
            tb.FontFamily = mf;

        (string bg, string fg, string br) = variant switch
        {
            "success" => ("KoraKagazSuccessSoftBrush", "KoraKagazSuccessBrush", "KoraKagazSuccessBorderBrush"),
            "warn"    => ("KoraKagazWarnSoftBrush",    "KoraKagazWarnBrush",    "KoraKagazWarnBorderBrush"),
            "info"    => ("KoraKagazInfoSoftBrush",    "KoraKagazInfoBrush",    "KoraKagazInfoBorderBrush"),
            "accent"  => ("KoraKagazAccentSoftBrush",  "KoraKagazAccentTextBrush",  "KoraKagazAccentBorderBrush"),
            _         => ("KoraKagazWellBrush",        "KoraKagazInk2Brush",    "KoraKagazBorderBrush")
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, fg);

        var pill = new Border
        {
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 2, 8, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = false,
            Child = tb
        };
        pill.SetResourceReference(Border.BackgroundProperty, bg);
        pill.SetResourceReference(Border.BorderBrushProperty, br);
        return pill;
    }

    public static Border NewPill(string text = "NEW")
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 9,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazAccentTextBrush");
        var bd = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = false,
            Child = tb
        };
        bd.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentSoftBrush");
        bd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazAccentBorderBrush");
        return bd;
    }

    /// <summary>
    /// Exact Blueprint .opt-tile with 3px left Swiss Vermilion bar when active.
    /// </summary>
    public static Border OptionTile(
        RadioButton radio,
        string title,
        string? description = null,
        UIElement? rightBadge = null,
        UIElement? extraContent = null,
        double bottomMargin = 6)
    {
        // Not seen, but there: it takes the keyboard and speaks to screen readers, the tile shows where the keyboard is
        (radio.Opacity, radio.Width, radio.Height, radio.IsHitTestVisible, radio.FocusVisualStyle) = (0, 1, 1, false, null);
        radio.HorizontalAlignment = HorizontalAlignment.Left;
        System.Windows.Automation.AutomationProperties.SetName(radio, title);
        if (description is not null) System.Windows.Automation.AutomationProperties.SetHelpText(radio, description);

        var accentBar = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(3, 0, 0, 3),
            Margin = new Thickness(0, 3, 0, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Visibility = radio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed
        };
        accentBar.SetResourceReference(Border.BackgroundProperty, "KoraKagazAccentBrush");

        var contentStack = new StackPanel { Margin = new Thickness(13, 9, 11, 9) };
        var titleDock = new DockPanel();
        if (rightBadge is not null)
        {
            DockPanel.SetDock(rightBadge, Dock.Right);
            titleDock.Children.Add(rightBadge);
        }
        var titleTb = new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        titleDock.Children.Add(titleTb);
        contentStack.Children.Add(titleDock);

        if (!string.IsNullOrWhiteSpace(description))
        {
            var descTb = new TextBlock
            {
                Text = description,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            };
            descTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            contentStack.Children.Add(descTb);
        }
        if (extraContent is not null)
        {
            if (extraContent is FrameworkElement fe) fe.Margin = new Thickness(0, 8, 0, 0);
            contentStack.Children.Add(extraContent);
        }

        var inner = new Grid();
        inner.Children.Add(radio);
        inner.Children.Add(accentBar);
        inner.Children.Add(contentStack);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, bottomMargin),
            Cursor = Cursors.Hand,
            Child = inner
        };

        void Sync()
        {
            bool on = radio.IsChecked == true;
            accentBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            card.SetResourceReference(Border.BackgroundProperty, on ? "KoraKagazAccentSoftBrush" : "KoraKagazSurfaceElevBrush");
            card.SetResourceReference(Border.BorderBrushProperty, radio.IsKeyboardFocused ? "KoraKagazAccentBrush" : on ? "KoraKagazAccentBorderBrush" : "KoraKagazBorderBrush");
        }
        radio.IsKeyboardFocusedChanged += (_, _) => Sync();
        radio.Checked += (_, _) => Sync();
        radio.Unchecked += (_, _) => Sync();
        card.MouseLeftButtonDown += (_, _) => { if (radio.IsEnabled) radio.IsChecked = true; };
        Sync();
        return card;
    }

    public static UniformGrid PresetPillGrid(IReadOnlyList<(string Label, Action OnClick, bool InitialActive)> items, int columns = 0)
    {
        int cols = columns > 0 ? columns : Math.Max(1, items.Count);
        int rows = (int)Math.Ceiling(items.Count / (double)cols);
        var grid = new UniformGrid { Rows = rows, Columns = cols };
        var btns = new List<ToggleButton>();
        Style? style = Application.Current?.TryFindResource("AtelierPresetPill") as Style;

        for (int i = 0; i < items.Count; i++)
        {
            int idx = i;
            bool lastInRow = ((i + 1) % cols) == 0 || i == items.Count - 1;
            bool lastRow = (i / cols) >= rows - 1;
            var tb = new ToggleButton
            {
                Content = items[i].Label,
                IsChecked = items[i].InitialActive,
                Margin = new Thickness(0, 0, lastInRow ? 0 : 4, lastRow ? 0 : 4)
            };
            if (style is not null) tb.Style = style;
            tb.Click += (_, _) =>
            {
                for (int j = 0; j < btns.Count; j++) btns[j].IsChecked = j == idx;
                items[idx].OnClick();
            };
            btns.Add(tb);
            grid.Children.Add(tb);
        }
        return grid;
    }

    /// <summary>Exact Blueprint .metric-strip with big tabular value, status chip, progress bar & detail line.</summary>
    public static Border MetricStrip(
        string eyebrow,
        string initialValue,
        out TextBlock valueText,
        out TextBlock detailText,
        out Border barFill,
        UIElement? rightChip = null,
        string initialDetail = "",
        bool showProgressBar = false)
    {
        var sp = new StackPanel();
        sp.Children.Add(Eyebrow(eyebrow, 0, 4));

        var row = new DockPanel();
        if (rightChip is not null)
        {
            DockPanel.SetDock(rightChip, Dock.Right);
            row.Children.Add(rightChip);
        }
        valueText = new TextBlock
        {
            Text = initialValue,
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf)
            valueText.FontFamily = mf;
        valueText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        row.Children.Add(valueText);
        sp.Children.Add(row);

        barFill = new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 0
        };
        barFill.SetResourceReference(Border.BackgroundProperty, "KoraKagazSuccessBrush");

        if (showProgressBar)
        {
            var track = new Border
            {
                Height = 5,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 7, 0, 5),
                ClipToBounds = true,
                Child = barFill
            };
            track.SetResourceReference(Border.BackgroundProperty, "KoraKagazBorderStrongBrush");
            sp.Children.Add(track);
        }

        detailText = new TextBlock
        {
            Text = initialDetail,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = string.IsNullOrWhiteSpace(initialDetail) ? Visibility.Collapsed : Visibility.Visible
        };
        detailText.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        sp.Children.Add(detailText);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 12, 12, 12), // multiples of 4 stay whole at 125 %, otherwise the last line is cut
            Child = sp
        };
        card.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        return card;
    }

    /// <summary>Exact Blueprint 32x18 pill switch row (.switch-row + .sw).</summary>
    public static DockPanel ToggleSwitchRow(string label, bool initialOn, Action<bool> onChanged, out ToggleButton toggle)
    {
        var tb = new ToggleButton
        {
            IsChecked = initialOn,
            Width = 32,
            Height = 18,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(tb, label);
        if (Application.Current?.TryFindResource("AtelierFocusRing") is Style ring) tb.FocusVisualStyle = ring;

        var track = new Border { Width = 32, Height = 18, CornerRadius = new CornerRadius(9) };
        var thumb = new Ellipse
        {
            Width = 14,
            Height = 14,
            Fill = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        var canvas = new Grid();
        canvas.Children.Add(track);
        canvas.Children.Add(thumb);
        tb.Content = canvas;
        tb.Background = Brushes.Transparent;
        tb.BorderThickness = new Thickness(0);
        tb.Padding = new Thickness(0);
        tb.Template = new ControlTemplate(typeof(ToggleButton))
        {
            VisualTree = new FrameworkElementFactory(typeof(ContentPresenter))
        };

        void Sync()
        {
            bool on = tb.IsChecked == true;
            track.SetResourceReference(Border.BackgroundProperty, on ? "KoraKagazAccentBrush" : "KoraKagazBorderStrongBrush");
            thumb.Margin = new Thickness(on ? 16 : 2, 0, 0, 0);
        }
        tb.Checked += (_, _) => { Sync(); onChanged(true); };
        tb.Unchecked += (_, _) => { Sync(); onChanged(false); };
        Sync();

        toggle = tb;
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4), Cursor = Cursors.Hand };
        DockPanel.SetDock(tb, Dock.Right);
        row.Children.Add(tb);

        var lbl = new TextBlock
        {
            Text = label,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        row.Children.Add(lbl);
        row.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is not ToggleButton && tb.IsEnabled)
                tb.IsChecked = tb.IsChecked != true;
        };
        return row;
    }

    public static Border DiagnosticStrip(string text, string dotVariant = "success", double topMargin = 12)
    {
        var dock = new DockPanel { LastChildFill = true };
        var dot = StatusDot(dotVariant, 6);
        dot.Margin = new Thickness(0, 4, 8, 0);
        dot.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(dot, Dock.Left);
        dock.Children.Add(dot);

        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        if (Application.Current?.TryFindResource("AtelierMonoFont") is FontFamily mf)
            tb.FontFamily = mf;
        tb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
        dock.Children.Add(tb);

        var bd = new Border
        {
            Margin = new Thickness(0, topMargin, 0, 0),
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = dock
        };
        bd.SetResourceReference(Border.BackgroundProperty, "KoraKagazWellBrush");
        bd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        return bd;
    }

    public static Button PrimaryButton(string text, RoutedEventHandler onClick, bool isDefault = true)
    {
        var btn = new Button { Content = text, IsDefault = isDefault };
        if (Application.Current?.TryFindResource("AtelierPrimaryBtn") is Style s) btn.Style = s;
        btn.Click += (sender, e) => { if (text is "Close" or "Done" or "Keep Running" || !Entries.StopAtWrong(btn)) onClick(sender, e); };
        return btn;
    }

    public static Button PrimaryButton(string text, Func<object, RoutedEventArgs, Task> onClickAsync, bool isDefault = true)
        => PrimaryButton(text, WrapAsyncClick(text, onClickAsync), isDefault);

    internal static Style? ButtonLook(string name) => Application.Current?.TryFindResource(name) as Style;

    public static Button SecondaryButton(string text, RoutedEventHandler onClick, bool isCancel = false)
    {
        var btn = new Button { Content = text, IsCancel = isCancel };
        if (Application.Current?.TryFindResource("AtelierBtn") is Style s) btn.Style = s;
        btn.Click += onClick;
        return btn;
    }

    public static Button SecondaryButton(string text, Func<object, RoutedEventArgs, Task> onClickAsync, bool isCancel = false)
        => SecondaryButton(text, WrapAsyncClick(text, onClickAsync), isCancel);

    /// <summary>Says on the button itself for a moment what came of it, for work whose result may look the same as before.</summary>
    internal static void SayFor2Seconds(this Button btn, string text)
    {
        if (btn.Tag is DispatcherTimer) return;
        object was = btn.Content;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => { timer.Stop(); btn.Tag = null; btn.Content = was; btn.IsHitTestVisible = true; };
        (btn.Tag, btn.MinWidth, btn.Content, btn.IsHitTestVisible) = (timer, btn.ActualWidth, text, false);
        timer.Start();
    }

    /// <summary>A button that can be pressed only while there is something for it to do. One that is there and does nothing looks broken.</summary>
    internal static Button OnlyWhen(this Button btn, Func<bool> can)
    {
        void Look(object? sender, EventArgs e) => btn.IsEnabled = can();
        EventHandler look = Look; // the command manager holds it weakly; the button keeps it
        btn.LayoutUpdated += look;
        btn.Loaded += (_, _) => { CommandManager.RequerySuggested += look; look(btn, EventArgs.Empty); };
        btn.Unloaded += (_, _) => CommandManager.RequerySuggested -= look;
        btn.Click += (_, _) => look(btn, EventArgs.Empty);
        return btn;
    }

    public static Button SmallButton(string text, RoutedEventHandler onClick)
    {
        var btn = new Button { Content = text };
        if (Application.Current?.TryFindResource("AtelierSmallBtn") is Style s) btn.Style = s;
        btn.Click += onClick;
        return btn;
    }

    public static Button SmallButton(string text, Func<object, RoutedEventArgs, Task> onClickAsync)
        => SmallButton(text, WrapAsyncClick(text, onClickAsync));

    private static RoutedEventHandler WrapAsyncClick(string buttonLabel, Func<object, RoutedEventArgs, Task> onClickAsync)
        => (sender, e) => AsyncSafe.FireAndForget(
            () => onClickAsync(sender, e),
            "Dialog",
            $"Button '{buttonLabel}'",
            ex =>
            {
                if (MotionEffects.SuppressForAudit) return;
                if (sender is DependencyObject d)
                {
                    d.Dispatcher.BeginInvoke(() =>
                    {
                        Window? win = Window.GetWindow(d);
                        if (win is not null && win.IsLoaded)
                            MessageBox.Show(win, $"{buttonLabel} failed: {ex.Plain()}", win.Title, MessageBoxButton.OK, MessageBoxImage.Error);
                    });
                }
            });

    /// <summary>Warm Swiss Atelier body-grid shell adapter (38px Atelier header + full-bleed padded workspace).</summary>
    public static Grid CreateShell(FluentWindow win, string title, double width, double height, bool resizable = true, string? subtitleChip = null, string? iconKey = null)
    {
        var shell = CreateStudioShell(win, title, width, height, resizable: resizable,
            minWidth: Math.Min(width * 0.78, 860), minHeight: Math.Min(height * 0.78, 520),
            subtitleChip: subtitleChip, iconKey: iconKey);
        shell.FooterBar.Visibility = Visibility.Collapsed;
        if (shell.FooterBar.Parent is Grid rootGrid && rootGrid.RowDefinitions.Count >= 3)
            (rootGrid.RowDefinitions[2].MinHeight, rootGrid.RowDefinitions[2].Height) = (0, new GridLength(0));

        var body = new Grid { Margin = new Thickness(14, 12, 14, 12) };
        shell.Workspace.Children.Add(body);
        return body;
    }

    public static TextBlock SectionLabel(string text, double topMargin = 8, double bottomMargin = 4)
        => Eyebrow(text, topMargin, bottomMargin);

    public static Border SectionCard(UIElement child, Thickness? padding = null, Thickness? margin = null)
    {
        var bd = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = padding ?? new Thickness(10, 8, 10, 8),
            Margin = margin ?? new Thickness(0, 0, 0, 8),
            SnapsToDevicePixels = false,
            Child = child
        };
        bd.SetResourceReference(Border.BackgroundProperty, "KoraKagazSurfaceBrush");
        bd.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        return bd;
    }

    public static Border SectionCard(string title, string? subtitle, UIElement child, UIElement? headerRight = null, Thickness? margin = null)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var hdrDock = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
        if (headerRight is not null)
        {
            DockPanel.SetDock(headerRight, Dock.Right);
            hdrDock.Children.Add(headerRight);
        }
        var hdrStack = new StackPanel();
        var titleTb = new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        titleTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInkBrush");
        hdrStack.Children.Add(titleTb);
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var subTb = new TextBlock { Text = subtitle, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) };
            subTb.SetResourceReference(TextBlock.ForegroundProperty, "KoraKagazInk2Brush");
            hdrStack.Children.Add(subTb);
        }
        hdrDock.Children.Add(hdrStack);

        Grid.SetRow(hdrDock, 0);
        Grid.SetRow(child, 1);
        grid.Children.Add(hdrDock);
        grid.Children.Add(child);

        return SectionCard(grid, padding: new Thickness(11, 9, 11, 9), margin: margin);
    }

    public static Border CreateActionBar(UIElement[]? leftItems, UIElement[] rightItems)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (leftItems is { Length: > 0 })
        {
            var lp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            for (int i = 0; i < leftItems.Length; i++)
            {
                if (leftItems[i] is FrameworkElement fe && i > 0 && fe.Margin == new Thickness(0))
                    fe.Margin = new Thickness(8, 0, 0, 0);
                lp.Children.Add(leftItems[i]);
            }
            Grid.SetColumn(lp, 0);
            grid.Children.Add(lp);
        }

        if (rightItems.Length > 0)
        {
            var rp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            for (int i = 0; i < rightItems.Length; i++)
            {
                if (rightItems[i] is FrameworkElement fe && i > 0 && fe.Margin == new Thickness(0))
                    fe.Margin = new Thickness(8, 0, 0, 0);
                rp.Children.Add(rightItems[i]);
            }
            Grid.SetColumn(rp, 1);
            grid.Children.Add(rp);
        }

        var bar = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(2, 10, 2, 0),
            Margin = new Thickness(0, 8, 0, 0),
            Child = grid
        };
        bar.SetResourceReference(Border.BorderBrushProperty, "KoraKagazBorderBrush");
        return bar;
    }
}

/// <summary>
/// Smooth drag-and-drop row reordering + external File Explorer drop support for any ListBox.
/// </summary>
internal static class ListBoxDragReorderBehavior
{
    private const string InternalDragFormat = "KoraKagaz.ListBoxReorderIndex";

    public static void Attach<T>(
        ListBox listBox,
        ObservableCollection<T> items,
        Action? onReordered = null,
        Action<string[]>? onExternalFilesDropped = null)
    {
        listBox.AllowDrop = true;
        listBox.HorizontalContentAlignment = HorizontalAlignment.Stretch;

        Point dragStartPt = default;
        int dragSourceIdx = -1;
        ListBoxItem? lastHighlightedItem = null;

        void ClearHighlight()
        {
            if (lastHighlightedItem is not null)
            {
                lastHighlightedItem.BorderThickness = new Thickness(1);
                lastHighlightedItem.SetResourceReference(Control.BorderBrushProperty, "KoraKagazBorderBrush");
                lastHighlightedItem = null;
            }
        }

        listBox.PreviewMouseLeftButtonDown += (_, e) =>
        {
            dragStartPt = e.At(listBox);
            ListBoxItem? item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
            dragSourceIdx = item is not null ? listBox.ItemContainerGenerator.IndexFromContainer(item) : -1;
        };

        listBox.PreviewMouseLeftButtonUp += (_, _) => { dragSourceIdx = -1; ClearHighlight(); };

        listBox.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || dragSourceIdx < 0 || dragSourceIdx >= items.Count)
                return;
            Vector diff = e.At(listBox) - dragStartPt;
            if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            int src = dragSourceIdx;
            dragSourceIdx = -1;
            var data = new DataObject(InternalDragFormat, src);
            try { DragDrop.DoDragDrop(listBox, data, DragDropEffects.Move); }
            finally { ClearHighlight(); }
        };

        listBox.DragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(InternalDragFormat))
            {
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
                ListBoxItem? targetItem = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
                if (!ReferenceEquals(targetItem, lastHighlightedItem))
                {
                    ClearHighlight();
                    if (targetItem is not null)
                    {
                        lastHighlightedItem = targetItem;
                        targetItem.BorderThickness = new Thickness(1, 2.5, 1, 1);
                        targetItem.SetResourceReference(Control.BorderBrushProperty, "KoraKagazAccentBrush");
                    }
                }
            }
            else if (onExternalFilesDropped is not null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
            else
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
            }
        };

        listBox.DragLeave += (_, _) => ClearHighlight();

        listBox.Drop += (_, e) =>
        {
            ClearHighlight();
            if (e.Data.GetDataPresent(InternalDragFormat) && e.Data.GetData(InternalDragFormat) is int srcIdx)
            {
                e.Handled = true;
                if (srcIdx < 0 || srcIdx >= items.Count) return;
                ListBoxItem? targetItem = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
                int dstIdx = targetItem is not null ? listBox.ItemContainerGenerator.IndexFromContainer(targetItem) : items.Count - 1;
                if (dstIdx < 0 || dstIdx >= items.Count || dstIdx == srcIdx) return;
                items.Move(srcIdx, dstIdx);
                listBox.SelectedIndex = dstIdx;
                onReordered?.Invoke();
            }
            else if (onExternalFilesDropped is not null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Handled = true;
                if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                    onExternalFilesDropped(files);
            }
        };
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
