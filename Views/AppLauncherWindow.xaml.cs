using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MacBar.Native;
using MacBar.Services;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;

namespace MacBar.Views;

public partial class AppLauncherWindow : Window
{
    private readonly AppConfigService _configService;
    private readonly ThemeService _themeService;
    private readonly System.Windows.Forms.Screen _screen;
    private IntPtr _hwnd;
    private List<InstalledAppEntry> _allApps = [];
    private bool _isClosing;

    public AppLauncherWindow(AppConfigService configService, ThemeService themeService, double dockTopY)
    {
        InitializeComponent();

        _configService = configService;
        _themeService = themeService;
        _screen = Win32.GetCursorPos(out var curPt)
            ? System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(curPt.X, curPt.Y))
            : System.Windows.Forms.Screen.PrimaryScreen!;

        Opacity = 0;
        MultiMonitorPopupPositioner.PrePlaceOnScreen(this, _screen, estimatedWidthDip: 760);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeToolWindow(_hwnd);
            Win32.DisableDwmTransitions(_hwnd);
        };

        Loaded += async (_, _) =>
        {
            RepositionPhysical();
            Opacity = 1;
            if (_hwnd != IntPtr.Zero) Win32.SetForegroundWindow(_hwnd);
            Activate();
            SearchBox.Focus();

            _allApps = await InstalledAppsService.LoadInstalledAppsAsync();
            if (_isClosing) return;
            RenderApps("");
        };

        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (!_isClosing) RepositionPhysical(); });

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };

        Deactivated += (_, _) => SafeClose();
        Closed += (_, _) =>
        {
            AppsWrapPanel.Children.Clear();
            _allApps.Clear();
            InstalledAppsService.ClearCache();
            Win32.TrimWorkingSet();
        };
    }

    private void RepositionPhysical()
    {
        if (_hwnd == IntPtr.Zero || _isClosing) return;
        var (sx, sy) = Win32.GetScreenDpiScale(_screen);
        int wPx = (int)Math.Round(Math.Min(Width, _screen.Bounds.Width / sx - 24) * sx);
        int hPx = (int)Math.Round(Math.Min(Height, _screen.Bounds.Height / sy - 110) * sy);
        int dockReservedPx = (int)Math.Round((_configService.Config.DockIconSize + 32) * sy);
        int topBarPx = (int)Math.Round(42 * sy);

        int x = _screen.Bounds.Left + (_screen.Bounds.Width - wPx) / 2;
        int y = Math.Max(_screen.Bounds.Top + topBarPx,
            Math.Min(_screen.Bounds.Top + (_screen.Bounds.Height - hPx) / 2,
                     _screen.Bounds.Bottom - dockReservedPx - hPx));

        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, x, y, wPx, hPx, Win32.SWP_NOACTIVATE);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string q = SearchBox.Text;
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(q) ? Visibility.Visible : Visibility.Collapsed;
        RenderApps(q);
    }

    private void RenderApps(string query)
    {
        AppsWrapPanel.Children.Clear();
        string q = query.Trim();

        var filtered = string.IsNullOrEmpty(q)
            ? _allApps
            : _allApps.Where(a => a.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        CountText.Text = $"{filtered.Count} aplicaciones";

        foreach (var app in filtered)
        {
            AppsWrapPanel.Children.Add(CreateAppTile(app));
        }
    }

    private Border CreateAppTile(InstalledAppEntry app)
    {
        bool isPinned = _configService.IsPinned(app.LaunchPath, app.Arguments);

        var tile = new Border
        {
            Width = 108,
            Height = 106,
            Margin = new Thickness(4),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(6, 8, 6, 6),
            Background = WpfBrushes.Transparent,
            BorderThickness = new Thickness(1),
            BorderBrush = WpfBrushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand
        };

        var grid = new Grid();

        // Main centered icon + label
        var content = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };

        if (app.Icon is not null)
        {
            var img = new System.Windows.Controls.Image
            {
                Source = app.Icon,
                Width = 42,
                Height = 42,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 6)
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            content.Children.Add(img);
        }
        else
        {
            var fallback = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 4, 0, 6),
                Background = new LinearGradientBrush(WpfColor.FromRgb(0x3A, 0x96, 0xFF), WpfColor.FromRgb(0x00, 0x67, 0xC0), 90),
                Child = new TextBlock
                {
                    Text = app.Name.Length > 0 ? app.Name[..1].ToUpperInvariant() : "?",
                    Foreground = WpfBrushes.White,
                    FontSize = 18,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            content.Children.Add(fallback);
        }

        var label = new TextBlock
        {
            Text = app.Name,
            FontSize = 11,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 30,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            ToolTip = app.Name
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        content.Children.Add(label);
        grid.Children.Add(content);

        // Top-right 1-click Pin/Unpin badge button (always visible if pinned, shows on hover otherwise!)
        var pinBtn = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Opacity = isPinned ? 1.0 : 0.0,
            ToolTip = isPinned ? "Anclada en el Dock (clic para quitar)" : "Anclar al Dock"
        };
        pinBtn.SetResourceReference(Border.BackgroundProperty, isPinned ? "AccentBrush" : "HoverPillBrush");

        var pinTxt = new TextBlock
        {
            Text = "📌",
            FontSize = 10.5,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        pinBtn.Child = pinTxt;

        pinBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            isPinned = !isPinned;
            if (isPinned)
                _configService.PinApp(app.Name, app.LaunchPath, app.Arguments);
            else
                _configService.UnpinApp(app.LaunchPath, app.Arguments);

            pinBtn.SetResourceReference(Border.BackgroundProperty, isPinned ? "AccentBrush" : "HoverPillBrush");
            pinBtn.ToolTip = isPinned ? "Anclada en el Dock (clic para quitar)" : "Anclar al Dock";
            pinBtn.Opacity = 1.0;
        };

        grid.Children.Add(pinBtn);
        tile.Child = grid;

        tile.MouseEnter += (_, _) =>
        {
            tile.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
            tile.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");
            pinBtn.Opacity = 1.0;
        };
        tile.MouseLeave += (_, _) =>
        {
            tile.Background = WpfBrushes.Transparent;
            tile.BorderBrush = WpfBrushes.Transparent;
            pinBtn.Opacity = isPinned ? 1.0 : 0.0;
        };

        tile.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SafeClose();
            WindowTrackerService.LaunchApp(app.LaunchPath, app.Arguments);
        };

        tile.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            isPinned = !isPinned;
            if (isPinned)
                _configService.PinApp(app.Name, app.LaunchPath, app.Arguments);
            else
                _configService.UnpinApp(app.LaunchPath, app.Arguments);

            pinBtn.SetResourceReference(Border.BackgroundProperty, isPinned ? "AccentBrush" : "HoverPillBrush");
            pinBtn.ToolTip = isPinned ? "Anclada en el Dock (clic para quitar)" : "Anclar al Dock";
            pinBtn.Opacity = isPinned ? 1.0 : 0.0;
        };

        return tile;
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => SafeClose();

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Opacity = 0; Hide(); Close(); } catch { }
    }
}
