using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace KoraKagaz;

/// <summary>
/// Short transitions (about a tenth of a second) that move only position and opacity.
/// </summary>
public static class MotionEffects
{
    public static bool ReducedMotion { get; set; }
    internal static bool SuppressForAudit { get; set; }

    public static bool Enabled => !ReducedMotion && !SuppressForAudit && SystemParameters.ClientAreaAnimation;

    private static readonly CubicEase EaseOut = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly SineEase SmoothSine = Freeze(new SineEase { EasingMode = EasingMode.EaseInOut });
    private static readonly QuarticEase RibbonEase = Freeze(new QuarticEase { EasingMode = EasingMode.EaseOut });


    // Palette constants for crisp studio paper vector stages (warm cotton paper + velvety WCAG-safe ink)
    private static readonly Color Vermilion = Color.FromRgb(0xB8, 0x22, 0x32);

    private static T Freeze<T>(T obj) where T : Freezable { obj.Freeze(); return obj; }


    /// <summary>Snappy, silky 60fps loop (default ~1.15s half-cycle — ~2x livelier than old 2.4s loops).</summary>
    private static DoubleAnimation SmoothLoop(double from, double to, double seconds, double beginSec = 0, bool autoReverse = true)
    {
        var a = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            BeginTime = TimeSpan.FromSeconds(beginSec),
            AutoReverse = autoReverse,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = SmoothSine
        };
        Timeline.SetDesiredFrameRate(a, 60);
        return a;
    }

    public static void GlideRibbon(TranslateTransform tx, DependencyProperty axisProp, double to, int durationMs = 95, bool instant = false)
    {
        if (instant || !Enabled || durationMs <= 0)
        {
            tx.BeginAnimation(axisProp, null);
            tx.SetValue(axisProp, to);
            return;
        }
        var anim = new DoubleAnimation { To = to, Duration = TimeSpan.FromMilliseconds(durationMs), EasingFunction = RibbonEase };
        Timeline.SetDesiredFrameRate(anim, 60);
        tx.BeginAnimation(axisProp, anim, HandoffBehavior.SnapshotAndReplace);
    }

    public static void AnimateScaleX(ScaleTransform sx, double toScale, int durationMs = 140)
    {
        double clamped = Math.Clamp(toScale, 0.0, 1.0);
        if (!Enabled || durationMs <= 0)
        {
            sx.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            sx.ScaleX = clamped;
            return;
        }
        var anim = new DoubleAnimation { To = clamped, Duration = TimeSpan.FromMilliseconds(durationMs), EasingFunction = RibbonEase };
        Timeline.SetDesiredFrameRate(anim, 60);
        sx.BeginAnimation(ScaleTransform.ScaleXProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    public static void AnimateWidth(FrameworkElement? element, double toWidth, int durationMs = 95)
    {
        if (element is null) return;
        double clamped = Math.Max(0.0, toWidth);
        if (!Enabled || durationMs <= 0 || double.IsNaN(element.Width))
        {
            element.BeginAnimation(FrameworkElement.WidthProperty, null);
            element.Width = clamped;
            return;
        }
        var anim = new DoubleAnimation(clamped, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = RibbonEase };
        Timeline.SetDesiredFrameRate(anim, 60);
        element.BeginAnimation(FrameworkElement.WidthProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    public static void FadeSlideIn(FrameworkElement element, double fromY = 6.0, int durationMs = 100, int delayMs = 0)
    {
        if (!Enabled || durationMs <= 0)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1.0;
            if (element.RenderTransform is TranslateTransform existingTx)
            {
                existingTx.BeginAnimation(TranslateTransform.YProperty, null);
                existingTx.Y = 0.0;
            }
            return;
        }

        TranslateTransform tx = EnsureTranslateTransform(element);
        element.Opacity = 0.0;
        tx.Y = fromY;

        TimeSpan begin = TimeSpan.FromMilliseconds(delayMs);
        TimeSpan dur = TimeSpan.FromMilliseconds(durationMs);
        var op = new DoubleAnimation(0.0, 1.0, dur) { BeginTime = begin, EasingFunction = EaseOut };
        var mv = new DoubleAnimation(fromY, 0.0, dur) { BeginTime = begin, EasingFunction = EaseOut };
        Timeline.SetDesiredFrameRate(op, 60);
        Timeline.SetDesiredFrameRate(mv, 60);
        element.BeginAnimation(UIElement.OpacityProperty, op, HandoffBehavior.SnapshotAndReplace);
        tx.BeginAnimation(TranslateTransform.YProperty, mv, HandoffBehavior.SnapshotAndReplace);
    }

    public static void PopInFromRight(FrameworkElement element, double fromX = 8.0, int durationMs = 105)
    {
        if (!Enabled || durationMs <= 0)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1.0;
            element.RenderTransform = Transform.Identity;
            return;
        }

        var tx = new TranslateTransform(fromX, 0);
        var sc = new ScaleTransform(0.988, 0.988);
        var tg = new TransformGroup();
        tg.Children.Add(sc);
        tg.Children.Add(tx);
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = tg;
        element.Opacity = 0.0;

        TimeSpan dur = TimeSpan.FromMilliseconds(durationMs);
        var op = new DoubleAnimation(0, 1, dur) { EasingFunction = EaseOut };
        var mx = new DoubleAnimation(fromX, 0, dur) { EasingFunction = EaseOut };
        var sx = new DoubleAnimation(0.988, 1.0, dur) { EasingFunction = EaseOut };
        var sy = new DoubleAnimation(0.988, 1.0, dur) { EasingFunction = EaseOut };
        Timeline.SetDesiredFrameRate(op, 60);
        Timeline.SetDesiredFrameRate(mx, 60);
        Timeline.SetDesiredFrameRate(sx, 60);
        Timeline.SetDesiredFrameRate(sy, 60);
        element.BeginAnimation(UIElement.OpacityProperty, op);
        tx.BeginAnimation(TranslateTransform.XProperty, mx);
        sc.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
        sc.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
    }

    public static void PopDownPill(FrameworkElement element, int durationMs = 105)
        => FadeSlideIn(element, fromY: -6.0, durationMs: durationMs);

    public static void PopUpDock(FrameworkElement element, int durationMs = 105)
        => FadeSlideIn(element, fromY: 10.0, durationMs: durationMs);

    public static void AnimateStripHeight(FrameworkElement strip, bool visible, double expandedHeight = 34.0)
    {
        if (!Enabled)
        {
            strip.BeginAnimation(FrameworkElement.HeightProperty, null);
            strip.BeginAnimation(UIElement.OpacityProperty, null);
            strip.Height = visible ? expandedHeight : 0;
            strip.Opacity = visible ? 1 : 0;
            strip.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        TimeSpan dur = TimeSpan.FromMilliseconds(110);
        if (visible)
        {
            strip.Visibility = Visibility.Visible;
            strip.Height = 0;
            strip.Opacity = 0;
            var h = new DoubleAnimation(0, expandedHeight, dur) { EasingFunction = EaseOut };
            var o = new DoubleAnimation(0, 1, dur) { EasingFunction = EaseOut };
            Timeline.SetDesiredFrameRate(h, 60); Timeline.SetDesiredFrameRate(o, 60);
            strip.BeginAnimation(FrameworkElement.HeightProperty, h);
            strip.BeginAnimation(UIElement.OpacityProperty, o);
        }
        else
        {
            var hAnim = new DoubleAnimation(strip.ActualHeight > 0 ? strip.ActualHeight : expandedHeight, 0, dur) { EasingFunction = EaseOut };
            var oAnim = new DoubleAnimation(strip.Opacity, 0, dur) { EasingFunction = EaseOut };
            Timeline.SetDesiredFrameRate(hAnim, 60); Timeline.SetDesiredFrameRate(oAnim, 60);
            hAnim.Completed += (_, _) => strip.Visibility = Visibility.Collapsed;
            strip.BeginAnimation(FrameworkElement.HeightProperty, hAnim);
            strip.BeginAnimation(UIElement.OpacityProperty, oAnim);
        }
    }

    public static void AnimateRotate(RotateTransform rot, double toAngle, int durationMs = 120)
    {
        if (!Enabled)
        {
            rot.BeginAnimation(RotateTransform.AngleProperty, null);
            rot.Angle = toAngle;
            return;
        }
        var a = new DoubleAnimation(toAngle, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = EaseOut };
        Timeline.SetDesiredFrameRate(a, 60);
        rot.BeginAnimation(RotateTransform.AngleProperty, a, HandoffBehavior.SnapshotAndReplace);
    }

    public static void PulseOpacity(UIElement? element, bool active)
    {
        if (element is null) return;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = active ? 1.0 : 0.0;
    }

    public static void PlayBurnHairline(Canvas? host, IReadOnlyList<Rect> rects)
    {
        if (host is null || !Enabled || rects.Count == 0) return;
        foreach (Rect r in rects.Take(16))
        {
            var flash = new Rectangle
            {
                Width = Math.Max(4, r.Width),
                Height = Math.Max(4, r.Height),
                Fill = new SolidColorBrush(Color.FromArgb(0x55, 0xB8, 0x23, 0x30)),
                Stroke = new SolidColorBrush(Vermilion),
                StrokeThickness = 1.5,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(flash, r.Left);
            Canvas.SetTop(flash, r.Top);
            host.Children.Add(flash);
            var op = new DoubleAnimation(0.95, 0.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = EaseOut };
            op.Completed += (_, _) => host.Children.Remove(flash);
            flash.BeginAnimation(UIElement.OpacityProperty, op);
        }
    }

    public static void PlayInkRing(Canvas? host, Rect targetRect, Color accentColor)
    {
        if (host is null || !Enabled) return;
        double cx = targetRect.Left + targetRect.Width * 0.5;
        double cy = targetRect.Top + targetRect.Height * 0.5;
        double r0 = Math.Clamp(Math.Min(targetRect.Width, targetRect.Height) * 0.35, 10, 32);

        var ring = new Ellipse
        {
            Width = r0 * 2,
            Height = r0 * 2,
            Stroke = new SolidColorBrush(accentColor),
            StrokeThickness = 2.0,
            Fill = Brushes.Transparent,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(0.75, 0.75)
        };
        Canvas.SetLeft(ring, cx - r0);
        Canvas.SetTop(ring, cy - r0);
        host.Children.Add(ring);

        TimeSpan dur = TimeSpan.FromMilliseconds(240);
        var sc = (ScaleTransform)ring.RenderTransform;
        sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.75, 1.75, dur) { EasingFunction = EaseOut });
        sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.75, 1.75, dur) { EasingFunction = EaseOut });
        var op = new DoubleAnimation(0.85, 0.0, dur) { EasingFunction = EaseOut };
        op.Completed += (_, _) => host.Children.Remove(ring);
        ring.BeginAnimation(UIElement.OpacityProperty, op);
    }

    private static TranslateTransform EnsureTranslateTransform(FrameworkElement element)
    {
        if (element.RenderTransform is TranslateTransform existing)
            return existing;
        var tx = new TranslateTransform(0, 0);
        element.RenderTransform = tx;
        return tx;
    }
}
