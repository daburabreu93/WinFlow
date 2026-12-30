using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using MacBar.Native;
using MacBar.Services;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfButton = System.Windows.Controls.Button;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace MacBar.Views;

/// <summary>
/// Positions borderless WPF popups/flyouts purely in physical screen pixels via SetWindowPos
/// so mixed-DPI multi-monitor setups (e.g. 175% laptop + 100% external monitors) never distort,
/// clip, or misplace popups.
/// </summary>
public static class MultiMonitorPopupPositioner
{
    /// <summary>
    /// Sets initial WPF Left/Top BEFORE Show() using the primary monitor's DPI scale so CreateWindowEx
    /// spawns the HWND directly inside <paramref name="screen"/> at its native DPI AND already near
    /// the real anchor point (never flashing in the top-left corner!).
    /// </summary>
    public static void PrePlaceOnScreen(
        Window win,
        System.Windows.Forms.Screen screen,
        int anchorPhysX = int.MinValue,
        int anchorPhysY = int.MinValue,
        double estimatedWidthDip = 320,
        bool alignCenterX = false,
        bool anchorAbove = false)
    {
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        var primary = System.Windows.Forms.Screen.PrimaryScreen ?? screen;
        var (primSx, primSy) = Win32.GetScreenDpiScale(primary);
        var (targetSx, targetSy) = Win32.GetScreenDpiScale(screen);

        // Estimate width conservatively so 100% of the initial HWND fits inside `screen` (never spilling onto DISPLAY1)
        int estW = (int)Math.Round(estimatedWidthDip * Math.Max(primSx, targetSx));
        int estH = (int)Math.Round(300 * targetSy);

        int initX = anchorPhysX == int.MinValue
            ? screen.Bounds.Left + Math.Max(12, (screen.Bounds.Width - estW) / 2)
            : (alignCenterX ? anchorPhysX - estW / 2 : anchorPhysX - estW);
        int initY = anchorPhysY == int.MinValue
            ? screen.Bounds.Top + 48
            : (anchorAbove ? anchorPhysY - estH : anchorPhysY);

        initX = Math.Clamp(initX, screen.Bounds.Left + 4, Math.Max(screen.Bounds.Left + 4, screen.Bounds.Right - estW - 4));
        initY = Math.Clamp(initY, screen.Bounds.Top + 4, Math.Max(screen.Bounds.Top + 4, screen.Bounds.Bottom - 80));

        win.Left = initX / primSx;
        win.Top = initY / primSy;
    }

    public static void Place(
        Window win,
        IntPtr hwnd,
        System.Windows.Forms.Screen screen,
        int anchorPhysX,
        int anchorPhysY,
        bool alignCenterX,
        bool anchorAbove,
        int shadowMarginDip = 10)
    {
        if (hwnd == IntPtr.Zero) return;

        // Never reposition while closing or when layout has collapsed to 0 (prevents jumping during Close!)
        if (!win.IsLoaded || win.ActualWidth <= 1 || win.ActualHeight <= 1)
            return;

        var (targetSx, targetSy) = Win32.GetScreenDpiScale(screen);
        int shadowPx = (int)Math.Round(shadowMarginDip * targetSx);
        int padPx = (int)Math.Round(4 * targetSx);

        int wPx = (int)Math.Round(win.ActualWidth * targetSx);
        int hPx = (int)Math.Round(win.ActualHeight * targetSy);

        int x = alignCenterX
            ? anchorPhysX - wPx / 2
            : anchorPhysX - wPx + shadowPx + (int)Math.Round(6 * targetSx);

        int y = anchorAbove
            ? anchorPhysY - hPx + shadowPx - padPx
            : anchorPhysY - shadowPx + padPx;

        // Keep the entire HWND strictly inside screen.Bounds so 0px ever crosses onto an adjacent monitor
        int minX = screen.Bounds.Left;
        int maxX = Math.Max(minX, screen.Bounds.Right - wPx);
        int minY = screen.Bounds.Top;
        int maxY = Math.Max(minY, screen.Bounds.Bottom - hPx);

        x = Math.Clamp(x, minX, maxX);
        y = Math.Clamp(y, minY, maxY);

        Win32.SetWindowPos(hwnd, Win32.HWND_TOPMOST, x, y, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }
}

/// <summary>
/// Shared frosted-glass flyout shell anchored below the Top Menu Bar or above the Bottom Status Island.
/// </summary>
public abstract class TopBarFlyoutBase : Window
{
    private bool _isClosing;
    private readonly System.Windows.Forms.Screen _screen;
    private readonly int _anchorPhysX;
    private readonly int _anchorPhysY;
    private readonly bool _anchorAbove;
    private readonly bool _alignCenterX;
    private IntPtr _hwnd;

    protected StackPanel BodyStack { get; }

    protected TopBarFlyoutBase(
        double width,
        System.Windows.Forms.Screen screen,
        int anchorPhysX,
        int anchorPhysY,
        bool anchorAbove = false,
        bool alignCenterX = false)
    {
        _screen = screen;
        _anchorPhysX = anchorPhysX;
        _anchorPhysY = anchorPhysY;
        _anchorAbove = anchorAbove;
        _alignCenterX = alignCenterX;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Opacity = 0;
        MultiMonitorPopupPositioner.PrePlaceOnScreen(this, _screen, _anchorPhysX, _anchorPhysY, width, _alignCenterX, _anchorAbove);
        Width = width;
        SizeToContent = SizeToContent.Height;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI");

        BodyStack = new StackPanel();

        var shell = new Border
        {
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(15),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14),
            Child = BodyStack
        };
        shell.SetResourceReference(Border.BackgroundProperty, "PopupBackgroundBrush");
        shell.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        Content = shell;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeToolWindow(_hwnd);
            Win32.DisableDwmTransitions(_hwnd);
        };

        Loaded += (_, _) =>
        {
            UpdateLayout();
            RepositionFlyout();
            Opacity = 1;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (!_isClosing) RepositionFlyout();
            });
        };
        SizeChanged += (_, _) => { if (IsLoaded && !_isClosing) RepositionFlyout(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (!_isClosing) RepositionFlyout(); });

        Deactivated += (_, _) => SafeClose();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };
    }

    private void RepositionFlyout()
    {
        if (_isClosing) return;
        MultiMonitorPopupPositioner.Place(this, _hwnd, _screen, _anchorPhysX, _anchorPhysY, _alignCenterX, _anchorAbove);
    }

    protected void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Opacity = 0; Hide(); Close(); } catch { }
    }

    protected static Border MakeDivider()
    {
        var b = new Border { Height = 1, Margin = new Thickness(0, 10, 0, 10) };
        b.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        return b;
    }

    protected WpfButton MakeFooterLink(string text, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 12,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");

        var b = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 6, 8, 6),
            Background = WpfBrushes.Transparent,
            Child = tb
        };

        var btn = new WpfButton
        {
            Background = WpfBrushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch,
            Cursor = System.Windows.Input.Cursors.Hand,
            Content = b
        };
        btn.Template = CreateCleanButtonTemplate();
        btn.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "HoverPillBrush");
        btn.MouseLeave += (_, _) => b.Background = WpfBrushes.Transparent;
        btn.Click += (_, _) =>
        {
            SafeClose();
            onClick();
        };
        return btn;
    }

    protected static WpfButton MakePillButton(string text, Action onClick, bool isAccent = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (isAccent)
            tb.Foreground = WpfBrushes.White;
        else
            tb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");

        var b = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 5, 10, 5),
            BorderThickness = new Thickness(1),
            Child = tb
        };
        b.SetResourceReference(Border.BackgroundProperty, isAccent ? "AccentBrush" : "CardBackgroundBrush");
        b.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        var btn = new WpfButton
        {
            Content = b,
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = CreateCleanButtonTemplate()
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    protected static ControlTemplate CreateCleanButtonTemplate()
    {
        var template = new ControlTemplate(typeof(WpfButton));
        template.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
        return template;
    }

    protected static void OpenSettingsUri(string uri)
    {
        try { Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true }); } catch { }
    }
}

