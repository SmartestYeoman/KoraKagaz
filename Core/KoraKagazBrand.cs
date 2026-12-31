using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace KoraKagaz;

/// <summary>
/// KoraKagaz Brand Identity — Fixed-color "Folded Folio + Layered K" 36x36 vector mark
/// and Signature "Open Paper" folio-in-tray emblem (identical rich paper & Crimson Lacquer palette
/// across BOTH Dark and Light themes) with smooth GPU hover and intro animations.
/// </summary>
public static class KoraKagazBrand
{
    // Theme-invariant signature brand & stationery brushes (never wash out in Dark or Light mode)
    private static readonly SolidColorBrush BrandPaperFront    = FreezeBrush(0xFF, 0xFA, 0xF7, 0xF0); // Warm Cotton Ivory
    private static readonly SolidColorBrush BrandPaperBack     = FreezeBrush(0xFF, 0xDF, 0xD9, 0xCE); // Layered Parchment Shadow
    private static readonly SolidColorBrush BrandPaperBackRim  = FreezeBrush(0xFF, 0xA8, 0x9F, 0x92); // Crisp Parchment Edge
    private static readonly SolidColorBrush BrandInkStroke     = FreezeBrush(0xFF, 0x22, 0x1F, 0x1D); // Deep Archival Ink
    private static readonly SolidColorBrush BrandCrimson       = FreezeBrush(0xFF, 0xDC, 0x26, 0x38); // Signature Crimson Lacquer
    private static readonly SolidColorBrush BrandCrimsonSoft   = FreezeBrush(0x45, 0xDC, 0x26, 0x38); // Soft Crimson Wash
    private static readonly SolidColorBrush BrandKBackStroke   = FreezeBrush(0xFF, 0xCB, 0xC3, 0xB6); // Layered K Structural Depth
    private static readonly SolidColorBrush BrandTrayFill      = FreezeBrush(0xFF, 0xF4, 0xEE, 0xE2); // Folio Pocket Tray

    private static SolidColorBrush FreezeBrush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    public static FrameworkElement CreateLogoMark(double size = 24, bool animated = false, FrameworkElement? hoverTrigger = null)
    {
        var canvas = new Canvas
        {
            Width = 36,
            Height = 36,
            ClipToBounds = false
        };

        // 1. Back offset folio card (lifts & fans gently on hover)
        var backRot = new RotateTransform(0, 19, 28);
        var backTx = new TranslateTransform(0, 0);
        var backGroup = new TransformGroup();
        backGroup.Children.Add(backRot);
        backGroup.Children.Add(backTx);

        var backRect = new Rectangle
        {
            Width = 24,
            Height = 27,
            RadiusX = 4,
            RadiusY = 4,
            Fill = BrandPaperBack,
            Stroke = BrandPaperBackRim,
            StrokeThickness = 1.1,
            RenderTransform = backGroup
        };
        Canvas.SetLeft(backRect, 7);
        Canvas.SetTop(backRect, 6);

        // Front sheet group (lifts slightly & scales on hover)
        var frontScale = new ScaleTransform(1, 1, 18, 18);
        var frontRot = new RotateTransform(0, 18, 28);
        var frontTx = new TranslateTransform(0, 0);
        var frontGroup = new TransformGroup();
        frontGroup.Children.Add(frontScale);
        frontGroup.Children.Add(frontRot);
        frontGroup.Children.Add(frontTx);

        var frontLayer = new Canvas
        {
            Width = 36,
            Height = 36,
            ClipToBounds = false,
            RenderTransform = frontGroup
        };

        // 2. Front architectural folio sheet (fixed warm cotton ivory + archival ink stroke)
        var folioOutline = new Path
        {
            Data = Geometry.Parse("M5,6.5 C5,4.57 6.57,3 8.5,3 H22 L30,11 V29.5 C30,31.43 28.43,33 26.5,33 H8.5 C6.57,33 5,31.43 5,29.5 V6.5 Z"),
            Fill = BrandPaperFront,
            Stroke = BrandInkStroke,
            StrokeThickness = 1.9,
            StrokeLineJoin = PenLineJoin.Round
        };

        // 3. Signature Crimson Lacquer folded dog-ear corner
        var folioFold = new Path
        {
            Data = Geometry.Parse("M22,3 V9.5 C22,10.33 22.67,11 23.5,11 H30 L22,3 Z"),
            Fill = BrandCrimson
        };

        // 4. Layered K — structural shadow back-stroke
        var kBack = new Path
        {
            Data = Geometry.Parse("M13,13 V25.5 M23,13.5 L15.8,19.5 L23.5,25.5"),
            Stroke = BrandKBackStroke,
            StrokeThickness = 3.2,
            StrokeStartLineCap = PenLineCap.Square,
            StrokeEndLineCap = PenLineCap.Square,
            StrokeLineJoin = PenLineJoin.Miter,
            Fill = Brushes.Transparent
        };

        // 5. Layered K — Signature Crimson Lacquer front-stroke
        var kFront = new Path
        {
            Data = Geometry.Parse("M11.5,12 V25 M21.5,12.5 L14,18.8 L22,25"),
            Stroke = BrandCrimson,
            StrokeThickness = 2.6,
            StrokeStartLineCap = PenLineCap.Square,
            StrokeEndLineCap = PenLineCap.Square,
            StrokeLineJoin = PenLineJoin.Miter,
            Fill = Brushes.Transparent
        };

        frontLayer.Children.Add(folioOutline);
        frontLayer.Children.Add(folioFold);
        frontLayer.Children.Add(kBack);
        frontLayer.Children.Add(kFront);

        canvas.Children.Add(backRect);
        canvas.Children.Add(frontLayer);

        var viewbox = new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = false,
            Child = canvas
        };
        RenderOptions.SetEdgeMode(canvas, EdgeMode.Unspecified);
        RenderOptions.SetBitmapScalingMode(viewbox, BitmapScalingMode.HighQuality);

