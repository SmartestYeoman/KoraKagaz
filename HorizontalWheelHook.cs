using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ScrollViewer = System.Windows.Controls.ScrollViewer;

namespace KoraKagaz;

/// <summary>
/// Enables native Windows Precision Touchpad & tilt-wheel horizontal scrolling (WM_MOUSEHWHEEL = 0x020E)
/// across every WPF ScrollViewer in KoraKagaz (main PDF viewer, split pane, tab bar, Pro Print Studio, Compare Diff).
/// </summary>
public static class HorizontalWheelHook
{
    private const int WmMouseHWheel = 0x020E;

    public static void Attach(Window window, Func<ScrollViewer?>? fallbackScrollerProvider = null)
    {
        HwndSource? attachedSource = null;
        HwndSourceHook? hook = null;

        void InstallHook()
        {
            if (attachedSource is not null) return;
            if (PresentationSource.FromVisual(window) is not HwndSource source) return;
            hook = (IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg != WmMouseHWheel) return IntPtr.Zero;
                short delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
                if (delta == 0) return IntPtr.Zero;

                ScrollViewer? direct = FindScrollableHorizontalTarget(Mouse.DirectlyOver as DependencyObject);
                if (direct is not null && !ReferenceEquals(Window.GetWindow(direct), window))
                    direct = null;
                ScrollViewer? sv = direct ?? fallbackScrollerProvider?.Invoke();
                if (sv is null || sv.ScrollableWidth <= 0.5) return IntPtr.Zero;

                double step = ComputeHorizontalScrollStep(delta);
                double rawNext = Math.Clamp(sv.HorizontalOffset + step, 0.0, sv.ScrollableWidth);
                double scaleX = Math.Max(1.0, VisualTreeHelper.GetDpi(sv).DpiScaleX);
                double next = Math.Clamp(Math.Round(rawNext * scaleX) / scaleX, 0.0, sv.ScrollableWidth);
                sv.ScrollToHorizontalOffset(next);
                handled = true;
                return (IntPtr)1;
            };
            attachedSource = source;
            source.AddHook(hook);
        }

        if (PresentationSource.FromVisual(window) is HwndSource)
            InstallHook();
        else
            window.SourceInitialized += (_, _) => InstallHook();

        window.Closed += (_, _) =>
        {
            if (attachedSource is not null && hook is not null)
            {
                attachedSource.RemoveHook(hook);
                attachedSource = null;
                hook = null;
            }
        };
    }

    /// <summary>Converts signed Win32 WM_MOUSEHWHEEL delta (+ = right, - = left) into smooth DIPs.</summary>
    public static double ComputeHorizontalScrollStep(int hWheelDelta)
    {
        if (hWheelDelta == 0) return 0.0;
        bool isTouchpad = Math.Abs(hWheelDelta) < 120 || (hWheelDelta % 120) != 0;
        return hWheelDelta * (isTouchpad ? 0.85 : 0.72);
    }

    private static ScrollViewer? FindScrollableHorizontalTarget(DependencyObject? start)
    {
        DependencyObject? cur = start;
        while (cur is not null)
        {
            if (cur is ScrollViewer sv && sv.ScrollableWidth > 0.5)
                return sv;
            cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur) ?? LogicalTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return null;
    }
}