/// <summary>
/// Interactive Wi-Fi & Network manager flyout (connect/disconnect directly + optional link to Windows Settings).
/// </summary>
public class NetworkFlyoutWindow : TopBarFlyoutBase
{
    private readonly SystemInfoService _systemInfo;
    private readonly StackPanel _networksStack;
    private readonly TextBlock _statusTitle;
    private readonly TextBlock _statusSub;
    private readonly WpfButton _disconnectBtn;
    private readonly StackPanel _passwordPanel;
    private readonly TextBlock _passwordPromptLabel;
    private readonly PasswordBox _passwordBox;
    private string _pendingPasswordSsid = "";

    public NetworkFlyoutWindow(SystemInfoService systemInfo, System.Windows.Forms.Screen screen, int anchorPhysX, int anchorPhysY, bool anchorAbove = false)
        : base(348, screen, anchorPhysX, anchorPhysY, anchorAbove)
    {
        _systemInfo = systemInfo;

        // Header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var title = new TextBlock { Text = "Red y Wi-Fi", FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        header.Children.Add(title);

        var refreshBtn = MakePillButton("Actualizar", () => _ = LoadNetworksAsync());
        DockPanel.SetDock(refreshBtn, Dock.Right);
        refreshBtn.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
        header.Children.Add(refreshBtn);
        BodyStack.Children.Add(header);

        // Current connection card
        var activeCard = new Border { CornerRadius = new CornerRadius(11), Padding = new Thickness(11), BorderThickness = new Thickness(1) };
        activeCard.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        activeCard.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        var activeDock = new DockPanel();
        _disconnectBtn = MakePillButton("Desconectar", async () =>
        {
            _statusSub.Text = "Desconectando...";
            await NetworkWifiService.DisconnectAsync();
            await Task.Delay(600);
            _systemInfo.Poll();
            await LoadNetworksAsync();
        });
        DockPanel.SetDock(_disconnectBtn, Dock.Right);
        _disconnectBtn.Visibility = Visibility.Collapsed;
        activeDock.Children.Add(_disconnectBtn);

        var activeInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _statusTitle = new TextBlock { Text = "Buscando redes...", FontSize = 13, FontWeight = FontWeights.SemiBold };
        _statusTitle.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        _statusSub = new TextBlock { Text = "Leyendo estado de red", FontSize = 11 };
        _statusSub.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        activeInfo.Children.Add(_statusTitle);
        activeInfo.Children.Add(_statusSub);
        activeDock.Children.Add(activeInfo);

        activeCard.Child = activeDock;
        BodyStack.Children.Add(activeCard);

        // Inline password prompt for new secured Wi-Fi networks
        _passwordPanel = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
        _passwordPromptLabel = new TextBlock { FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) };
        _passwordPromptLabel.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        _passwordBox = new PasswordBox { Padding = new Thickness(8, 5, 8, 5), FontSize = 12, Margin = new Thickness(0, 0, 0, 6) };
        var pwdBtns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        pwdBtns.Children.Add(MakePillButton("Cancelar", () => _passwordPanel.Visibility = Visibility.Collapsed));
        var connectPwdBtn = MakePillButton("Conectar", async () =>
        {
            string ssid = _pendingPasswordSsid;
            string pwd = _passwordBox.Password;
            _passwordPanel.Visibility = Visibility.Collapsed;
            _statusSub.Text = $"Conectando a {ssid}...";
            await NetworkWifiService.ConnectWithPasswordAsync(ssid, pwd);
            await Task.Delay(1200);
            _systemInfo.Poll();
            await LoadNetworksAsync();
        }, isAccent: true);
        connectPwdBtn.Margin = new Thickness(6, 0, 0, 0);
        pwdBtns.Children.Add(connectPwdBtn);
        _passwordPanel.Children.Add(_passwordPromptLabel);
        _passwordPanel.Children.Add(_passwordBox);
        _passwordPanel.Children.Add(pwdBtns);
        BodyStack.Children.Add(_passwordPanel);

        // Nearby Wi-Fi list
        var listLabel = new TextBlock { Text = "Redes Wi-Fi disponibles", FontSize = 11.5, FontWeight = FontWeights.Medium, Margin = new Thickness(2, 10, 0, 6) };
        listLabel.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        BodyStack.Children.Add(listLabel);

        _networksStack = new StackPanel();
        var scroll = new ScrollViewer
        {
            MaxHeight = 230,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _networksStack
        };
        BodyStack.Children.Add(scroll);

        BodyStack.Children.Add(MakeDivider());
        BodyStack.Children.Add(MakeFooterLink("Configuración de red e Internet de Windows  →", () => OpenSettingsUri("ms-settings:network-wifi")));

        Loaded += (_, _) => _ = LoadNetworksAsync();
    }

    private async Task LoadNetworksAsync()
    {
        var snap = await NetworkWifiService.ScanAsync();
        Dispatcher.Invoke(() =>
        {
            _statusTitle.Text = snap.IsConnected ? snap.ActiveName : "Sin conexión";
            _statusSub.Text = snap.IsConnected
                ? $"{(snap.IsWifi ? $"Wi-Fi · Señal {snap.ActiveSignalPercent}%" : "Ethernet")} · IP {snap.LocalIp}"
                : "Selecciona una red Wi-Fi para conectarte";
            _disconnectBtn.Visibility = (snap.IsConnected && snap.IsWifi) ? Visibility.Visible : Visibility.Collapsed;

            _networksStack.Children.Clear();
            if (snap.NearbyNetworks.Count == 0)
            {
                var empty = new TextBlock { Text = "No se detectaron redes Wi-Fi cercanas.", FontSize = 11.5, Margin = new Thickness(4, 6, 4, 6) };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
                _networksStack.Children.Add(empty);
                return;
            }

            foreach (var net in snap.NearbyNetworks)
            {
                _networksStack.Children.Add(CreateNetworkRow(net));
            }
        });
    }

    private Border CreateNetworkRow(WifiNetworkInfo net)
    {
        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 1, 0, 1),
            Background = WpfBrushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand
        };

        var dock = new DockPanel();

        var rightInfo = new TextBlock
        {
            Text = net.IsConnected ? "Conectado" : $"{net.SignalPercent}% {(net.IsSecured ? "🔒" : "")}",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        rightInfo.SetResourceReference(TextBlock.ForegroundProperty, net.IsConnected ? "SuccessBrush" : "SecondaryTextBrush");
        DockPanel.SetDock(rightInfo, Dock.Right);
        dock.Children.Add(rightInfo);

        var leftInfo = new StackPanel();
        var ssidTb = new TextBlock
        {
            Text = net.Ssid,
            FontSize = 12.5,
            FontWeight = net.IsConnected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 190
        };
        ssidTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        leftInfo.Children.Add(ssidTb);

        if (net.IsSavedProfile && !net.IsConnected)
        {
            var savedTb = new TextBlock { Text = "Red guardada · clic para conectar", FontSize = 10 };
            savedTb.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            leftInfo.Children.Add(savedTb);
        }

        dock.Children.Add(leftInfo);
        row.Child = dock;

        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "HoverPillBrush");
        row.MouseLeave += (_, _) => row.Background = WpfBrushes.Transparent;
        row.MouseLeftButtonUp += async (_, _) =>
        {
            if (net.IsConnected) return;

            if (net.IsSavedProfile || !net.IsSecured)
            {
                _statusSub.Text = $"Conectando a {net.Ssid}...";
                await NetworkWifiService.ConnectSavedAsync(net.Ssid);
                await Task.Delay(1200);
                _systemInfo.Poll();
                await LoadNetworksAsync();
            }
            else
            {
                _pendingPasswordSsid = net.Ssid;
                _passwordPromptLabel.Text = $"Contraseña para \"{net.Ssid}\":";
                _passwordBox.Password = "";
                _passwordPanel.Visibility = Visibility.Visible;
                _passwordBox.Focus();
            }
        };

        return row;
    }
}

/// <summary>
/// Interactive Audio / Volume flyout with live slider, mute, quick levels,
/// AND instant Playback Output Device Switcher + optional Settings links.
/// </summary>
public class AudioFlyoutWindow : TopBarFlyoutBase
{
    private readonly SystemInfoService _systemInfo;
    private readonly Slider _slider;
    private readonly TextBlock _pctText;
    private readonly WpfButton _muteBtn;
    private readonly StackPanel _devicesStack;
    private bool _init = true;