        // Smooth GPU hover folio-fan micro-animation (on trigger button or self)
        FrameworkElement trigger = hoverTrigger ?? viewbox;
        void AnimateHover(bool hovered)
        {
            if (!MotionEffects.Enabled)
            {
                backRot.Angle = hovered ? 6.5 : 0.0;
                backTx.X = hovered ? 1.8 : 0.0;
                backTx.Y = hovered ? -0.6 : 0.0;
                frontRot.Angle = hovered ? -3.2 : 0.0;
                frontTx.Y = hovered ? -1.4 : 0.0;
                frontScale.ScaleX = hovered ? 1.05 : 1.0;
                frontScale.ScaleY = hovered ? 1.05 : 1.0;
                return;
            }
            var dur = TimeSpan.FromMilliseconds(hovered ? 185 : 155);
            var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
            void Anim(Animatable target, DependencyProperty prop, double to)
            {
                var a = new DoubleAnimation(to, dur) { EasingFunction = ease };
                Timeline.SetDesiredFrameRate(a, 60);
                target.BeginAnimation(prop, a, HandoffBehavior.SnapshotAndReplace);
            }
            Anim(backRot, RotateTransform.AngleProperty, hovered ? 7.0 : 0.0);
            Anim(backTx, TranslateTransform.XProperty, hovered ? 1.8 : 0.0);
            Anim(backTx, TranslateTransform.YProperty, hovered ? -0.5 : 0.0);
            Anim(frontRot, RotateTransform.AngleProperty, hovered ? -3.5 : 0.0);
            Anim(frontTx, TranslateTransform.YProperty, hovered ? -1.5 : 0.0);
            Anim(frontScale, ScaleTransform.ScaleXProperty, hovered ? 1.055 : 1.0);
            Anim(frontScale, ScaleTransform.ScaleYProperty, hovered ? 1.055 : 1.0);
        }

        trigger.MouseEnter += (_, _) => AnimateHover(true);
        trigger.MouseLeave += (_, _) => AnimateHover(false);

        if (animated && MotionEffects.Enabled)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            folioOutline.StrokeDashArray = new DoubleCollection([140]);
            folioOutline.StrokeDashOffset = 140;

            var foldScale = new ScaleTransform(0.4, 0.4, 22, 11);
            folioFold.RenderTransform = foldScale;
            folioFold.Opacity = 0;

            var kBackTx = new TranslateTransform(-4, 0);
            kBack.RenderTransform = kBackTx;
            kBack.Opacity = 0;

            kFront.StrokeDashArray = new DoubleCollection([70]);
            kFront.StrokeDashOffset = 70;

