using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MacBar.Native;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;

namespace MacBar.Views;

/// <summary>
/// Ultra-lightweight, click-through Windows 11 Fluent + macOS Genie/Scale glide overlay
/// played when minimizing a window into its Dock icon or restoring it back onto the screen.
/// Self-disposes immediately after ~265ms so idle RAM & CPU remain 0.
/// </summary>
public sealed class MinimizeGenieOverlay : Window
{
    private static readonly Dictionary<string, MinimizeGenieOverlay> ActiveByMonitor = new(StringComparer.OrdinalIgnoreCase);

    private readonly System.Windows.Forms.Screen _screen;
    private IntPtr _hwnd;
    private bool _closed;

    public static void Play(
        System.Windows.Forms.Screen screen,
        Win32.RECT windowRectPhys,
        System.Drawing.Point dockIconCenterPhys,
        ImageSource? windowSnapshot,
        ImageSource? fallbackAppIcon,
        bool isMinimizing,
        Action? onDockLanding = null)
    {
        try
        {
            if (ActiveByMonitor.TryGetValue(screen.DeviceName, out var prev))
            {
                prev.ForceClose();
            }

            var overlay = new MinimizeGenieOverlay(
                screen,
                windowRectPhys,
                dockIconCenterPhys,
                windowSnapshot,
                fallbackAppIcon,
                isMinimizing,
                onDockLanding);

            ActiveByMonitor[screen.DeviceName] = overlay;
            overlay.Show();
        }
        catch { }
    }

    private MinimizeGenieOverlay(
        System.Windows.Forms.Screen screen,
        Win32.RECT windowRectPhys,
        System.Drawing.Point dockIconCenterPhys,
        ImageSource? windowSnapshot,
        ImageSource? fallbackAppIcon,
        bool isMinimizing,
        Action? onDockLanding)
    {
        _screen = screen;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = false;

        var (sx, sy) = Win32.GetScreenDpiScale(screen);
        var primary = System.Windows.Forms.Screen.PrimaryScreen ?? screen;
        var (primSx, primSy) = Win32.GetScreenDpiScale(primary);

        // Pre-place directly on target monitor so HWND spawns at target native DPI
        Left = screen.Bounds.Left / primSx;
        Top = screen.Bounds.Top / primSy;
        Width = screen.Bounds.Width / sx;
        Height = screen.Bounds.Height / sy;

        // Convert physical screen rects into local monitor DIPs
        double srcX = (windowRectPhys.Left - screen.Bounds.Left) / sx;
        double srcY = (windowRectPhys.Top - screen.Bounds.Top) / sy;
        double srcW = Math.Clamp((windowRectPhys.Right - windowRectPhys.Left) / sx, 160, Width);
        double srcH = Math.Clamp((windowRectPhys.Bottom - windowRectPhys.Top) / sy, 110, Height);

        double srcCenterX = srcX + srcW / 2.0;
        double srcCenterY = srcY + srcH / 2.0;

        double dockX = Math.Clamp((dockIconCenterPhys.X - screen.Bounds.Left) / sx, 24, Width - 24);
        double dockY = Math.Clamp((dockIconCenterPhys.Y - screen.Bounds.Top) / sy, 24, Height - 12);

        // Build sleek Windows 11 Fluent glowing glass frame carrying the real window snapshot
        var contentGrid = new Grid();
        if (windowSnapshot is not null)
        {
            var img = new System.Windows.Controls.Image
            {
                Source = windowSnapshot,
                Stretch = Stretch.Fill
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);
            contentGrid.Children.Add(img);

            // Subtle Fluent top glass sheen
            contentGrid.Children.Add(new Border
            {
                Background = new LinearGradientBrush(
                    WpfColor.FromArgb(0x22, 0x8E, 0xDC, 0xFF),
                    WpfColor.FromArgb(0x06, 0x00, 0x78, 0xD4),
                    90)
            });
        }
        else
        {
            // Fallback sleek smoked-glass Fluent card with crisp app icon
            var fallbackBg = new Border
            {
                Background = new LinearGradientBrush(
                    WpfColor.FromArgb(0xDC, 0x1E, 0x24, 0x32),
                    WpfColor.FromArgb(0xDC, 0x12, 0x16, 0x20),
                    90)
            };
            if (fallbackAppIcon is not null)
            {
                var ico = new System.Windows.Controls.Image
                {
                    Source = fallbackAppIcon,
                    Width = 56,
                    Height = 56,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(ico, BitmapScalingMode.HighQuality);
                fallbackBg.Child = ico;
            }
            contentGrid.Children.Add(fallbackBg);
        }

        // Clip rounded corners cleanly
        var card = new Border
        {
            Width = srcW,
            Height = srcH,
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1.6),
            BorderBrush = new LinearGradientBrush(
                WpfColor.FromArgb(0xCC, 0x76, 0xD7, 0xFF),
                WpfColor.FromArgb(0x88, 0x00, 0x78, 0xD4),
                90),
            ClipToBounds = true,
            Child = contentGrid,
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5)
        };

        var scaleTf = new ScaleTransform(1, 1);
        var skewTf = new SkewTransform(0, 0);
        var translateTf = new TranslateTransform(0, 0);
        var group = new TransformGroup();
        group.Children.Add(scaleTf);
        group.Children.Add(skewTf);
        group.Children.Add(translateTf);
        card.RenderTransform = group;