    public AudioFlyoutWindow(SystemInfoService systemInfo, System.Windows.Forms.Screen screen, int anchorPhysX, int anchorPhysY, bool anchorAbove = false)
        : base(336, screen, anchorPhysX, anchorPhysY, anchorAbove)
    {
        _systemInfo = systemInfo;
        var (vol, muted) = CoreAudio.GetVolumeState();

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var title = new TextBlock { Text = "Sonido", FontSize = 14, FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        header.Children.Add(title);

        _pctText = new TextBlock { Text = muted ? "Silenciado" : $"{vol}%", FontSize = 12.5, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        _pctText.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        DockPanel.SetDock(_pctText, Dock.Right);
        header.Children.Add(_pctText);
        BodyStack.Children.Add(header);

        // Slider row
        var sliderCard = new Border { CornerRadius = new CornerRadius(11), Padding = new Thickness(10, 12, 12, 12), BorderThickness = new Thickness(1) };
        sliderCard.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        sliderCard.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _muteBtn = MakePillButton(muted || vol == 0 ? "🔇" : "🔊", () =>
        {
            bool nowMuted = CoreAudio.ToggleMute();
            _systemInfo.Poll();
            UpdateUi((int)Math.Round(_slider.Value), nowMuted);
        });
        _muteBtn.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(_muteBtn, 0);
        grid.Children.Add(_muteBtn);

        _slider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = vol,
            VerticalAlignment = VerticalAlignment.Center
        };
        _slider.ValueChanged += (_, e) =>
        {
            if (_init) return;
            int v = (int)Math.Round(e.NewValue);
            CoreAudio.SetVolumePercent(v);
            _systemInfo.Poll();
            UpdateUi(v, false);
        };
        Grid.SetColumn(_slider, 1);
        grid.Children.Add(_slider);

        sliderCard.Child = grid;
        BodyStack.Children.Add(sliderCard);

        // Quick preset buttons
        var presets = new UniformGrid { Columns = 4, Margin = new Thickness(0, 8, 0, 0) };
        foreach (int p in new[] { 25, 50, 75, 100 })
        {
            int target = p;
            var btn = MakePillButton($"{target}%", () =>
            {
                _slider.Value = target;
                CoreAudio.SetVolumePercent(target);
                _systemInfo.Poll();
                UpdateUi(target, false);
            });
            btn.Margin = new Thickness(3, 0, 3, 0);
            presets.Children.Add(btn);
        }
        BodyStack.Children.Add(presets);

        // Output Devices Switcher Section
        var devLabel = new TextBlock
        {
            Text = "Dispositivo de salida",
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(2, 12, 0, 6)
        };
        devLabel.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        BodyStack.Children.Add(devLabel);

        _devicesStack = new StackPanel();
        var devScroll = new ScrollViewer
        {
            MaxHeight = 185,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _devicesStack
        };
        BodyStack.Children.Add(devScroll);
        PopulateOutputDevices();

        BodyStack.Children.Add(MakeDivider());
        BodyStack.Children.Add(MakeFooterLink("Mezclador de volumen por aplicación  →", () => OpenSettingsUri("ms-settings:apps-volume")));
        BodyStack.Children.Add(MakeFooterLink("Configuración de sonido de Windows  →", () => OpenSettingsUri("ms-settings:sound")));

        _init = false;
    }

    private void PopulateOutputDevices()
    {
        _devicesStack.Children.Clear();
        var devices = CoreAudio.GetOutputDevices();
        if (devices.Count == 0)
        {
            var empty = new TextBlock { Text = "No se detectaron dispositivos de salida.", FontSize = 11.5, Margin = new Thickness(4) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            _devicesStack.Children.Add(empty);
            return;
        }

        foreach (var dev in devices)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 2, 0, 2),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            row.SetResourceReference(Border.BackgroundProperty, dev.IsDefault ? "AccentSoftBrush" : "CardBackgroundBrush");
            row.SetResourceReference(Border.BorderBrushProperty, dev.IsDefault ? "AccentBrush" : "PopupBorderBrush");

            var dock = new DockPanel();
            var check = new TextBlock
            {
                Text = dev.IsDefault ? "✓ Activo" : "Usar",
                FontSize = 11,
                FontWeight = dev.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            check.SetResourceReference(TextBlock.ForegroundProperty, dev.IsDefault ? "AccentBrush" : "SecondaryTextBrush");
            DockPanel.SetDock(check, Dock.Right);
            dock.Children.Add(check);

            string iconGlyph = GetAudioDeviceGlyph(dev.Name);
            var nameTb = new TextBlock
            {
                Text = $"{iconGlyph}  {dev.Name}",
                FontSize = 12,
                FontWeight = dev.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = dev.Name
            };
            nameTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            dock.Children.Add(nameTb);

            row.Child = dock;
            row.MouseLeftButtonUp += (_, _) =>
            {
                if (dev.IsDefault) return;
                if (CoreAudio.SetDefaultOutputDevice(dev.Id))
                {
                    _init = true;
                    var (newVol, newMuted) = CoreAudio.GetVolumeState();
                    _slider.Value = newVol;
                    UpdateUi(newVol, newMuted);
                    _init = false;
                    _systemInfo.Poll();
                    PopulateOutputDevices();
                }
            };

            _devicesStack.Children.Add(row);
        }
    }

    public static string GetAudioDeviceGlyph(string name)
    {
        if (name.Contains("Headphone", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Auricular", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("AirPods", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Buds", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Headset", StringComparison.OrdinalIgnoreCase))
            return "🎧";

        if (name.Contains("HDMI", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Display", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Monitor", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            return "🖥️";

        return "🔊";
    }

    private void UpdateUi(int vol, bool muted)
    {
        _pctText.Text = muted ? "Silenciado" : $"{vol}%";
        if (_muteBtn.Content is Border b && b.Child is TextBlock tb)
            tb.Text = (muted || vol == 0) ? "🔇" : "🔊";
    }
}

/// <summary>
/// Interactive Bluetooth manager flyout (ON/OFF radio toggle, paired & connected devices list,
/// 1-click Connect/Disconnect + optional link to Windows Settings).
/// </summary>
public class BluetoothFlyoutWindow : TopBarFlyoutBase
{
    private readonly StackPanel _devicesStack;
    private readonly TextBlock _statusTitle;
    private readonly TextBlock _statusSub;
    private readonly WpfButton _toggleRadioBtn;
    private bool _radioOn;

    public BluetoothFlyoutWindow(System.Windows.Forms.Screen screen, int anchorPhysX, int anchorPhysY, bool anchorAbove = false)
        : base(348, screen, anchorPhysX, anchorPhysY, anchorAbove)
    {
        // Header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var title = new TextBlock { Text = "Bluetooth", FontSize = 14, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        header.Children.Add(title);

        var rightBtns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        _toggleRadioBtn = MakePillButton("Cargando...", async () =>
        {
            bool target = !_radioOn;
            _statusSub.Text = target ? "Activando Bluetooth..." : "Desactivando Bluetooth...";
            await BluetoothService.SetRadioPowerAsync(target);
            await Task.Delay(700);
            await LoadBluetoothAsync();
        });
        var refreshBtn = MakePillButton("↻", () => _ = LoadBluetoothAsync());
        refreshBtn.Margin = new Thickness(6, 0, 0, 0);
        rightBtns.Children.Add(_toggleRadioBtn);
        rightBtns.Children.Add(refreshBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        header.Children.Add(rightBtns);
        BodyStack.Children.Add(header);

        // Status Card
        var statusCard = new Border { CornerRadius = new CornerRadius(11), Padding = new Thickness(11), BorderThickness = new Thickness(1) };
        statusCard.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        statusCard.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        var statusStack = new StackPanel();
        _statusTitle = new TextBlock { Text = "Buscando dispositivos...", FontSize = 13, FontWeight = FontWeights.SemiBold };
        _statusTitle.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        _statusSub = new TextBlock { Text = "Leyendo adaptador Bluetooth", FontSize = 11 };
        _statusSub.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        statusStack.Children.Add(_statusTitle);
        statusStack.Children.Add(_statusSub);
        statusCard.Child = statusStack;
        BodyStack.Children.Add(statusCard);

        // Paired / Connected devices list
        var listLabel = new TextBlock { Text = "Dispositivos emparejados", FontSize = 11.5, FontWeight = FontWeights.Medium, Margin = new Thickness(2, 10, 0, 6) };
        listLabel.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        BodyStack.Children.Add(listLabel);

        _devicesStack = new StackPanel();
        var scroll = new ScrollViewer
        {
            MaxHeight = 230,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _devicesStack
        };
        BodyStack.Children.Add(scroll);

        BodyStack.Children.Add(MakeDivider());
        BodyStack.Children.Add(MakeFooterLink("Conectar audio / pantalla inalámbrica  (Win + K)", Win32.TriggerQuickConnect));
        BodyStack.Children.Add(MakeFooterLink("Configuración de Bluetooth de Windows  →", () => OpenSettingsUri("ms-settings:bluetooth")));

        Loaded += (_, _) => _ = LoadBluetoothAsync();
    }

    private async Task LoadBluetoothAsync()
    {
        var snap = await BluetoothService.ScanAsync();
        Dispatcher.Invoke(() =>
        {
            _radioOn = snap.IsRadioOn;
            int connectedCount = snap.Devices.Count(d => d.IsConnected);

            if (!snap.IsAvailable)
            {
                _statusTitle.Text = "Bluetooth no detectado";
                _statusSub.Text = "No se encontró adaptador Bluetooth activo";
                UpdateRadioButton("No disponible", false);
            }
            else if (snap.IsRadioOn)
            {
                _statusTitle.Text = "Bluetooth activado";
                _statusSub.Text = connectedCount > 0
                    ? $"{connectedCount} {(connectedCount == 1 ? "dispositivo conectado" : "dispositivos conectados")}"
                    : "Listo para conectar dispositivos";
                UpdateRadioButton("Activado", true);
            }
            else
            {
                _statusTitle.Text = "Bluetooth desactivado";
                _statusSub.Text = "Pulsa el botón superior para activarlo";
                UpdateRadioButton("Desactivado", false);
            }

            _devicesStack.Children.Clear();
            if (snap.Devices.Count == 0)
            {
                var empty = new TextBlock { Text = "No hay dispositivos Bluetooth emparejados.", FontSize = 11.5, Margin = new Thickness(4, 6, 4, 6) };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
                _devicesStack.Children.Add(empty);
                return;
            }

            foreach (var dev in snap.Devices)
            {
                _devicesStack.Children.Add(CreateDeviceRow(dev));
            }
        });
    }

    private void UpdateRadioButton(string label, bool isOn)
    {
        if (_toggleRadioBtn.Content is Border b)
        {
            b.SetResourceReference(Border.BackgroundProperty, isOn ? "AccentBrush" : "CardBackgroundBrush");
            if (b.Child is TextBlock tb)
            {
                tb.Text = label;
                if (isOn) tb.Foreground = WpfBrushes.White;
                else tb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            }
        }
    }

    private Border CreateDeviceRow(BluetoothDeviceItem dev)
    {
        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 1, 0, 1),
            Background = WpfBrushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand
        };

        var dock = new DockPanel();

        var actionText = new TextBlock
        {
            Text = dev.IsConnected ? "Conectado" : "Conectar",
            FontSize = 11,
            FontWeight = dev.IsConnected ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };
        actionText.SetResourceReference(TextBlock.ForegroundProperty, dev.IsConnected ? "SuccessBrush" : "AccentBrush");
        DockPanel.SetDock(actionText, Dock.Right);
        dock.Children.Add(actionText);

        var leftInfo = new StackPanel();
        var nameTb = new TextBlock
        {
            Text = $"{dev.CategoryIcon}  {dev.Name}",
            FontSize = 12.5,
            FontWeight = dev.IsConnected ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 210
        };
        nameTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        leftInfo.Children.Add(nameTb);

        var subTb = new TextBlock
        {
            Text = dev.IsConnected ? $"{dev.CategoryLabel} · clic para desconectar" : $"{dev.CategoryLabel} · emparejado",
            FontSize = 10
        };
        subTb.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        leftInfo.Children.Add(subTb);

        dock.Children.Add(leftInfo);
        row.Child = dock;

        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "HoverPillBrush");
        row.MouseLeave += (_, _) => row.Background = WpfBrushes.Transparent;
        row.MouseLeftButtonUp += async (_, _) =>
        {
            bool targetConnect = !dev.IsConnected;
            actionText.Text = targetConnect ? "Conectando..." : "Desconectando...";
            _statusSub.Text = targetConnect ? $"Conectando con {dev.Name}..." : $"Desconectando {dev.Name}...";
            await BluetoothService.SetDeviceConnectedAsync(dev, targetConnect);
            await Task.Delay(900);
            await LoadBluetoothAsync();
        };

        return row;
    }
}

/// <summary>
/// Interactive Battery & Windows Power Plan switcher flyout.
/// </summary>
public class BatteryFlyoutWindow : TopBarFlyoutBase
{
    private readonly StackPanel _plansStack;

    public BatteryFlyoutWindow(SystemInfoService systemInfo, System.Windows.Forms.Screen screen, int anchorPhysX, int anchorPhysY, bool anchorAbove = false)
        : base(318, screen, anchorPhysX, anchorPhysY, anchorAbove)
    {
        var snap = systemInfo.Current;

        // Big percentage header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var leftStack = new StackPanel();
        var title = new TextBlock { Text = "Batería y Energía", FontSize = 14, FontWeight = FontWeights.SemiBold };
        title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        var sub = new TextBlock { Text = PowerPlanService.GetBatteryTimeRemainingText(), FontSize = 11.5 };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        leftStack.Children.Add(title);
        leftStack.Children.Add(sub);
        header.Children.Add(leftStack);

        var pct = new TextBlock
        {
            Text = $"{snap.BatteryPercent}%",
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        pct.SetResourceReference(TextBlock.ForegroundProperty, snap.IsCharging ? "SuccessBrush" : "PrimaryTextBrush");
        DockPanel.SetDock(pct, Dock.Right);
        header.Children.Add(pct);
        BodyStack.Children.Add(header);

        // Progress bar visual
        var barBg = new Border { Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 0, 12) };
        barBg.SetResourceReference(Border.BackgroundProperty, "SliderTrackBrush");
        var barFill = new Border
        {
            Height = 8,
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Width = Math.Max(8, 268.0 * snap.BatteryPercent / 100.0)
        };
        barFill.SetResourceReference(Border.BackgroundProperty, snap.BatteryPercent <= 20 && !snap.IsCharging ? "DangerBrush" : (snap.IsCharging ? "SuccessBrush" : "AccentBrush"));
        barBg.Child = barFill;
        BodyStack.Children.Add(barBg);

        // Power plans section
        var plansHeader = new TextBlock { Text = "Plan de energía", FontSize = 11.5, FontWeight = FontWeights.Medium, Margin = new Thickness(2, 0, 0, 6) };
        plansHeader.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        BodyStack.Children.Add(plansHeader);

        _plansStack = new StackPanel();
        BodyStack.Children.Add(_plansStack);
        PopulatePlans();

        BodyStack.Children.Add(MakeDivider());
        BodyStack.Children.Add(MakeFooterLink("Configuración de energía y batería  →", () => OpenSettingsUri("ms-settings:powersleep")));
    }

    private void PopulatePlans()
    {
        _plansStack.Children.Clear();
        var plans = PowerPlanService.GetPowerPlans();
        if (plans.Count == 0)
        {
            var tb = new TextBlock { Text = "No se pudieron leer los planes de energía.", FontSize = 11.5 };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            _plansStack.Children.Add(tb);
            return;
        }

        foreach (var plan in plans)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 2, 0, 2),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            row.SetResourceReference(Border.BackgroundProperty, plan.IsActive ? "AccentSoftBrush" : "CardBackgroundBrush");
            row.SetResourceReference(Border.BorderBrushProperty, plan.IsActive ? "AccentBrush" : "PopupBorderBrush");

            var dock = new DockPanel();
            var check = new TextBlock
            {
                Text = plan.IsActive ? "✓ Activo" : "Activar",
                FontSize = 11,
                FontWeight = plan.IsActive ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            check.SetResourceReference(TextBlock.ForegroundProperty, plan.IsActive ? "AccentBrush" : "SecondaryTextBrush");
            DockPanel.SetDock(check, Dock.Right);
            dock.Children.Add(check);

            var nameTb = new TextBlock { Text = plan.Name, FontSize = 12.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
            nameTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            dock.Children.Add(nameTb);

            row.Child = dock;
            row.MouseLeftButtonUp += (_, _) =>
            {
                PowerPlanService.SetActivePlan(plan.Guid);
                PopulatePlans();
            };
            _plansStack.Children.Add(row);
        }
    }
}

/// <summary>
/// Interactive Clock & Monthly Calendar flyout.
/// </summary>
public class CalendarFlyoutWindow : TopBarFlyoutBase
{
    private readonly CultureInfo _es = new("es-ES");
    private readonly TextBlock _bigClock;
    private readonly TextBlock _fullDate;
    private readonly TextBlock _monthTitle;
    private readonly UniformGrid _daysGrid;
    private readonly DispatcherTimer _clockTimer;
    private DateTime _displayedMonth;

    public CalendarFlyoutWindow(System.Windows.Forms.Screen screen, int anchorPhysX, int anchorPhysY, bool anchorAbove = false, bool alignCenterX = false)
        : base(316, screen, anchorPhysX, anchorPhysY, anchorAbove, alignCenterX)
    {
        _displayedMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);

        _bigClock = new TextBlock { FontSize = 28, FontWeight = FontWeights.Light };
        _bigClock.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        _fullDate = new TextBlock { FontSize = 12, Margin = new Thickness(0, 2, 0, 12) };
        _fullDate.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");

        BodyStack.Children.Add(_bigClock);
        BodyStack.Children.Add(_fullDate);

        // Month navigation bar
        var nav = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        _monthTitle = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _monthTitle.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        nav.Children.Add(_monthTitle);

        var navBtns = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var prevBtn = MakePillButton("‹", () => { _displayedMonth = _displayedMonth.AddMonths(-1); RenderMonth(); });
        var todayBtn = MakePillButton("Hoy", () => { _displayedMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1); RenderMonth(); });
        todayBtn.Margin = new Thickness(4, 0, 4, 0);
        var nextBtn = MakePillButton("›", () => { _displayedMonth = _displayedMonth.AddMonths(1); RenderMonth(); });
        navBtns.Children.Add(prevBtn);
        navBtns.Children.Add(todayBtn);
        navBtns.Children.Add(nextBtn);
        DockPanel.SetDock(navBtns, Dock.Right);
        nav.Children.Add(navBtns);
        BodyStack.Children.Add(nav);

        // Day headers (L M X J V S D)
        var headers = new UniformGrid { Columns = 7, Margin = new Thickness(0, 0, 0, 4) };
        foreach (string d in new[] { "Lu", "Ma", "Mi", "Ju", "Vi", "Sá", "Do" })
        {
            var tb = new TextBlock
            {
                Text = d,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            headers.Children.Add(tb);
        }
        BodyStack.Children.Add(headers);

        _daysGrid = new UniformGrid { Columns = 7 };
        BodyStack.Children.Add(_daysGrid);

        BodyStack.Children.Add(MakeDivider());
        BodyStack.Children.Add(MakeFooterLink("Abrir Centro de notificaciones  (Win + N)", Win32.TriggerNotificationCenter));
        BodyStack.Children.Add(MakeFooterLink("Configuración de fecha y hora  →", () => OpenSettingsUri("ms-settings:dateandtime")));

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();

        Closed += (_, _) => _clockTimer.Stop();

        UpdateClock();
        RenderMonth();
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        _bigClock.Text = now.ToString("h:mm:ss tt", CultureInfo.InvariantCulture)
            .Replace("AM", "a. m.")
            .Replace("PM", "p. m.");
        string full = now.ToString("dddd, d 'de' MMMM 'de' yyyy", _es);
        _fullDate.Text = char.ToUpper(full[0], _es) + full[1..];
    }

    private void RenderMonth()
    {
        string monthText = _displayedMonth.ToString("MMMM yyyy", _es);
        _monthTitle.Text = char.ToUpper(monthText[0], _es) + monthText[1..];

        _daysGrid.Children.Clear();

        // Monday = 0 ... Sunday = 6
        int firstOffset = ((int)_displayedMonth.DayOfWeek + 6) % 7;
        int daysInMonth = DateTime.DaysInMonth(_displayedMonth.Year, _displayedMonth.Month);
        DateTime today = DateTime.Today;

        for (int i = 0; i < firstOffset; i++)
            _daysGrid.Children.Add(new Border { Height = 30 });

        for (int day = 1; day <= daysInMonth; day++)
        {
            bool isToday = _displayedMonth.Year == today.Year && _displayedMonth.Month == today.Month && day == today.Day;

            var cell = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 1)
            };
            if (isToday)
                cell.SetResourceReference(Border.BackgroundProperty, "AccentBrush");

            var tb = new TextBlock
            {
                Text = day.ToString(),
                FontSize = 12,
                FontWeight = isToday ? FontWeights.SemiBold : FontWeights.Normal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (isToday)
                tb.Foreground = WpfBrushes.White;
            else
                tb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");

            cell.Child = tb;
            _daysGrid.Children.Add(cell);
        }
    }
}

/// <summary>
/// Minimal, subtle Windows 11-style Hidden System Tray overflow grid (pure icons, zero clutter, no scrollbar).
/// </summary>
public class BackgroundAppsFlyoutWindow : Window
{
    private readonly ThemeService _themeService;
    private readonly UniformGrid _iconGrid;
    private readonly System.Windows.Forms.Screen _screen;
    private readonly int _anchorPhysX;
    private readonly int _anchorPhysY;
    private readonly bool _anchorAbove;
    private IntPtr _hwnd;
    private bool _isClosing;