            viewbox.Loaded += (_, _) =>
            {
                folioOutline.BeginAnimation(Shape.StrokeDashOffsetProperty,
                    new DoubleAnimation(140, 0, TimeSpan.FromMilliseconds(650)) { EasingFunction = ease });

                folioFold.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(420)) { BeginTime = TimeSpan.FromMilliseconds(380), EasingFunction = ease });
                foldScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(0.4, 1.0, TimeSpan.FromMilliseconds(420)) { BeginTime = TimeSpan.FromMilliseconds(380), EasingFunction = ease });
                foldScale.BeginAnimation(ScaleTransform.ScaleYProperty,
                    new DoubleAnimation(0.4, 1.0, TimeSpan.FromMilliseconds(420)) { BeginTime = TimeSpan.FromMilliseconds(380), EasingFunction = ease });

                kBack.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(420)) { BeginTime = TimeSpan.FromMilliseconds(520), EasingFunction = ease });
                kBackTx.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(-4, 0, TimeSpan.FromMilliseconds(420)) { BeginTime = TimeSpan.FromMilliseconds(520), EasingFunction = ease });

                kFront.BeginAnimation(Shape.StrokeDashOffsetProperty,
                    new DoubleAnimation(70, 0, TimeSpan.FromMilliseconds(520)) { BeginTime = TimeSpan.FromMilliseconds(620), EasingFunction = ease });
            };
        }

        return viewbox;
    }

    /// <summary>
    /// Signature KoraKagaz "Open Paper" folio-in-tray icon with theme-invariant warm cotton paper
    /// and Crimson Lacquer tones plus smooth GPU hover-fan & press-settle micro-animation.
    /// </summary>
    public static FrameworkElement CreateOpenPaperGlyph(double size = 20, FrameworkElement? hoverTrigger = null)
    {
        var canvas = new Canvas
        {
            Width = 20,
            Height = 20,
            ClipToBounds = false,
            SnapsToDevicePixels = false
        };
        RenderOptions.SetEdgeMode(canvas, EdgeMode.Unspecified);

        // Back sheet
        var backRot = new RotateTransform(-4, 10, 17);
        var backTx = new TranslateTransform(0, 0);
        var backGroup = new TransformGroup();
        backGroup.Children.Add(backRot);
        backGroup.Children.Add(backTx);

        var backLayer = new Canvas { Width = 20, Height = 20, RenderTransform = backGroup };
        backLayer.Children.Add(new Path
        {
            Data = Geometry.Parse("M4.2,4.5 H13.4 V15.5 H4.2 Z"),
            Fill = BrandPaperBack,
            Stroke = BrandCrimsonSoft,
            StrokeThickness = 1.0,
            StrokeLineJoin = PenLineJoin.Round
        });

        // Front sheet
        var sheetRot = new RotateTransform(0, 10, 17);
        var sheetTx = new TranslateTransform(0, 0);
        var sheetGroup = new TransformGroup();
        sheetGroup.Children.Add(sheetRot);
        sheetGroup.Children.Add(sheetTx);

        var sheetLayer = new Canvas { Width = 20, Height = 20, RenderTransform = sheetGroup };
        sheetLayer.Children.Add(new Path
        {
            Data = Geometry.Parse("M5,2.4 H11.5 L15.6,6.5 V16 H5 Z"),
            Fill = BrandPaperFront,
            Stroke = BrandCrimson,
            StrokeThickness = 1.35,
            StrokeLineJoin = PenLineJoin.Round
        });
        sheetLayer.Children.Add(new Path
        {
            Data = Geometry.Parse("M11.5,2.4 V6.5 H15.6 Z"),
            Fill = BrandCrimson
        });
        sheetLayer.Children.Add(new Path
        {
            Data = Geometry.Parse("M7.4,9.3 H13.1"),
            Stroke = BrandInkStroke,
            StrokeThickness = 1.3,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
        sheetLayer.Children.Add(new Path
        {
            Data = Geometry.Parse("M7.4,11.9 H11.6"),
            Stroke = BrandCrimson,
            StrokeThickness = 1.3,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });

        // Front folio pocket tray (theme-invariant warm ivory + Crimson border)
        var tray = new Path
        {
            Data = Geometry.Parse("M2.4,13.4 H17.6 V17 A1.5,1.5 0 0 1 16.1,18.5 H3.9 A1.5,1.5 0 0 1 2.4,17 Z"),
            Fill = BrandTrayFill,
            Stroke = BrandCrimson,
            StrokeThickness = 1.35,
            StrokeLineJoin = PenLineJoin.Round
        };

        canvas.Children.Add(backLayer);
        canvas.Children.Add(sheetLayer);
        canvas.Children.Add(tray);

        var vb = new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = false,
            Child = canvas
        };
        RenderOptions.SetBitmapScalingMode(vb, BitmapScalingMode.HighQuality);

        FrameworkElement trigger = hoverTrigger ?? vb;
        void AnimateState(double backAngle, double backX, double sheetAngle, double sheetY, int ms)
        {
            if (!MotionEffects.Enabled)
            {
                backRot.Angle = backAngle;
                backTx.X = backX;
                sheetRot.Angle = sheetAngle;
                sheetTx.Y = sheetY;
                return;
            }
            var dur = TimeSpan.FromMilliseconds(ms);
            var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
            void Anim(Animatable target, DependencyProperty prop, double to)
            {
                var a = new DoubleAnimation(to, dur) { EasingFunction = ease };
                Timeline.SetDesiredFrameRate(a, 60);
                target.BeginAnimation(prop, a, HandoffBehavior.SnapshotAndReplace);
            }
            Anim(backRot, RotateTransform.AngleProperty, backAngle);
            Anim(backTx, TranslateTransform.XProperty, backX);
            Anim(sheetRot, RotateTransform.AngleProperty, sheetAngle);
            Anim(sheetTx, TranslateTransform.YProperty, sheetY);
        }

        trigger.MouseEnter += (_, _) => AnimateState(-11.5, -1.2, 4.0, -2.3, 185);
        trigger.MouseLeave += (_, _) => AnimateState(-4.0, 0.0, 0.0, 0.0, 155);
        trigger.PreviewMouseLeftButtonDown += (_, _) => AnimateState(-7.0, -0.5, 1.5, -0.7, 80);
        trigger.PreviewMouseLeftButtonUp += (_, _) => AnimateState(trigger.IsMouseOver ? -11.5 : -4.0, trigger.IsMouseOver ? -1.2 : 0.0, trigger.IsMouseOver ? 4.0 : 0.0, trigger.IsMouseOver ? -2.3 : 0.0, 140);

        return vb;
    }
}

