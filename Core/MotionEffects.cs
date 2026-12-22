using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace KoraKagaz;

/// <summary>
/// Global motion gate and minimal native WPF render-thread transitions for KoraKagaz Swiss Folio.
/// Native WPF render-thread transitions only — no UI-thread tick loops or software-rasterized caches,
/// degrading to instant snaps when ReducedMotion, OS reduced-animation, or UI audit capture is active.
/// </summary>
public static class MotionEffects
{
    public static bool ReducedMotion { get; set; }
    internal static bool SuppressForAudit { get; set; }

    public static bool Enabled => !ReducedMotion && !SuppressForAudit && SystemParameters.ClientAreaAnimation;

    private static readonly QuarticEase RibbonEase = Freeze(new QuarticEase { EasingMode = EasingMode.EaseOut });
    private static readonly CubicEase SoftEase = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });

    private static T Freeze<T>(T obj) where T : Freezable { obj.Freeze(); return obj; }

    /// <summary>Smoothly glides a crimson selection ribbon along X or Y using native WPF QuarticEase Out (interruptible).</summary>
    public static void GlideRibbon(TranslateTransform tx, DependencyProperty axisProp, double to, int durationMs = 170, bool instant = false)
    {
        if (instant || !Enabled || durationMs <= 0)
        {
            tx.BeginAnimation(axisProp, null);
            tx.SetValue(axisProp, to);
            return;
        }

        var anim = new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = RibbonEase
        };
        tx.BeginAnimation(axisProp, anim, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>Smoothly updates a progress bar width (e.g. active folder tab top-edge reading progress).</summary>
    public static void AnimateWidth(FrameworkElement? element, double toWidth, int durationMs = 170)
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
        element.BeginAnimation(FrameworkElement.WidthProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>Subtle 4px vertical fade-in for transient overlays and cards.</summary>
    public static void FadeSlideIn(FrameworkElement element, double fromY = 4.0, int durationMs = 120)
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

        TranslateTransform? tx = element.RenderTransform as TranslateTransform;
        if (tx is null && (element.RenderTransform is null || ReferenceEquals(element.RenderTransform, Transform.Identity)))
        {
            tx = new TranslateTransform(0, 0);
            element.RenderTransform = tx;
        }

        var dur = TimeSpan.FromMilliseconds(durationMs);
        var opAnim = new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = SoftEase };
        element.BeginAnimation(UIElement.OpacityProperty, opAnim, HandoffBehavior.SnapshotAndReplace);
        if (tx is not null)
        {
            var yAnim = new DoubleAnimation(fromY, 0.0, dur) { EasingFunction = SoftEase };
            tx.BeginAnimation(TranslateTransform.YProperty, yAnim, HandoffBehavior.SnapshotAndReplace);
        }
    }

    /// <summary>Restrained 3.2s ambient breathing glow on Home Hero; pauses cleanly when Home is hidden.</summary>
    public static void PulseOpacity(UIElement? element, bool active, double minOpacity = 0.36, double maxOpacity = 0.80, int durationMs = 3200)
    {
        if (element is null) return;
        if (!active || !Enabled || durationMs <= 0)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = active ? 0.52 : minOpacity;
            return;
        }

        var anim = new DoubleAnimation(minOpacity, maxOpacity, TimeSpan.FromMilliseconds(durationMs))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = SoftEase
        };
        element.BeginAnimation(UIElement.OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>Lifts and fans the miniature two-sheet warm cotton folio inside the signature KoraKagaz Open Paper pill.</summary>
    public static void AnimateOpenPaper(
        TranslateTransform? frontTx,
        RotateTransform? frontRot,
        TranslateTransform? backTx,
        RotateTransform? backRot,
        bool hover,
        bool pressed = false)
    {
        double fY = pressed ? 0.6 : hover ? -3.4 : 0.0;
        double fDeg = pressed ? 1.5 : hover ? 6.0 : 0.0;
        double bX = pressed ? -0.4 : hover ? -1.8 : 0.0;
        double bY = pressed ? 0.2 : hover ? -1.0 : 0.0;
        double bDeg = pressed ? -4.0 : hover ? -9.5 : -3.0;

        if (!Enabled)
        {
            if (frontTx is not null) { frontTx.BeginAnimation(TranslateTransform.YProperty, null); frontTx.Y = fY; }
            if (frontRot is not null) { frontRot.BeginAnimation(RotateTransform.AngleProperty, null); frontRot.Angle = fDeg; }
            if (backTx is not null)
            {
                backTx.BeginAnimation(TranslateTransform.XProperty, null); backTx.X = bX;
                backTx.BeginAnimation(TranslateTransform.YProperty, null); backTx.Y = bY;
            }
            if (backRot is not null) { backRot.BeginAnimation(RotateTransform.AngleProperty, null); backRot.Angle = bDeg; }
            return;
        }

        var dur = TimeSpan.FromMilliseconds(pressed ? 65 : hover ? 180 : 150);
        IEasingFunction ease = hover ? RibbonEase : SoftEase;
        if (frontTx is not null)
            frontTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fY, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        if (frontRot is not null)
            frontRot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(fDeg, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        if (backTx is not null)
        {
            backTx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(bX, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
            backTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(bY, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        }
        if (backRot is not null)
            backRot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(bDeg, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>Fans and lifts the two-sheet Home Hero studio folio smoothly on hover, drag-over, or press.</summary>
    public static void FanFolioSheets(
        RotateTransform? backRot,
        TranslateTransform? backTx,
        RotateTransform? frontRot,
        TranslateTransform? frontTx,
        ScaleTransform? frontScale,
        bool fanned,
        bool pressed = false,
        bool dragActive = false)
    {
        double bAng = pressed ? -9.5 : dragActive ? -18.0 : fanned ? -14.5 : -7.5;
        double bX   = pressed ? -3.0 : dragActive ? -13.0 : fanned ? -9.5  : -1.5;
        double bY   = pressed ?  1.0 : dragActive ?  -4.0 : fanned ? -2.0  :  2.0;
        double fAng = pressed ?  4.5 : dragActive ?  10.5 : fanned ?  7.5  :  3.5;
        double fX   = pressed ?  1.0 : dragActive ?   6.0 : fanned ?  4.0  :  1.0;
        double fY   = pressed ?  1.5 : dragActive ?  -8.0 : fanned ? -5.5  :  0.0;
        double fSc  = pressed ? 0.97 : dragActive ?  1.06 : fanned ? 1.04  :  1.0;

        if (!Enabled)
        {
            if (backRot is not null) { backRot.BeginAnimation(RotateTransform.AngleProperty, null); backRot.Angle = bAng; }
            if (backTx is not null)
            {
                backTx.BeginAnimation(TranslateTransform.XProperty, null); backTx.X = bX;
                backTx.BeginAnimation(TranslateTransform.YProperty, null); backTx.Y = bY;
            }
            if (frontRot is not null) { frontRot.BeginAnimation(RotateTransform.AngleProperty, null); frontRot.Angle = fAng; }
            if (frontTx is not null)
            {
                frontTx.BeginAnimation(TranslateTransform.XProperty, null); frontTx.X = fX;
                frontTx.BeginAnimation(TranslateTransform.YProperty, null); frontTx.Y = fY;
            }
            if (frontScale is not null)
            {
                frontScale.BeginAnimation(ScaleTransform.ScaleXProperty, null); frontScale.ScaleX = fSc;
                frontScale.BeginAnimation(ScaleTransform.ScaleYProperty, null); frontScale.ScaleY = fSc;
            }
            return;
        }

        var dur = TimeSpan.FromMilliseconds(pressed ? 70 : dragActive ? 180 : 210);
        IEasingFunction ease = (fanned || dragActive) ? RibbonEase : SoftEase;
        if (backRot is not null) backRot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(bAng, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        if (backTx is not null)
        {
            backTx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(bX, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
            backTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(bY, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        }
        if (frontRot is not null) frontRot.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(fAng, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        if (frontTx is not null)
        {
            frontTx.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(fX, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
            frontTx.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fY, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        }
        if (frontScale is not null)
        {
            frontScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(fSc, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
            frontScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(fSc, dur) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RotateTransform, double[]> SpinTargets = new();

    /// <summary>Crisp +90° quarter-turn spin feedback for the Rotate toolbar icon (handles rapid clicks accurately).</summary>
    public static void SpinQuarterTurn(RotateTransform? rot)
    {
        if (rot is null || !Enabled) return;
        double[] holder = SpinTargets.GetValue(rot, r => [Math.Round(r.Angle / 90.0) * 90.0]);
        double next = holder[0] + 90.0;
        holder[0] = next;
        var anim = new DoubleAnimation(next, TimeSpan.FromMilliseconds(200)) { EasingFunction = RibbonEase };
        rot.BeginAnimation(RotateTransform.AngleProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>Quiet expanding ink-ring pulse on Stamp, Image, or DSC signature commit (220ms native WPF).</summary>
    public static void PlayInkRing(Canvas? overlayCanvas, Rect dipRect, Color accentColor)
    {
        if (!Enabled || overlayCanvas is null || dipRect.Width < 4 || dipRect.Height < 4) return;

        var ringScale = new ScaleTransform(0.90, 0.90);
        var ring = new Border
        {
            Width = dipRect.Width + 8,
            Height = dipRect.Height + 8,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1.8),
            BorderBrush = new SolidColorBrush(accentColor),
            Background = new SolidColorBrush(Color.FromArgb(26, accentColor.R, accentColor.G, accentColor.B)),
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = ringScale,
            Opacity = 0.72
        };
        Canvas.SetLeft(ring, dipRect.Left - 4);
        Canvas.SetTop(ring, dipRect.Top - 4);
        overlayCanvas.Children.Add(ring);

        var dur = TimeSpan.FromMilliseconds(220);
        var scAnim = new DoubleAnimation(0.90, 1.24, dur) { EasingFunction = SoftEase };
        var opAnim = new DoubleAnimation(0.72, 0.0, dur) { EasingFunction = SoftEase };
        opAnim.Completed += (_, _) => overlayCanvas.Children.Remove(ring);
        ringScale.BeginAnimation(ScaleTransform.ScaleXProperty, scAnim);
        ringScale.BeginAnimation(ScaleTransform.ScaleYProperty, scAnim);
        ring.BeginAnimation(UIElement.OpacityProperty, opAnim);
    }

    /// <summary>Crisp crimson scan-hairline sweeping across staged redaction boxes during permanent burn-in (220ms native WPF).</summary>
    public static void PlayBurnHairline(Canvas? overlayCanvas, IReadOnlyList<Rect> dipRects)
    {
        if (!Enabled || overlayCanvas is null || dipRects.Count == 0) return;

        foreach (Rect r in dipRects)
        {
            if (r.Width < 2 || r.Height < 2) continue;
            var host = new Canvas
            {
                Width = r.Width,
                Height = r.Height,
                ClipToBounds = true,
                IsHitTestVisible = false,
                Background = new SolidColorBrush(Color.FromArgb(44, 220, 38, 56))
            };
            Canvas.SetLeft(host, r.Left);
            Canvas.SetTop(host, r.Top);

            double beamW = Math.Clamp(r.Width * 0.22, 10.0, 34.0);
            var beamTx = new TranslateTransform(-beamW, 0);
            var beam = new Border
            {
                Width = beamW,
                Height = r.Height,
                IsHitTestVisible = false,
                RenderTransform = beamTx,
                Background = new LinearGradientBrush(
                    new GradientStopCollection
                    {
                        new(Color.FromArgb(0, 220, 38, 56), 0.0),
                        new(Color.FromArgb(220, 220, 38, 56), 0.50),
                        new(Color.FromArgb(245, 255, 255, 255), 0.56),
                        new(Color.FromArgb(0, 220, 38, 56), 1.0)
                    },
                    new Point(0, 0.5),
                    new Point(1, 0.5))
            };
            host.Children.Add(beam);
            overlayCanvas.Children.Add(host);

            var sweep = new DoubleAnimation(-beamW, r.Width + beamW, TimeSpan.FromMilliseconds(220)) { EasingFunction = SoftEase };
            var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(220)) { BeginTime = TimeSpan.FromMilliseconds(80) };
            fade.Completed += (_, _) => overlayCanvas.Children.Remove(host);
            beamTx.BeginAnimation(TranslateTransform.XProperty, sweep);
            host.BeginAnimation(UIElement.OpacityProperty, fade);
        }
    }
}