    public BackgroundAppsFlyoutWindow(
        ThemeService themeService,
        System.Windows.Forms.Screen screen,
        int anchorPhysX,
        int anchorPhysY,
        bool anchorAbove = true)
    {
        _themeService = themeService;
        _screen = screen;
        _anchorPhysX = anchorPhysX;
        _anchorPhysY = anchorPhysY;
        _anchorAbove = anchorAbove;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Opacity = 0;
        MultiMonitorPopupPositioner.PrePlaceOnScreen(this, _screen, _anchorPhysX, _anchorPhysY, 240, alignCenterX: true, anchorAbove: _anchorAbove);
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI");

        _iconGrid = new UniformGrid { Columns = 5 };

        var shell = new Border
        {
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
            Child = _iconGrid
        };
        shell.SetResourceReference(Border.BackgroundProperty, "PopupBackgroundBrush");
        shell.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        Content = shell;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeToolWindow(_hwnd);
            Win32.DisableDwmTransitions(_hwnd);
        };

        Loaded += (_, _) =>
        {
            Reposition();
            Opacity = 1;
            _ = LoadAppsAsync();
        };
        SizeChanged += (_, _) => { if (IsLoaded && !_isClosing) Reposition(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (!_isClosing) Reposition(); });

        Deactivated += (_, _) => SafeClose();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };
    }

    private void Reposition()
    {
        if (_isClosing) return;
        MultiMonitorPopupPositioner.Place(this, _hwnd, _screen, _anchorPhysX, _anchorPhysY, alignCenterX: true, anchorAbove: _anchorAbove);
    }

    private async Task LoadAppsAsync()
    {
        var apps = await BackgroundAppsService.GetRunningTrayAppsAsync();
        if (_isClosing) return;

        Dispatcher.Invoke(() =>
        {
            _iconGrid.Children.Clear();
            if (apps.Count == 0)
            {
                _iconGrid.Columns = 1;
                var empty = new TextBlock
                {
                    Text = "Sin apps ocultas",
                    FontSize = 11.5,
                    Margin = new Thickness(10, 6, 10, 6)
                };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
                _iconGrid.Children.Add(empty);
                return;
            }

            _iconGrid.Columns = Math.Clamp(apps.Count, 1, 5);
            foreach (var app in apps)
            {
                _iconGrid.Children.Add(CreateIconCell(app));
            }
        });
    }

    private Border CreateIconCell(BackgroundTrayApp app)
    {
        // Clean dark/light themed Windows 11 tooltip (replaces harsh white Win95 default tooltip)
        var styledTip = new System.Windows.Controls.ToolTip
        {
            Content = app.Name,
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 11.5,
            BorderThickness = new Thickness(1)
        };
        styledTip.SetResourceReference(System.Windows.Controls.ToolTip.BackgroundProperty, "TooltipBackgroundBrush");
        styledTip.SetResourceReference(System.Windows.Controls.ToolTip.BorderBrushProperty, "TooltipBorderBrush");
        styledTip.SetResourceReference(System.Windows.Controls.ToolTip.ForegroundProperty, "PrimaryTextBrush");

        var cell = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(6),
            Background = WpfBrushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = styledTip
        };

        if (app.Icon is not null)
        {
            var img = new System.Windows.Controls.Image
            {
                Source = app.Icon,
                Width = 20,
                Height = 20,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            cell.Child = img;
        }
        else
        {
            var fallback = new TextBlock
            {
                Text = app.Name.Length > 0 ? app.Name[..1].ToUpperInvariant() : "•",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            fallback.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            cell.Child = fallback;
        }

        cell.MouseEnter += (_, _) => cell.SetResourceReference(Border.BackgroundProperty, "HoverPillBrush");
        cell.MouseLeave += (_, _) => cell.Background = WpfBrushes.Transparent;

        cell.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            SafeClose();
            BackgroundAppsService.ActivateBackgroundApp(app);
        };

        cell.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var pt = cell.PointToScreen(new System.Windows.Point(0, 0));

            var entries = new List<PopupMenuEntry>
            {
                new($"Abrir {app.Name}", () => BackgroundAppsService.ActivateBackgroundApp(app)),
                PopupMenuEntry.Separator,
                new("Finalizar tarea", () => BackgroundAppsService.EndBackgroundApp(app), isDanger: true)
            };

            var sc = _screen;
            bool above = _anchorAbove;
            SafeClose();
            var menu = new MacPopupMenuWindow(entries, _themeService, sc, (int)Math.Round(pt.X), (int)Math.Round(pt.Y), anchorAbovePoint: above);
            menu.Show();
            menu.Activate();
        };

        return cell;
    }

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Opacity = 0; Hide(); Close(); } catch { }
    }
}