/// <summary>
/// Unified 1.7px geometric vector icon factory with frozen Geometry caching (zero per-call parse overhead)
/// and unique, semantically unmistakable glyphs for every single toolbar button and studio tool.
/// </summary>
public static class AtelierIcons
{
    private static readonly ConcurrentDictionary<string, Geometry> GeometryCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> Paths = new(StringComparer.OrdinalIgnoreCase)
    {
        // Shell & Navigation (every icon visually distinct)
        ["sidebar"]    = "M4,3 H20 A1.5,1.5 0 0 1 21.5,4.5 V19.5 A1.5,1.5 0 0 1 20,21 H4 A1.5,1.5 0 0 1 2.5,19.5 V4.5 A1.5,1.5 0 0 1 4,3 Z M8.5,3 V21 M5,8 H6.5 M5,12 H6.5 M5,16 H6.5",
        ["open"]       = "M3,7 A2,2 0 0 1 5,5 H9.5 L11.5,7 H19 A2,2 0 0 1 21,9 V17.5 A2,2 0 0 1 19,19.5 H5 A2,2 0 0 1 3,17.5 Z",
        ["save"]       = "M19,21 H5 A2,2 0 0 1 3,19 V5 A2,2 0 0 1 5,3 H16 L21,8 V19 A2,2 0 0 1 19,21 Z M17,21 V13.5 H7 V21 M7,3 V8 H14.5",
        ["search"]     = "M10.5,4 A6.5,6.5 0 1 0 10.5,17 A6.5,6.5 0 1 0 10.5,4 Z M20.5,20.5 L15.5,15.5",
        ["markup"]     = "M12,20 H21 M16.5,3.5 A2.1,2.1 0 0 1 19.5,6.5 L7,19 L3,20 L4,16 Z",
        ["print"]      = "M6,9 V2.5 H18 V9 M6,17.5 H4 A2,2 0 0 1 2,15.5 V11 A2,2 0 0 1 4,9 H20 A2,2 0 0 1 22,11 V15.5 A2,2 0 0 1 20,17.5 H18 M6,14 H18 V21.5 H6 Z",
        ["spread"]     = "M2,6 C2,5 5,4 12,6.5 C19,4 22,5 22,6 V19 C22,18 19,17 12,19.5 C5,17 2,18 2,19 Z M12,6.5 V19.5",
        ["splitview"]  = "M3,5 A1.5,1.5 0 0 1 4.5,3.5 H9.5 V20.5 H4.5 A1.5,1.5 0 0 1 3,19 Z M14.5,3.5 H19.5 A1.5,1.5 0 0 1 21,5 V19 A1.5,1.5 0 0 1 19.5,20.5 H14.5 Z M12,2.5 V21.5 M10,12 H14",
        ["nightPage"]  = "M6,3 H15 L19,7 V20 A1,1 0 0 1 18,21 H6 A1,1 0 0 1 5,20 V4 A1,1 0 0 1 6,3 Z M14.5,3 V7.5 H19 M12,10 A3.5,3.5 0 1 0 12,17 A3.5,3.5 0 1 0 12,10 Z M12,10 V17",
        ["settings"]   = "M3,6 H8 M12,6 H21 M10,4 A2,2 0 1 0 10.01,4 Z M3,12 H14 M18,12 H21 M16,10 A2,2 0 1 0 16.01,10 Z M3,18 H6 M10,18 H21 M8,16 A2,2 0 1 0 8.01,16 Z",
        ["tools"]      = "M4,3.5 H9 A1,1 0 0 1 10,4.5 V9.5 A1,1 0 0 1 9,10.5 H4 A1,1 0 0 1 3,9.5 V4.5 A1,1 0 0 1 4,3.5 Z M15,3.5 H20 A1,1 0 0 1 21,4.5 V9.5 A1,1 0 0 1 20,10.5 H15 A1,1 0 0 1 14,9.5 V4.5 A1,1 0 0 1 15,3.5 Z M4,14 H9 A1,1 0 0 1 10,15 V20 A1,1 0 0 1 9,21 H4 A1,1 0 0 1 3,20 V15 A1,1 0 0 1 4,14 Z M15,14 H20 A1,1 0 0 1 21,15 V20 A1,1 0 0 1 20,21 H15 A1,1 0 0 1 14,20 V15 A1,1 0 0 1 15,14 Z",

        // Organize & Compile (6 unique icons)
        ["annexure"]   = "M6,4 H18 A1.5,1.5 0 0 1 19.5,5.5 V19.5 A1.5,1.5 0 0 1 18,21 H6 A1.5,1.5 0 0 1 4.5,19.5 V5.5 A1.5,1.5 0 0 1 6,4 Z M4.5,8 H2.5 M4.5,12 H2.5 M4.5,16 H2.5 M9,9 H16 M9,13 H16 M9,17 H13",
        ["compress"]   = "M4,14 H10 V20 M20,10 H14 V4 M14,10 L21,3 M3,21 L10,14",
        ["merge"]      = "M4,4 H12.5 V13.5 H4 Z M11.5,10.5 H20 V20 H11.5 Z M14,15.2 H17.5 M15.8,13.5 V17",
        ["split"]      = "M3.5,5 H9.5 V19 H3.5 Z M14.5,5 H20.5 V19 H14.5 Z M12,2.5 V6.5 M12,10 V14 M12,17.5 V21.5",
        ["organize"]   = "M3.5,3.5 H9.5 V11 H3.5 Z M14.5,3.5 H20.5 V8 H14.5 Z M14.5,11.5 H20.5 V20.5 H14.5 Z M3.5,14.5 H9.5 V20.5 H3.5 Z",
        ["batch"]      = "M4,7 H16 V19 H4 Z M7.5,4 H19.5 V16 M10.5,10.5 L13.5,13 L10.5,15.5",

        // Edit & Markup (6 unique icons)
        ["editText"]   = "M4,6 H15 M9.5,6 V19 M15,12.5 L19.5,17 L15,21 H11.5 V17.5 Z",
        ["eraser"]     = "M20,20 H8 L3,15 L12.5,5.5 L20.5,13.5 L15.5,18.5 Z M10.5,8.5 L16.5,14.5",
        ["highlight"]  = "M4,19 H20 M6,15 L14.5,6.5 L18.5,10.5 L10,19 L5.5,19 Z M12.5,8.5 L16.5,12.5",
        ["stamp"]      = "M4,18 H20 V21 H4 Z M6,18 V15 A2,2 0 0 1 8,13 H16 A2,2 0 0 1 18,15 V18 M10,13 V8.5 A2,2 0 1 1 14,8.5 V13",
        ["form"]       = "M4,4.5 H20 V19.5 H4 Z M7,9 H12.5 M7,14 H17 M14.8,8.5 L16.5,10.2 L19,7.5",
        ["bookmark"]   = "M6,3 H18 V21 L12,17 L6,21 Z M9.5,8 H14.5",

        // Convert & Extract (6 unique icons)
        ["table"]      = "M3.5,4.5 H20.5 V19.5 H3.5 Z M3.5,9.5 H20.5 M3.5,14.5 H20.5 M9.5,4.5 V19.5",
        ["tableReflow"] = "M3.5,4.5 H20.5 V19.5 H3.5 Z M3.5,9.5 H14.5 M3.5,14.5 H14.5 M9.5,4.5 V19.5 M16.5,15 L18.5,12 L20.5,15 M18.5,12 V17.5",
        ["quickSum"]   = "M18,5 H6 L13,12 L6,19 H18 M18,5 V7.5 M18,16.5 V19",
        ["ocr"]        = "M3.5,7 V4.5 A1,1 0 0 1 4.5,3.5 H7 M17,3.5 H19.5 A1,1 0 0 1 20.5,4.5 V7 M20.5,17 V19.5 A1,1 0 0 1 19.5,20.5 H17 M7,20.5 H4.5 A1,1 0 0 1 3.5,19.5 V17 M9,15.5 L12,8.5 L15,15.5 M10,13.2 H14",
        ["export"]     = "M14,2.5 H6 A2,2 0 0 0 4,4.5 V19.5 A2,2 0 0 0 6,21.5 H18 A2,2 0 0 0 20,19.5 V8.5 Z M14,2.5 V8.5 H20 M12,18 V12 M9,14.5 L12,11.5 L15,14.5",
        ["createPdf"]  = "M14,2.5 H6 A2,2 0 0 0 4,4.5 V19.5 A2,2 0 0 0 6,21.5 H18 A2,2 0 0 0 20,19.5 V8.5 Z M14,2.5 V8.5 H20 M12,12 V18 M9,15 H15",
        ["archive"]    = "M3.5,5.5 H20.5 V9.5 H3.5 Z M5,9.5 V19.5 H19 V9.5 M9.5,14 H14.5",

        // Security & Redaction (6 unique icons)
        ["redact"]     = "M3.5,5.5 H20.5 V18.5 H3.5 Z M6.5,9.5 H17.5 M6.5,13.5 H14.5 M6.5,11.5 H17.5",
        ["bulkRedact"] = "M4,7 H16 V19 H4 Z M7.5,4 H19.5 V16 M6.5,11 H13.5 M6.5,14.5 H11.5",
        ["dsc"]        = "M4,19 H20 M5,15.5 C7,12.5 9,12.5 10.5,15 C12,12 14,15 16,14 M15.5,4.5 L19.5,8.5 L13.5,14.5 L10.5,15 L11,12 Z",
        ["verifySig"]  = "M12,21.5 C12,21.5 19.5,17.8 19.5,12 V5.5 L12,2.5 L4.5,5.5 V12 C4.5,17.8 12,21.5 12,21.5 Z M8.8,12 L11,14.2 L15.5,9.6",
        ["lock"]       = "M6,11 H18 V20 H6 Z M8.5,11 V7.5 A3.5,3.5 0 0 1 15.5,7.5 V11 M12,14.5 V16.5",
        ["sanitize"]   = "M5,20 L11,14 M13.5,4.5 L19.5,10.5 L12.5,17.5 L6.5,11.5 Z M15,7.5 L17,9.5",

        // Page Prep & Print (4 unique icons)
        ["watermark"]  = "M5,3.5 H19 V20.5 H5 Z M7.5,15.5 L16.5,8.5 M10,16.5 L16.5,11.5",
        ["crop"]       = "M6.5,2.5 V16 A1.5,1.5 0 0 0 8,17.5 H21.5 M17.5,21.5 V8 A1.5,1.5 0 0 0 16,6.5 H2.5",
        ["pageSetup"]  = "M5,3 H19 V21 H5 Z M8,6.5 H16 M8,17.5 H16 M9,11.5 H15 M9,14 H13",

        // Compare & Inspect (4 unique icons)
        ["diff"]       = "M3.5,4.5 H11 V19.5 H3.5 Z M13,4.5 H20.5 V19.5 H13 Z M5.8,10 H8.8 M15.2,10 H18.2 M16.7,8.5 V11.5 M15.2,14.5 H18.2",
        ["reconcile"]  = "M4,7 H12 M4,12 H10 M4,17 H11 M14.5,11.5 L17,14 L21,9.5 M14.5,17 H20.5",
        ["inspector"]  = "M5,3 H14.5 L18.5,7 V12.5 M5,3 V20 H11.5 M15.5,14.5 A3,3 0 1 0 15.5,20.5 A3,3 0 1 0 15.5,14.5 Z M18,19.5 L20.5,22",
        ["auditLog"]   = "M12,4.5 A7.5,7.5 0 1 0 12,19.5 A7.5,7.5 0 1 0 12,4.5 Z M12,8.2 V12.2 L15,14",

        // Smart Workflows & Utilities (unique)
        ["ai"]         = "M12,3 L14.4,9.6 L21,12 L14.4,14.4 L12,21 L9.6,14.4 L3,12 L9.6,9.6 Z M18.5,4.5 V7.5 M17,6 H20",
        ["command"]    = "M4,6.5 L10,12 L4,17.5 M12,17.5 H20",
        ["windows"]    = "M3,5 L11,4 V11 H3 Z M13,3.8 L21,3 V11 H13 Z M3,13 H11 V20 L3,19 Z M13,13 H21 V21 L13,20.2 Z",
        ["keyboard"]   = "M3,6 H21 V18 H3 Z M6,10 H8 M10,10 H12 M14,10 H16 M18,10 H18.5 M7,14 H17",

        // Canvas & General Helpers
        ["fullscreen"] = "M3,9 V4 A1,1 0 0 1 4,3 H9 M15,3 H20 A1,1 0 0 1 21,4 V9 M21,15 V20 A1,1 0 0 1 20,21 H15 M9,21 H4 A1,1 0 0 1 3,20 V15",
        ["eye"]        = "M1.5,12 C1.5,12 5.5,4.5 12,4.5 C18.5,4.5 22.5,12 22.5,12 C22.5,12 18.5,19.5 12,19.5 C5.5,19.5 1.5,12 1.5,12 Z M12,9 A3,3 0 1 0 12.01,9 Z",
        ["plus"]       = "M12,5 V19 M5,12 H19",
        ["minus"]      = "M5,12 H19",
        ["close"]      = "M6,6 L18,18 M18,6 L6,18",
        ["chevLeft"]   = "M15,6 L9,12 L15,18",
        ["chevRight"]  = "M9,6 L15,12 L9,18",
        ["undo"]       = "M9,7 L4,12 L9,17 M4,12 H15 A5,5 0 0 1 15,20 H11",
        ["redo"]       = "M15,7 L20,12 L15,17 M20,12 H9 A5,5 0 0 0 9,20 H13",
        ["rotate"]     = "M20,4 V10 H14 M19.5,10 A7.8,7.8 0 1 0 19.2,15.5",
        ["moon"]       = "M19,14.5 A7.5,7.5 0 1 1 9.5,5 A6,6 0 0 0 19,14.5 Z",
        ["sun"]        = "M12,7.5 A4.5,4.5 0 1 0 12.01,7.5 Z M12,2 V4 M12,20 V22 M2,12 H4 M20,12 H22 M4.9,4.9 L6.3,6.3 M17.7,17.7 L19.1,19.1 M19.1,4.9 L17.7,6.3 M6.3,17.7 L4.9,19.1",
        ["home"]       = "M3,10.5 L12,3 L21,10.5 V19.5 A1.5,1.5 0 0 1 19.5,21 H4.5 A1.5,1.5 0 0 1 3,19.5 Z M9,21 V14 H15 V21",
        ["select"]     = "M5.5,3.5 L18.5,12 L12.5,13.5 L9.5,20 Z",
        ["hand"]       = "M8,13 V6.5 A1.3,1.3 0 0 1 10.6,6.5 V11 M10.6,11 V5 A1.3,1.3 0 0 1 13.2,5 V11 M13.2,11 V6 A1.3,1.3 0 0 1 15.8,6 V11.5 M15.8,11.5 V8.5 A1.3,1.3 0 0 1 18.4,8.5 V14.5 C18.4,18.2 15.8,21 12.2,21 H10.8 C8.2,21 6.4,19.4 5.2,17.2 L3.4,13.6 A1.3,1.3 0 0 1 5.6,12.2 L8,14.5",
        ["note"]       = "M4,4 H20 V15 L15,20 H4 Z M15,20 V15 H20 M8,9 H16 M8,13 H12",
        ["comments"]   = "M4,4 H20 V16 H8 L4,20 Z M8,9 H16 M8,12.5 H13",
        ["image"]      = "M5,3 H19 A2,2 0 0 1 21,5 V19 A2,2 0 0 1 19,21 H5 A2,2 0 0 1 3,19 V5 A2,2 0 0 1 5,3 Z M6,17 L10.5,12.5 L13.5,15.5 L16,13 L19,17 M9,8.5 A1.5,1.5 0 1 0 9.01,8.5 Z",
        ["photos"]     = "M8,3 H19 A2,2 0 0 1 21,5 V14 A2,2 0 0 1 19,16 H8 A2,2 0 0 1 6,14 V5 A2,2 0 0 1 8,3 Z M9,13 L12.5,9.5 L15,12 L16.5,10.5 L19,13 M3,8 V19 A2,2 0 0 0 5,21 H17",
        ["scanner"]    = "M4,13 L18.5,5 M3,13 H21 V19 H3 Z M6.5,16 H11 M17.5,16 H17.51",
        ["flatten"]    = "M12,3 L21,8 L12,13 L3,8 Z M3,12.5 L12,17.5 L21,12.5 M8,21 H16",
        ["straighten"] = "M8.5,3.5 L20,6.5 L16,20.5 L4.5,17.5 Z M3,22 H21 M10.5,8 L15.5,9.3 M9.5,11.8 L14.5,13.1",
        ["link"]       = "M10,14 A4,4 0 0 1 10,8 L13,5 A4,4 0 0 1 18.6,10.6 L17,12.2 M14,10 A4,4 0 0 1 14,16 L11,19 A4,4 0 0 1 5.4,13.4 L7,11.8",
        ["trash"]      = "M4,6.5 H20 M9,6.5 V4 H15 V6.5 M6,6.5 L7,20.5 H17 L18,6.5 M10,10.5 V16.5 M14,10.5 V16.5",
        ["star"]       = "M12,3.5 L14.6,9 L20.5,9.7 L16.1,13.7 L17.3,19.6 L12,16.6 L6.7,19.6 L7.9,13.7 L3.5,9.7 L9.4,9 Z",
        ["check"]      = "M5,13 L9.5,17.5 L19,7.5",
        ["list"]       = "M8.5,6 H21 M8.5,12 H21 M8.5,18 H21 M3.5,6 H4 M3.5,12 H4 M3.5,18 H4",
        ["pin"]        = "M12,17 V22 M8,3 H16 L15,10 L18,13 V15 H6 V13 L9,10 Z",
        ["info"]       = "M12,3 A9,9 0 1 0 12.01,3 Z M12,11 V16 M12,8 V8.1",
        ["warning"]    = "M12,3 L22,20 H2 Z M12,10 V14 M12,17 V17.2",
        ["folder"]     = "M3,7 A2,2 0 0 1 5,5 H9 L11,7 H19 A2,2 0 0 1 21,9 V18 A2,2 0 0 1 19,20 H5 A2,2 0 0 1 3,18 Z"
    };