        var canvas = new Canvas
        {
            Width = Width,
            Height = Height,
            ClipToBounds = true,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(card, srcX);
        Canvas.SetTop(card, srcY);
        canvas.Children.Add(card);
        Content = canvas;

        double dx = dockX - srcCenterX;
        double dy = dockY - srcCenterY;
        // Subtle macOS-style funnel lean proportional to horizontal travel direction toward the Dock icon
        double targetSkewX = Math.Clamp(-dx / Math.Max(320.0, Width) * 14.0, -9.0, 9.0);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeClickThroughOverlay(_hwnd);
            Win32.SetWindowPos(
                _hwnd,
                Win32.HWND_TOPMOST,
                _screen.Bounds.Left,
                _screen.Bounds.Top,
                _screen.Bounds.Width,
                _screen.Bounds.Height,
                Win32.SWP_NOACTIVATE);
        };

        Loaded += (_, _) =>
        {
            if (isMinimizing)
                RunMinimizeAnimation(card, scaleTf, skewTf, translateTf, dx, dy, targetSkewX, onDockLanding);
            else
                RunRestoreAnimation(card, scaleTf, skewTf, translateTf, dx, dy, targetSkewX);
        };
    }

    private void RunMinimizeAnimation(
        Border card,
        ScaleTransform scaleTf,
        SkewTransform skewTf,
        TranslateTransform translateTf,
        double dx,
        double dy,
        double targetSkewX,
        Action? onDockLanding)
    {
        var dur = TimeSpan.FromMilliseconds(265);
        var glideEase = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var widthFunnelEase = new PowerEase { Power = 2.6, EasingMode = EasingMode.EaseIn };
        var heightFunnelEase = new PowerEase { Power = 1.9, EasingMode = EasingMode.EaseIn };

        translateTf.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, dx, dur) { EasingFunction = glideEase });
        translateTf.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, dy, dur) { EasingFunction = glideEase });

        // Width tapers slightly earlier than height -> authentic Genie funnel silhouette into the Dock icon!
        scaleTf.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.07, dur) { EasingFunction = widthFunnelEase });
        scaleTf.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.08, dur) { EasingFunction = heightFunnelEase });

        var skewAnim = new DoubleAnimationUsingKeyFrames();
        skewAnim.KeyFrames.Add(new EasingDoubleKeyFrame(targetSkewX, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        skewAnim.KeyFrames.Add(new EasingDoubleKeyFrame(targetSkewX * 0.35, KeyTime.FromTimeSpan(dur), new CubicEase { EasingMode = EasingMode.EaseIn }));
        skewTf.BeginAnimation(SkewTransform.AngleXProperty, skewAnim);

        var opAnim = new DoubleAnimationUsingKeyFrames();
        opAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.96, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0))));
        opAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.90, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(185))));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(dur), new CubicEase { EasingMode = EasingMode.EaseIn }));
        opAnim.Completed += (_, _) => ForceClose();
        card.BeginAnimation(OpacityProperty, opAnim);

        // Trigger soft Dock icon "catch" dip right as the window arrives inside the Dock icon!
        if (onDockLanding is not null)
        {
            var catchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(195) };
            catchTimer.Tick += (_, _) =>
            {
                catchTimer.Stop();
                try { onDockLanding(); } catch { }
            };
            catchTimer.Start();
        }
    }

    private void RunRestoreAnimation(
        Border card,
        ScaleTransform scaleTf,
        SkewTransform skewTf,
        TranslateTransform translateTf,
        double dx,
        double dy,
        double targetSkewX)
    {
        var dur = TimeSpan.FromMilliseconds(225);
        var popEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        translateTf.X = dx;
        translateTf.Y = dy;
        scaleTf.ScaleX = 0.09;
        scaleTf.ScaleY = 0.11;
        skewTf.AngleX = targetSkewX;

        translateTf.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, 0, dur) { EasingFunction = popEase });
        translateTf.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dy, 0, dur) { EasingFunction = popEase });
        scaleTf.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.09, 1.0, dur) { EasingFunction = popEase });
        scaleTf.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.11, 1.0, dur) { EasingFunction = popEase });
        skewTf.BeginAnimation(SkewTransform.AngleXProperty, new DoubleAnimation(targetSkewX, 0, dur) { EasingFunction = popEase });

        var opAnim = new DoubleAnimationUsingKeyFrames();
        opAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.84, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0))));
        opAnim.KeyFrames.Add(new LinearDoubleKeyFrame(0.70, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130))));
        opAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(dur), new CubicEase { EasingMode = EasingMode.EaseOut }));
        opAnim.Completed += (_, _) => ForceClose();
        card.BeginAnimation(OpacityProperty, opAnim);
    }

    private void ForceClose()
    {
        if (_closed) return;
        _closed = true;
        if (ActiveByMonitor.TryGetValue(_screen.DeviceName, out var cur) && ReferenceEquals(cur, this))
            ActiveByMonitor.Remove(_screen.DeviceName);
        try { Opacity = 0; Hide(); Close(); } catch { }
    }
}