/// <summary>
/// Windows 11-style Horizontal Virtual Desktops Preview Strip anchored above the Dock.
/// Displays 16:9 visual thumbnail cards (real screen preview + per-desktop wallpaper) + "+ Nuevo escritorio" card.
/// </summary>
public class DesktopsFlyoutWindow : Window
{
    private readonly System.Windows.Forms.Screen _screen;
    private readonly int _anchorPhysX;
    private readonly int _anchorPhysY;
    private readonly bool _anchorAbove;
    private readonly StackPanel _cardsRow;
    private IntPtr _hwnd;
    private bool _isClosing;

    public DesktopsFlyoutWindow(System.Windows.Forms.Screen screen, int anchorPhysX, int anchorPhysY, bool anchorAbove = true)
    {
        _screen = screen;
        _anchorPhysX = anchorPhysX;
        _anchorPhysY = anchorPhysY;
        _anchorAbove = anchorAbove;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Opacity = 0;
        MultiMonitorPopupPositioner.PrePlaceOnScreen(this, _screen, _anchorPhysX, _anchorPhysY, 460, alignCenterX: true, anchorAbove: _anchorAbove);
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI");

        var rootStack = new StackPanel();

        // Horizontal 16:9 preview cards row (respects target monitor width, e.g. vertical monitors!)
        _cardsRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        var (sx, _) = Win32.GetScreenDpiScale(_screen);
        double maxStripWidth = Math.Max(360, _screen.Bounds.Width / sx - 56);

        var scroll = new ScrollViewer
        {
            MaxWidth = maxStripWidth,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _cardsRow
        };
        rootStack.Children.Add(scroll);

        // Subtle divider
        var div = new Border { Height = 1, Margin = new Thickness(0, 10, 0, 8) };
        div.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        rootStack.Children.Add(div);

        // Clean wide footer controls (zero clipped text!)
        var footer = new DockPanel();

        var taskViewBtn = MakeSmallActionPill("Vista de tareas (Win + Tab)", () =>
        {
            SafeClose();
            _ = Task.Delay(90).ContinueWith(_ => Win32.TriggerTaskView());
        });
        DockPanel.SetDock(taskViewBtn, Dock.Right);
        footer.Children.Add(taskViewBtn);

        var navPanel = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        var prevBtn = MakeSmallActionPill("← Anterior", () =>
        {
            SafeClose();
            Win32.TriggerSwitchVirtualDesktop(next: false);
        });
        prevBtn.Margin = new Thickness(0, 0, 6, 0);

        var nextBtn = MakeSmallActionPill("Siguiente →", () =>
        {
            SafeClose();
            Win32.TriggerSwitchVirtualDesktop(next: true);
        });

        navPanel.Children.Add(prevBtn);
        navPanel.Children.Add(nextBtn);
        footer.Children.Add(navPanel);
        rootStack.Children.Add(footer);

        var shell = new Border
        {
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Child = rootStack
        };
        shell.SetResourceReference(Border.BackgroundProperty, "PopupBackgroundBrush");
        shell.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        Content = shell;

        // Capture current screen preview BEFORE showing this popup so the popup itself isn't in the thumbnail!
        PopulateCards(VirtualDesktopService.GetDesktops(captureCurrentScreen: true));

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeToolWindow(_hwnd);
            Win32.DisableDwmTransitions(_hwnd);
        };