    public static string GetPathData(string iconKey)
        => Paths.TryGetValue(iconKey, out string? data) ? data : Paths["tools"];

    public static Geometry GetFrozenGeometry(string iconKey)
    {
        return GeometryCache.GetOrAdd(iconKey, static k =>
        {
            Geometry g = Geometry.Parse(GetPathData(k));
            if (g.CanFreeze) g.Freeze();
            return g;
        });
    }

    public static Viewbox Create(string iconKey, double size = 16, string? brushResourceKey = null, double strokeThickness = 1.7)
    {
        var path = new Path
        {
            Data = GetFrozenGeometry(iconKey),
            Fill = Brushes.Transparent,
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            SnapsToDevicePixels = false
        };

        if (!string.IsNullOrEmpty(brushResourceKey))
            path.SetResourceReference(Shape.StrokeProperty, brushResourceKey);
        else
            path.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding("Foreground")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Control), 1)
            });

        var canvas = new Canvas { Width = 24, Height = 24, SnapsToDevicePixels = false };
        RenderOptions.SetEdgeMode(canvas, EdgeMode.Unspecified);
        canvas.Children.Add(path);
        var vb = new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = false,
            Child = canvas
        };
        RenderOptions.SetBitmapScalingMode(vb, BitmapScalingMode.HighQuality);
        return vb;
    }
}
