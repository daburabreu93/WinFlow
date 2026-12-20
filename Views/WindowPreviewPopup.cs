using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using MacBar.Models;
using MacBar.Native;
using MacBar.Services;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfButton = System.Windows.Controls.Button;

namespace MacBar.Views;

/// <summary>
/// Frosted-glass Window Switcher popup anchored above a Dock icon.
/// Renders live PrintWindow(PW_RENDERFULLCONTENT) captures for visible windows,
/// cached captures for minimized windows, and a polished icon+title card if a window
/// was already minimized prior to WinFlow startup.
/// </summary>
public class WindowPreviewPopup : Window
{
    private readonly DockItem _item;
    private readonly ThemeService _themeService;
    private readonly System.Windows.Forms.Screen _screen;
    private readonly int _anchorPhysX;
    private readonly int _anchorPhysY;
    private readonly List<(IntPtr Handle, System.Windows.Controls.Image Img, FrameworkElement Placeholder)> _previewSlots = [];
    private readonly DispatcherTimer _liveRefreshTimer;
    private IntPtr _hwnd;
    private bool _isClosing;

    public string DockItemId => _item.Id;
    public bool IsPointerOverPopup { get; private set; }
    public event Action? PointerLeftPopup;

    public WindowPreviewPopup(
        DockItem item,
        ThemeService themeService,
        System.Windows.Forms.Screen screen,
        int anchorPhysX,
        int anchorPhysY)
    {
        _item = item;
        _themeService = themeService;
        _screen = screen;
        _anchorPhysX = anchorPhysX;
        _anchorPhysY = anchorPhysY;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Opacity = 0;
        MultiMonitorPopupPositioner.PrePlaceOnScreen(this, _screen, _anchorPhysX, _anchorPhysY, 460, alignCenterX: true, anchorAbove: true);
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI");

        var rootStack = new StackPanel { Margin = new Thickness(12, 10, 12, 12) };

        // Header bar: Icon + App name + window count + New Window button
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 8) };

        if (!string.IsNullOrWhiteSpace(item.ExecutablePath))
        {
            var newBtn = CreateSmallHeaderButton("+ Nueva", () =>
            {
                SafeClose();
                WindowTrackerService.LaunchApp(item.ExecutablePath, item.Arguments);
            });
            DockPanel.SetDock(newBtn, Dock.Right);
            header.Children.Add(newBtn);
        }

        var titleStack = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (item.Icon is not null)
        {
            var iconImg = new System.Windows.Controls.Image
            {
                Source = item.Icon,
                Width = 16,
                Height = 16,
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
            titleStack.Children.Add(iconImg);
        }

        var appTitle = new TextBlock
        {
            Text = $"{item.Name}  ·  {item.Windows.Count} {(item.Windows.Count == 1 ? "ventana" : "ventanas")}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        appTitle.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        titleStack.Children.Add(appTitle);
        header.Children.Add(titleStack);
        rootStack.Children.Add(header);

        // Horizontal row of window preview cards (respects target monitor width, e.g. vertical monitors)
        var cardsPanel = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        var (sx, _) = Win32.GetScreenDpiScale(_screen);
        double maxPopupWidth = Math.Max(360, _screen.Bounds.Width / sx - 56);

        foreach (var win in item.Windows.Take(8))
        {
            cardsPanel.Children.Add(BuildPreviewCard(win));
        }

        var scroll = new ScrollViewer
        {
            MaxWidth = maxPopupWidth,
            HorizontalScrollBarVisibility = item.Windows.Count > 5 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = cardsPanel
        };
        rootStack.Children.Add(scroll);

        var shell = new Border
        {
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Child = rootStack
        };
        shell.SetResourceReference(Border.BackgroundProperty, "PopupBackgroundBrush");
        shell.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        Content = shell;

        _liveRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _liveRefreshTimer.Tick += (_, _) => _ = RefreshThumbnailsAsync(forceFresh: true);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeToolWindow(_hwnd);
            Win32.DisableDwmTransitions(_hwnd);
        };

        Loaded += (_, _) =>
        {
            RepositionPhysical();
            Opacity = 1;
            _ = RefreshThumbnailsAsync(forceFresh: true);
        };
        SizeChanged += (_, _) => { if (IsLoaded && !_isClosing) RepositionPhysical(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (!_isClosing) RepositionPhysical(); });

        MouseEnter += (_, _) => IsPointerOverPopup = true;
        MouseLeave += (_, _) =>
        {
            IsPointerOverPopup = false;
            PointerLeftPopup?.Invoke();
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };

        Closed += (_, _) =>
        {
            _liveRefreshTimer.Stop();
            _previewSlots.Clear();
            Win32.TrimWorkingSet();
        };
    }

    private void RepositionPhysical()
    {
        if (_isClosing) return;
        MultiMonitorPopupPositioner.Place(this, _hwnd, _screen, _anchorPhysX, _anchorPhysY, alignCenterX: true, anchorAbove: true);
    }

    private Border BuildPreviewCard(DockWindowEntry win)
    {
        var card = new Border
        {
            Width = 224,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(win.IsActive ? 1.8 : 1),
            Margin = new Thickness(4, 0, 4, 0),
            Padding = new Thickness(7),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        card.SetResourceReference(Border.BackgroundProperty, win.IsActive ? "AccentSoftBrush" : "CardBackgroundBrush");
        card.SetResourceReference(Border.BorderBrushProperty, win.IsActive ? "AccentBrush" : "PopupBorderBrush");

        var stack = new StackPanel();

        // Card top bar: Window Title + Close (×) button
        var topBar = new DockPanel { Height = 24, Margin = new Thickness(1, 0, 0, 6) };

        var closeBtn = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(5),
            Background = WpfBrushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Cerrar esta ventana"
        };
        var closeTxt = new TextBlock
        {
            Text = "✕",
            FontSize = 10,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        closeTxt.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        closeBtn.Child = closeTxt;

        closeBtn.MouseEnter += (_, _) =>
        {
            closeBtn.SetResourceReference(Border.BackgroundProperty, "DangerBrush");
            closeTxt.Foreground = WpfBrushes.White;
        };
        closeBtn.MouseLeave += (_, _) =>
        {
            closeBtn.Background = WpfBrushes.Transparent;
            closeTxt.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        };
        closeBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            WindowTrackerService.CloseWindow(win.Handle);
            SafeClose();
        };

        DockPanel.SetDock(closeBtn, Dock.Right);
        topBar.Children.Add(closeBtn);

        var titleTb = new TextBlock
        {
            Text = win.Title,
            FontSize = 11.5,
            FontWeight = win.IsActive ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = win.Title
        };
        titleTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        topBar.Children.Add(titleTb);
        stack.Children.Add(topBar);

        // Preview frame (208 x 122 DIP)
        var previewFrame = new Border
        {
            Width = 208,
            Height = 122,
            CornerRadius = new CornerRadius(7),
            ClipToBounds = true,
            Background = new SolidColorBrush(_themeService.IsDark
                ? WpfColor.FromArgb(0x88, 0x10, 0x10, 0x15)
                : WpfColor.FromArgb(0x28, 0x00, 0x00, 0x00)),
            BorderThickness = new Thickness(1)
        };
        previewFrame.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");

        var frameGrid = new Grid();

        // Fallback visual (shown ONLY if a window was minimized before WinFlow ever saw it open)
        var placeholder = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(10)
        };
        if (_item.Icon is not null)
        {
            var bigIcon = new System.Windows.Controls.Image
            {
                Source = _item.Icon,
                Width = 38,
                Height = 38,
                Opacity = 0.9,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 6)
            };
            RenderOptions.SetBitmapScalingMode(bigIcon, BitmapScalingMode.HighQuality);
            placeholder.Children.Add(bigIcon);
        }
        var phLabel = new TextBlock
        {
            Text = win.Title,
            FontSize = 10.5,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 30,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        phLabel.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        placeholder.Children.Add(phLabel);
        frameGrid.Children.Add(placeholder);

        // Captured live/cached window screenshot Image
        var thumbImg = new System.Windows.Controls.Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = win.IsMinimized ? 0.88 : 1.0,
            Visibility = Visibility.Collapsed
        };
        RenderOptions.SetBitmapScalingMode(thumbImg, BitmapScalingMode.HighQuality);
        frameGrid.Children.Add(thumbImg);

        // Immediately bind cached thumbnail if available (zero flash!)
        var initialThumb = WindowThumbnailService.GetOrCaptureThumbnail(win.Handle, forceFresh: false);
        if (initialThumb is not null)
        {
            thumbImg.Source = initialThumb;
            thumbImg.Visibility = Visibility.Visible;
            placeholder.Visibility = Visibility.Collapsed;
        }

        // Status badge
        if (win.IsActive || win.IsMinimized)
        {
            var badge = new Border
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(5),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                IsHitTestVisible = false
            };
            badge.SetResourceReference(Border.BackgroundProperty, win.IsActive ? "AccentBrush" : "TooltipBackgroundBrush");
            badge.Child = new TextBlock
            {
                Text = win.IsActive ? "Activa" : "Minimizada",
                FontSize = 9.5,
                FontWeight = FontWeights.Medium,
                Foreground = WpfBrushes.White
            };
            frameGrid.Children.Add(badge);
        }

        previewFrame.Child = frameGrid;
        stack.Children.Add(previewFrame);
        card.Child = stack;

        _previewSlots.Add((win.Handle, thumbImg, placeholder));

        card.MouseEnter += (_, _) =>
        {
            card.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            if (!win.IsActive)
                card.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
        };
        card.MouseLeave += (_, _) =>
        {
            card.SetResourceReference(Border.BorderBrushProperty, win.IsActive ? "AccentBrush" : "PopupBorderBrush");
            card.SetResourceReference(Border.BackgroundProperty, win.IsActive ? "AccentSoftBrush" : "CardBackgroundBrush");
        };
        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SafeClose();
            WindowTrackerService.FocusWindow(win.Handle);
        };

        return card;
    }

    private async Task RefreshThumbnailsAsync(bool forceFresh)
    {
        if (_isClosing) return;

        var snapshot = _previewSlots.ToList();
        var results = await Task.Run(() =>
            snapshot.Select(s => (s.Img, s.Placeholder, Source: WindowThumbnailService.GetOrCaptureThumbnail(s.Handle, forceFresh))).ToList());

        if (_isClosing) return;

        foreach (var (img, placeholder, source) in results)
        {
            if (source is not null)
            {
                img.Source = source;
                img.Visibility = Visibility.Visible;
                placeholder.Visibility = Visibility.Collapsed;
            }
        }
    }

    private static WpfButton CreateSmallHeaderButton(string text, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.Medium
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");

        var b = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            BorderThickness = new Thickness(1),
            Child = tb
        };
        b.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        b.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        var template = new ControlTemplate(typeof(WpfButton));
        template.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));

        var btn = new WpfButton
        {
            Content = b,
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = template
        };
        btn.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
        btn.MouseLeave += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    public void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        _liveRefreshTimer.Stop();
        try { Opacity = 0; Hide(); Close(); } catch { }
    }
}