        Loaded += (_, _) =>
        {
            Reposition();
            Opacity = 1;
        };
        SizeChanged += (_, _) => { if (IsLoaded && !_isClosing) Reposition(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (!_isClosing) Reposition(); });
        Deactivated += (_, _) => SafeClose();
        Closed += (_, _) => Win32.TrimWorkingSet();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) SafeClose(); };
    }

    private void Reposition()
    {
        if (_isClosing) return;
        MultiMonitorPopupPositioner.Place(this, _hwnd, _screen, _anchorPhysX, _anchorPhysY, alignCenterX: true, anchorAbove: _anchorAbove);
    }

    private void PopulateCards(List<VirtualDesktopItem> desktops)
    {
        _cardsRow.Children.Clear();
        bool canClose = desktops.Count > 1;

        foreach (var d in desktops)
        {
            _cardsRow.Children.Add(CreateDesktopPreviewCard(d, canClose));
        }

        // Windows 11-style "+ Nuevo escritorio" 16:9 card on the right
        _cardsRow.Children.Add(CreateNewDesktopCard());
    }

    private Border CreateDesktopPreviewCard(VirtualDesktopItem d, bool canClose)
    {
        var card = new Border
        {
            Width = 196,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(d.IsCurrent ? 2 : 1),
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(6),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        card.SetResourceReference(Border.BackgroundProperty, d.IsCurrent ? "AccentSoftBrush" : "CardBackgroundBrush");
        card.SetResourceReference(Border.BorderBrushProperty, d.IsCurrent ? "AccentBrush" : "PopupBorderBrush");

        var stack = new StackPanel();

        // Card header: Desktop name + Close (×) button
        var topRow = new DockPanel { Height = 22, Margin = new Thickness(2, 0, 0, 5) };

        if (canClose)
        {
            var closeBtn = new Border
            {
                Width = 19,
                Height = 19,
                CornerRadius = new CornerRadius(5),
                Background = WpfBrushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = $"Cerrar {d.Name}"
            };
            var closeTxt = new TextBlock
            {
                Text = "✕",
                FontSize = 9.5,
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
            int closeIdx = d.Index;
            closeBtn.MouseLeftButtonUp += async (_, e) =>
            {
                e.Handled = true;
                SafeClose();
                await Task.Delay(70);
                await VirtualDesktopService.CloseIndexAsync(closeIdx);
            };
            DockPanel.SetDock(closeBtn, Dock.Right);
            topRow.Children.Add(closeBtn);
        }

        var nameTb = new TextBlock
        {
            Text = d.Name,
            FontSize = 12,
            FontWeight = d.IsCurrent ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        nameTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        topRow.Children.Add(nameTb);
        stack.Children.Add(topRow);

        // 16:9 Preview thumbnail box (182 x 102)
        var previewBox = new Border
        {
            Width = 182,
            Height = 102,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            Background = new LinearGradientBrush(
                WpfColor.FromRgb(0x1B, 0x24, 0x38),
                WpfColor.FromRgb(0x11, 0x15, 0x22),
                45)
        };
        previewBox.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");

        var previewGrid = new Grid();
        if (d.PreviewImage is not null)
        {
            var img = new System.Windows.Controls.Image
            {
                Source = d.PreviewImage,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            previewGrid.Children.Add(img);
        }

        if (d.IsCurrent)
        {
            var badge = new Border
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(5),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1.5, 6, 1.5)
            };
            badge.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            badge.Child = new TextBlock
            {
                Text = "Actual",
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = WpfBrushes.White
            };
            previewGrid.Children.Add(badge);
        }

        previewBox.Child = previewGrid;
        stack.Children.Add(previewBox);
        card.Child = stack;

        card.MouseEnter += (_, _) =>
        {
            card.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            if (!d.IsCurrent)
                card.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
        };
        card.MouseLeave += (_, _) =>
        {
            card.SetResourceReference(Border.BorderBrushProperty, d.IsCurrent ? "AccentBrush" : "PopupBorderBrush");
            card.SetResourceReference(Border.BackgroundProperty, d.IsCurrent ? "AccentSoftBrush" : "CardBackgroundBrush");
        };

        int targetIdx = d.Index;
        card.MouseLeftButtonUp += async (_, _) =>
        {
            SafeClose();
            if (!d.IsCurrent)
            {
                await Task.Delay(70);
                await VirtualDesktopService.SwitchToIndexAsync(targetIdx);
            }
        };

        return card;
    }

    private Border CreateNewDesktopCard()
    {
        var card = new Border
        {
            Width = 138,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        var stack = new StackPanel();
        var topLabel = new TextBlock
        {
            Text = "Nuevo escritorio",
            FontSize = 11.5,
            Height = 22,
            Margin = new Thickness(2, 2, 0, 3),
            VerticalAlignment = VerticalAlignment.Center
        };
        topLabel.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        stack.Children.Add(topLabel);

        var plusBox = new Border
        {
            Height = 102,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1)
        };
        plusBox.SetResourceReference(Border.BackgroundProperty, "HoverPillBrush");
        plusBox.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");

        var plusTxt = new TextBlock
        {
            Text = "+",
            FontSize = 30,
            FontWeight = FontWeights.Light,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        plusTxt.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        plusBox.Child = plusTxt;

        stack.Children.Add(plusBox);
        card.Child = stack;

        card.MouseEnter += (_, _) =>
        {
            card.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            card.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
        };
        card.MouseLeave += (_, _) =>
        {
            card.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");
            card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        };
        card.MouseLeftButtonUp += async (_, _) =>
        {
            SafeClose();
            await Task.Delay(80);
            Win32.TriggerNewVirtualDesktop();
        };

        return card;
    }

    private static WpfButton MakeSmallActionPill(string text, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");

        var b = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(11, 5, 11, 5),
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

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Opacity = 0; Hide(); Close(); } catch { }
    }
}

/// <summary>
/// Interactive Windows 11 Fluent Keyboard / Input Language switcher flyout.
/// Lists all installed keyboard layouts and switches the active app's input layout in 1 click.
/// </summary>
public class InputLanguageFlyoutWindow : TopBarFlyoutBase
{
    private readonly SystemInfoService _systemInfo;
    private readonly StackPanel _layoutsStack;

    public InputLanguageFlyoutWindow(
        SystemInfoService systemInfo,
        System.Windows.Forms.Screen screen,
        int anchorPhysX,
        int anchorPhysY,
        bool anchorAbove = false)
        : base(316, screen, anchorPhysX, anchorPhysY, anchorAbove)
    {
        _systemInfo = systemInfo;

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var title = new TextBlock
        {
            Text = "Idioma de teclado",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        header.Children.Add(title);

        var shortcutHint = new TextBlock
        {
            Text = "Win + Espacio",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        shortcutHint.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        DockPanel.SetDock(shortcutHint, Dock.Right);
        header.Children.Add(shortcutHint);
        BodyStack.Children.Add(header);

        _layoutsStack = new StackPanel();
        BodyStack.Children.Add(_layoutsStack);
        PopulateLayouts();

        BodyStack.Children.Add(MakeDivider());
        BodyStack.Children.Add(MakeFooterLink("Configuración de idioma y teclado  →", () => OpenSettingsUri("ms-settings:regionlanguage")));
    }

    private void PopulateLayouts()
    {
        _layoutsStack.Children.Clear();
        var layouts = InputLanguageService.GetInstalledLayouts();

        if (layouts.Count == 0)
        {
            var empty = new TextBlock { Text = "No se detectaron teclados instalados.", FontSize = 11.5 };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            _layoutsStack.Children.Add(empty);
            return;
        }

        foreach (var item in layouts)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 2, 0, 2),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            row.SetResourceReference(Border.BackgroundProperty, item.IsActive ? "AccentSoftBrush" : "CardBackgroundBrush");
            row.SetResourceReference(Border.BorderBrushProperty, item.IsActive ? "AccentBrush" : "PopupBorderBrush");

            var dock = new DockPanel();

            // Left accent pill + 3-letter language badge (Windows 11 style)
            var leftBadge = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };

            var activeStrip = new Border
            {
                Width = 3,
                Height = 22,
                CornerRadius = new CornerRadius(1.5),
                Margin = new Thickness(0, 0, 8, 0),
                Opacity = item.IsActive ? 1.0 : 0.0
            };
            activeStrip.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            leftBadge.Children.Add(activeStrip);

            var codeStack = new StackPanel { Width = 34, VerticalAlignment = VerticalAlignment.Center };
            var codeTb = new TextBlock
            {
                Text = item.ShortCode,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center
            };
            codeTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            codeStack.Children.Add(codeTb);

            if (!string.IsNullOrEmpty(item.SubCode))
            {
                var subCodeTb = new TextBlock
                {
                    Text = item.SubCode,
                    FontSize = 9,
                    FontWeight = FontWeights.Medium,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center
                };
                subCodeTb.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
                codeStack.Children.Add(subCodeTb);
            }

            leftBadge.Children.Add(codeStack);
            DockPanel.SetDock(leftBadge, Dock.Left);
            dock.Children.Add(leftBadge);

            if (item.IsActive)
            {
                var check = new TextBlock
                {
                    Text = "✓",
                    FontSize = 12.5,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 2, 0)
                };
                check.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                DockPanel.SetDock(check, Dock.Right);
                dock.Children.Add(check);
            }

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var langTb = new TextBlock
            {
                Text = item.LanguageName,
                FontSize = 12.5,
                FontWeight = item.IsActive ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            langTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            textStack.Children.Add(langTb);

            var layoutTb = new TextBlock
            {
                Text = item.LayoutName,
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0)
            };
            layoutTb.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            textStack.Children.Add(layoutTb);

            dock.Children.Add(textStack);
            row.Child = dock;

            row.MouseEnter += (_, _) =>
            {
                if (!item.IsActive) row.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
            };
            row.MouseLeave += (_, _) =>
            {
                row.SetResourceReference(Border.BackgroundProperty, item.IsActive ? "AccentSoftBrush" : "CardBackgroundBrush");
            };

            IntPtr targetHkl = item.Hkl;
            row.MouseLeftButtonUp += (_, _) =>
            {
                SafeClose();
                InputLanguageService.SwitchToLayout(targetHkl);
                _ = Task.Delay(120).ContinueWith(_ => _systemInfo.Poll(forceAll: false));
            };

            _layoutsStack.Children.Add(row);
        }
    }
}

