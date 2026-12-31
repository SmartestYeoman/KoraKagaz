using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace KoraKagaz;

// Reading on the full screen (F11): only the pages, Esc brings everything back as it was
public partial class MainWindow
{
    private sealed record BeforeFullScreen(WindowState State, ResizeMode Resize, bool PageList, bool Tools, bool Ai, PdfFitMode Fit, double Zoom, GridLength Title, GridLength[] Rows, GridLength Rail, (FrameworkElement Bar, Visibility Was)[] Bars);

    private BeforeFullScreen? _beforeFullScreen;

    internal bool IsFullScreen => _beforeFullScreen is not null;
    internal bool IsToolbarShown => SaveBtn.IsVisible || WinMinBtn.IsVisible;

    private void FullScreen_Click(object sender, RoutedEventArgs e) => SetFullScreen(!IsFullScreen);

    internal void SetFullScreen(bool on)
    {
        if (on == IsFullScreen) return;
        if (on)
        {
            if (_activeView.Engine is null || _showingHome || _showingOrganizeGrid) return;
            var rows = WorkspaceShell.RowDefinitions;
            _beforeFullScreen = new(WindowState, ResizeMode, _activeView.SidebarVisible, _toolsSidebarVisible, _aiSidebarVisible, _activeView.FitMode, _activeView.Zoom,
                RootShellGrid.RowDefinitions[0].Height, [rows[0].Height, rows[1].Height, rows[3].Height], LeftRailCol.Width,
                [.. new FrameworkElement[] { IntegratedTitleBar, MainTopToolbar, PowerStudioStrip, BottomStatusBar, LeftPrecisionRail }.Select(b => (b, b.Visibility))]);
            // Hidden, not only without height: otherwise the Tab key would still lead to their buttons
            foreach (var (bar, _) in _beforeFullScreen.Bars) bar.Visibility = Visibility.Collapsed;
            SetToolsSidebarVisible(false);
            SetAiSidebarVisible(false);
            _activeView.SetSidebarVisible(false, refitAfter: false);
            RootShellGrid.RowDefinitions[0].Height = rows[0].Height = rows[1].Height = rows[3].Height = new GridLength(0);
            LeftRailCol.Width = new GridLength(0);
            WindowState = WindowState.Normal;
            ResizeMode = ResizeMode.NoResize;
            CoverMonitor();
            UpdateLayout();
            _activeView.FitPage();
            _activeView.Focus();
            _activeView.ShowToast("Esc ends the full screen");
        }
        else
        {
            BeforeFullScreen was = _beforeFullScreen!;
            _beforeFullScreen = null;
            _activeView.HideToast();
            var rows = WorkspaceShell.RowDefinitions;
            RootShellGrid.RowDefinitions[0].Height = was.Title;
            (rows[0].Height, rows[1].Height, rows[3].Height) = (was.Rows[0], was.Rows[1], was.Rows[2]);
            LeftRailCol.Width = was.Rail;
            foreach (var (bar, before) in was.Bars) bar.Visibility = before;
            ResizeMode = was.Resize;
            (Left, Top, Width, Height) = (_normalPlace.Left, _normalPlace.Top, _normalPlace.Width, _normalPlace.Height);
            WindowState = was.State;
            _activeView.SetSidebarVisible(was.PageList, refitAfter: false);
            SetToolsSidebarVisible(was.Tools);
            SetAiSidebarVisible(was.Ai);
            UpdateLayout();
            if (was.Fit == PdfFitMode.FitWidth) _activeView.FitWidth();
            else if (was.Fit == PdfFitMode.FitPage) _activeView.FitPage();
            else _activeView.SetZoom(was.Zoom);
            _activeView.Focus();
        }
        SyncToolbar();
    }

    private Rect _normalPlace;

    // A window as large as the monitor lies over the taskbar, a maximized one does not
    private void CoverMonitor()
    {
        _normalPlace = new Rect(Left, Top, Width, Height);
        IntPtr window = new WindowInteropHelper(this).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(window, 2), ref info)) return;
        SetWindowPos(window, IntPtr.Zero, info.Left, info.Top, info.Right - info.Left, info.Bottom - info.Top, 0x0040);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags; }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
}