/// <summary>
/// Sleek Windows 11 Fluent Hardware Performance Flyout (CPU, RAM, GPU + live sparklines & Network throughput).
/// </summary>
public class SystemStatsFlyoutWindow : TopBarFlyoutBase
{
    private readonly HardwareStatsService _statsService;

    private readonly TextBlock _cpuPctText;
    private readonly TextBlock _cpuSubText;
    private readonly Border _cpuBarFill;
    private readonly System.Windows.Shapes.Polyline _cpuSparkline;

    private readonly TextBlock _ramPctText;
    private readonly TextBlock _ramSubText;
    private readonly Border _ramBarFill;
    private readonly System.Windows.Shapes.Polyline _ramSparkline;

    private readonly TextBlock _gpuPctText;
    private readonly TextBlock _gpuSubText;
    private readonly Border _gpuBarFill;
    private readonly System.Windows.Shapes.Polyline _gpuSparkline;

    private readonly TextBlock _netDownText;
    private readonly TextBlock _netUpText;

    private const double SparkWidth = 266;
    private const double SparkHeight = 28;
    private const double BarMaxWidth = 266;

    public SystemStatsFlyoutWindow(
        HardwareStatsService statsService,
        System.Windows.Forms.Screen screen,
        int anchorPhysX,
        int anchorPhysY,
        bool anchorAbove = true)
        : base(336, screen, anchorPhysX, anchorPhysY, anchorAbove, alignCenterX: true)
    {
        _statsService = statsService;
        _statsService.ForceActive = true;

        // Header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var title = new TextBlock
        {
            Text = "Rendimiento del sistema",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        header.Children.Add(title);

        var liveBadge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        liveBadge.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        var liveTxt = new TextBlock { Text = "En vivo", FontSize = 10, FontWeight = FontWeights.SemiBold };
        liveTxt.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        liveBadge.Child = liveTxt;
        DockPanel.SetDock(liveBadge, Dock.Right);
        header.Children.Add(liveBadge);
        BodyStack.Children.Add(header);

        // CPU Card
        var (cpuCard, cpuPct, cpuSub, cpuBar, cpuSpark) = BuildMetricCard("Procesador (CPU)", "#60CDFF");
        _cpuPctText = cpuPct;
        _cpuSubText = cpuSub;
        _cpuBarFill = cpuBar;
        _cpuSparkline = cpuSpark;
        BodyStack.Children.Add(cpuCard);

        // RAM Card
        var (ramCard, ramPct, ramSub, ramBar, ramSpark) = BuildMetricCard("Memoria (RAM)", "#A78BFA");
        _ramPctText = ramPct;
        _ramSubText = ramSub;
        _ramBarFill = ramBar;
        _ramSparkline = ramSpark;
        BodyStack.Children.Add(ramCard);

        // GPU Card
        var (gpuCard, gpuPct, gpuSub, gpuBar, gpuSpark) = BuildMetricCard("Gráficos (GPU)", "#34D399");
        _gpuPctText = gpuPct;
        _gpuSubText = gpuSub;
        _gpuBarFill = gpuBar;
        _gpuSparkline = gpuSpark;
        BodyStack.Children.Add(gpuCard);

        // Network Throughput Compact Card
        var netCard = new Border
        {
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 0, 0, 2),
            BorderThickness = new Thickness(1)
        };
        netCard.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        netCard.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        var netGrid = new Grid();
        netGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        netGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        netGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var downStack = new StackPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        var downLbl = new TextBlock { Text = "↓ Descarga", FontSize = 10.5, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        downLbl.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        _netDownText = new TextBlock { Text = "0 KB/s", FontSize = 12.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        _netDownText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        downStack.Children.Add(downLbl);
        downStack.Children.Add(_netDownText);
        Grid.SetColumn(downStack, 0);
        netGrid.Children.Add(downStack);

        var netSep = new Border { Width = 1, Height = 24, VerticalAlignment = VerticalAlignment.Center };
        netSep.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetColumn(netSep, 1);
        netGrid.Children.Add(netSep);

        var upStack = new StackPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        var upLbl = new TextBlock { Text = "↑ Subida", FontSize = 10.5, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        upLbl.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        _netUpText = new TextBlock { Text = "0 KB/s", FontSize = 12.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        _netUpText.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        upStack.Children.Add(upLbl);
        upStack.Children.Add(_netUpText);
        Grid.SetColumn(upStack, 2);
        netGrid.Children.Add(upStack);

        netCard.Child = netGrid;
        BodyStack.Children.Add(netCard);

        BodyStack.Children.Add(MakeDivider());
        BodyStack.Children.Add(MakeFooterLink("Abrir Administrador de tareas  →", () => OpenSettingsUri("taskmgr.exe")));
        BodyStack.Children.Add(MakeFooterLink("Abrir Monitor de recursos  →", () => OpenSettingsUri("resmon.exe")));

        _statsService.StatsUpdated += OnStatsUpdated;
        Closed += (_, _) =>
        {
            _statsService.StatsUpdated -= OnStatsUpdated;
            _statsService.ForceActive = false;
        };

        ApplySnapshot(_statsService.Current);
        _ = _statsService.PollAsync();
    }

    private void OnStatsUpdated(HardwareStatsSnapshot snap)
    {
        Dispatcher.BeginInvoke(() => ApplySnapshot(snap));
    }

    private void ApplySnapshot(HardwareStatsSnapshot s)
    {
        _cpuPctText.Text = $"{s.CpuPercent}%";
        _cpuSubText.Text = $"{s.CpuName} · {s.LogicalCores} hilos";
        UpdateBar(_cpuBarFill, s.CpuPercent, "#60CDFF");
        UpdateSparkline(_cpuSparkline, s.CpuHistory);

        _ramPctText.Text = $"{s.RamPercent}%";
        double availGb = Math.Max(0, s.RamTotalGb - s.RamUsedGb);
        _ramSubText.Text = s.RamTotalGb > 0
            ? $"{s.RamUsedGb:0.1} / {s.RamTotalGb:0.1} GB  (Libre: {availGb:0.1} GB)"
            : "Leyendo memoria...";
        UpdateBar(_ramBarFill, s.RamPercent, "#A78BFA");
        UpdateSparkline(_ramSparkline, s.RamHistory);

        _gpuPctText.Text = s.HasGpuData ? $"{s.GpuPercent}%" : "—";
        _gpuSubText.Text = string.IsNullOrWhiteSpace(s.GpuName) ? "Motor 3D" : s.GpuName;
        UpdateBar(_gpuBarFill, s.GpuPercent, "#34D399");
        UpdateSparkline(_gpuSparkline, s.GpuHistory);

        _netDownText.Text = HardwareStatsService.FormatSpeed(s.NetDownBytesPerSec);
        _netUpText.Text = HardwareStatsService.FormatSpeed(s.NetUpBytesPerSec);
    }

    private static void UpdateBar(Border fill, int pct, string normalHex)
    {
        fill.Width = Math.Max(4, BarMaxWidth * Math.Clamp(pct, 0, 100) / 100.0);
        if (pct >= 85)
            fill.SetResourceReference(Border.BackgroundProperty, "DangerBrush");
        else if (pct >= 65)
            fill.Background = new SolidColorBrush(WpfColor.FromRgb(0xFB, 0xBF, 0x24));
        else
            fill.Background = new SolidColorBrush((WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(normalHex));
    }

    private static void UpdateSparkline(System.Windows.Shapes.Polyline line, double[] history)
    {
        var pts = new PointCollection();
        if (history is null || history.Length == 0)
        {
            line.Points = pts;
            return;
        }

        int n = history.Length;
        double step = n > 1 ? SparkWidth / (n - 1) : SparkWidth;
        for (int i = 0; i < n; i++)
        {
            double x = i * step;
            double y = SparkHeight - (Math.Clamp(history[i], 0, 100) / 100.0 * (SparkHeight - 4)) - 2;
            pts.Add(new System.Windows.Point(x, y));
        }
        line.Points = pts;
    }

    private static (Border Card, TextBlock Pct, TextBlock Sub, Border BarFill, System.Windows.Shapes.Polyline Spark) BuildMetricCard(string label, string strokeHex)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(11, 9, 11, 9),
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(1)
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "PopupBorderBrush");

        var stack = new StackPanel();

        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        var pctTb = new TextBlock
        {
            Text = "0%",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        pctTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        DockPanel.SetDock(pctTb, Dock.Right);
        topRow.Children.Add(pctTb);

        var lblTb = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        lblTb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
        topRow.Children.Add(lblTb);
        stack.Children.Add(topRow);

        var subTb = new TextBlock
        {
            Text = "Midiendo...",
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 6)
        };
        subTb.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        stack.Children.Add(subTb);

        var barTrack = new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Margin = new Thickness(0, 0, 0, 6)
        };
        barTrack.SetResourceReference(Border.BackgroundProperty, "SliderTrackBrush");
        var barFill = new Border
        {
            Height = 5,
            Width = 6,
            CornerRadius = new CornerRadius(2.5),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Background = new SolidColorBrush((WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(strokeHex))
        };
        barTrack.Child = barFill;
        stack.Children.Add(barTrack);

        var sparkCanvas = new Canvas { Width = SparkWidth, Height = SparkHeight, ClipToBounds = true };
        var spark = new System.Windows.Shapes.Polyline
        {
            Stroke = new SolidColorBrush((WpfColor)System.Windows.Media.ColorConverter.ConvertFromString(strokeHex)),
            StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Opacity = 0.88
        };
        sparkCanvas.Children.Add(spark);
        stack.Children.Add(sparkCanvas);

        card.Child = stack;
        return (card, pctTb, subTb, barFill, spark);
    }
}

