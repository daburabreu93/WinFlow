using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using MacBar.Models;
using MacBar.Native;
using MacBar.Services;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;

namespace MacBar.Views;

/// <summary>
/// Invisible lightweight AppBar spacer that reserves bottom screen space (ABE_BOTTOM)
/// so maximized windows and the Windows 11 Start Menu sit cleanly above the Dock.
/// </summary>
internal sealed class BottomAppBarSpacer : Window
{
    private readonly System.Windows.Forms.Screen _targetScreen;
    private readonly int _monitorIndex;
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private bool _registered;
    private uint _callbackMsg;
    private double _reservedHeightDip;

    public BottomAppBarSpacer(System.Windows.Forms.Screen targetScreen, double reservedHeightDip, int monitorIndex)
    {
        _targetScreen = targetScreen;
        _reservedHeightDip = reservedHeightDip;
        _monitorIndex = monitorIndex;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        Opacity = 0;
        ShowInTaskbar = false;
        IsHitTestVisible = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 1;
        Height = 1;
        Left = -10000;
        Top = -10000;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeToolWindow(_hwnd);
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WndProc);
            Register();
        };

        Closing += (_, _) =>
        {
            Unregister();
            _hwndSource?.RemoveHook(WndProc);
        };
    }

    public void UpdateReservedHeight(double heightDip)
    {
        _reservedHeightDip = heightDip;
        if (_registered) UpdatePosition();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_registered && msg == (int)_callbackMsg && wParam.ToInt32() == Win32.ABN_POSCHANGED)
        {
            UpdatePosition();
        }
        return IntPtr.Zero;
    }

    private void Register()
    {
        if (_registered || _hwnd == IntPtr.Zero) return;
        _callbackMsg = Win32.WM_APP + 201 + (uint)_monitorIndex;
        var abd = new Win32.APPBARDATA
        {
            cbSize = Marshal.SizeOf<Win32.APPBARDATA>(),
            hWnd = _hwnd,
            uCallbackMessage = _callbackMsg
        };
        if (Win32.SHAppBarMessage(Win32.ABM_NEW, ref abd) != 0)
        {
            _registered = true;
            UpdatePosition();
        }
    }

    private void UpdatePosition()
    {
        if (!_registered || _hwnd == IntPtr.Zero) return;

        var (_, sy) = Win32.GetScreenDpiScale(_targetScreen);
        int heightPx = (int)Math.Round(_reservedHeightDip * sy);

        var abd = new Win32.APPBARDATA
        {
            cbSize = Marshal.SizeOf<Win32.APPBARDATA>(),
            hWnd = _hwnd,
            uEdge = Win32.ABE_BOTTOM,
            rc = new Win32.RECT
            {
                Left = _targetScreen.Bounds.Left,
                Top = _targetScreen.Bounds.Bottom - heightPx,
                Right = _targetScreen.Bounds.Right,
                Bottom = _targetScreen.Bounds.Bottom
            }
        };

        // ABM_QUERYPOS adjusts abd.rc.Bottom to sit on top of any existing bottom AppBar
        // (such as the hidden native Windows taskbar). Only reserve the remaining delta up to our Dock top!
        Win32.SHAppBarMessage(Win32.ABM_QUERYPOS, ref abd);
        int desiredTopPx = _targetScreen.Bounds.Bottom - heightPx;
        abd.rc.Top = desiredTopPx < abd.rc.Bottom ? desiredTopPx : abd.rc.Bottom;
        Win32.SHAppBarMessage(Win32.ABM_SETPOS, ref abd);
    }

    public void Unregister()
    {
        if (!_registered || _hwnd == IntPtr.Zero) return;
        var abd = new Win32.APPBARDATA
        {
            cbSize = Marshal.SizeOf<Win32.APPBARDATA>(),
            hWnd = _hwnd
        };
        Win32.SHAppBarMessage(Win32.ABM_REMOVE, ref abd);
        _registered = false;
    }
}

public partial class DockWindow : Window
{
    private sealed class DockSlot
    {
        public required DockItem Item { get; init; }
        public required Grid Container { get; init; }
        public required FrameworkElement IconHost { get; init; }
        public required ScaleTransform ScaleTransform { get; init; }
        public required ScaleTransform PulseTransform { get; init; }
        public required Border GlowBackdrop { get; init; }
        public required TranslateTransform LiftTransform { get; init; }
        public required TranslateTransform BounceTransform { get; init; }
        public required TranslateTransform DragTransform { get; init; }
        public double RestingOffsetFromCenter { get; set; }
        public double CurrentScale { get; set; } = 1.0;
        public double TargetScale { get; set; } = 1.0;
    }

    private const int HOTKEY_TOGGLE_TASKBAR = 9001;
    private const int HOTKEY_SPOTLIGHT = 9002;

    private readonly AppConfigService _configService;
    private readonly ThemeService _themeService;
    private readonly TaskbarService _taskbarService;
    private readonly WindowTrackerService _windowTracker;
    private readonly SystemInfoService _systemInfo;
    private readonly HardwareStatsService _hardwareStats;
    private readonly System.Windows.Forms.Screen _targetScreen;
    private readonly int _monitorIndex;
    private readonly bool _isPrimaryMonitor;
    private readonly DispatcherTimer _autoHidePollTimer;
    private readonly DispatcherTimer _previewOpenTimer;
    private readonly DispatcherTimer _previewCloseTimer;

    private readonly List<DockSlot> _slots = [];
    private BottomAppBarSpacer? _bottomAppBar;
    private WindowPreviewPopup? _previewPopup;
    private Window? _activeIslandFlyout;
    private DockSlot? _pendingPreviewSlot;
    private DockSlot? _dragCandidate;
    private DockSlot? _draggingSlot;
    private double _dragStartX;
    private double _dragAnchorX;
    private string _lastSignature = "";
    private bool _isPointerInDock;
    private double _pointerXInRoot;
    private DockSlot? _hoveredSlot;
    private double _tooltipCurrentX;
    private bool _tooltipHasPosition;
    private bool _isAutoHidden;
    private bool _isRenderLoopActive;
    private bool _fullscreenSuppressed;
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;

    public System.Windows.Forms.Screen TargetScreen => _targetScreen;
    public bool IsFullscreenSuppressed => _fullscreenSuppressed;

    public event Action? SettingsRequested;
    public event Action? AppLauncherRequested;
    public event Action? SpotlightRequested;
    public event Action<System.Windows.Forms.Screen, int, int, bool>? ControlCenterRequested;

    public DockWindow(
        AppConfigService configService,
        ThemeService themeService,
        TaskbarService taskbarService,
        WindowTrackerService windowTracker,
        SystemInfoService systemInfo,
        HardwareStatsService hardwareStats,
        System.Windows.Forms.Screen? targetScreen = null,
        int monitorIndex = 0)
    {
        InitializeComponent();

        _configService = configService;
        _themeService = themeService;
        _taskbarService = taskbarService;
        _windowTracker = windowTracker;
        _systemInfo = systemInfo;
        _hardwareStats = hardwareStats;
        _targetScreen = targetScreen ?? System.Windows.Forms.Screen.PrimaryScreen!;
        _monitorIndex = monitorIndex;
        _isPrimaryMonitor = _targetScreen.Primary;

        PositionWindow();

        _windowTracker.DockItemsChanged += OnDockItemsChanged;
        _windowTracker.ActiveWindowChanged += OnActiveWindowChanged;
        _systemInfo.StatusUpdated += OnSystemStatusUpdated;
        _hardwareStats.StatsUpdated += OnHardwareStatsUpdated;
        _configService.ConfigChanged += OnConfigChanged;

        _autoHidePollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _autoHidePollTimer.Tick += AutoHidePollTimer_Tick;

        _previewOpenTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(240)
        };
        _previewOpenTimer.Tick += (_, _) =>
        {
            _previewOpenTimer.Stop();
            if (_isPointerInDock && _pendingPreviewSlot is not null && _pendingPreviewSlot.Item.Windows.Count > 1)
            {
                ShowWindowPreview(_pendingPreviewSlot);
            }
        };

        _previewCloseTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(320)
        };
        _previewCloseTimer.Tick += (_, _) =>
        {
            _previewCloseTimer.Stop();
            if (_previewPopup is not null && !_previewPopup.IsPointerOverPopup &&
                (!_isPointerInDock || _hoveredSlot?.Item.Id != _previewPopup.DockItemId))
            {
                CloseWindowPreview();
            }
        };

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeToolWindow(_hwnd);

            ApplyPhysicalBounds();

            if (_isPrimaryMonitor)
            {
                _hwndSource = HwndSource.FromHwnd(_hwnd);
                _hwndSource?.AddHook(WndProc);

                // Global hotkeys stay active here even if the user disables the Top Bar!
                Win32.RegisterHotKey(_hwnd, HOTKEY_TOGGLE_TASKBAR, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, Win32.VK_T);
                Win32.RegisterHotKey(_hwnd, HOTKEY_SPOTLIGHT, Win32.MOD_ALT | Win32.MOD_NOREPEAT, Win32.VK_SPACE);
            }
        };

        Loaded += (_, _) =>
        {
            ApplyPhysicalBounds();
            RebuildDock(_windowTracker.CurrentDockItems);
            OnSystemStatusUpdated(_systemInfo.Current);
            OnHardwareStatsUpdated(_hardwareStats.Current);
            UpdateAutoHideMode();
        };

        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            ApplyPhysicalBounds();
            UpdateDockCollisionShift();
        });

        Closing += (_, _) =>
        {
            StopRenderLoop();
            _autoHidePollTimer.Stop();
            _previewOpenTimer.Stop();
            _previewCloseTimer.Stop();
            CloseWindowPreview();
            CloseActiveIslandFlyout();
            if (_isPrimaryMonitor && _hwnd != IntPtr.Zero)
            {
                Win32.UnregisterHotKey(_hwnd, HOTKEY_TOGGLE_TASKBAR);
                Win32.UnregisterHotKey(_hwnd, HOTKEY_SPOTLIGHT);
            }
            _hwndSource?.RemoveHook(WndProc);
            _windowTracker.DockItemsChanged -= OnDockItemsChanged;
            _windowTracker.ActiveWindowChanged -= OnActiveWindowChanged;
            _systemInfo.StatusUpdated -= OnSystemStatusUpdated;
            _hardwareStats.StatsUpdated -= OnHardwareStatsUpdated;
            _configService.ConfigChanged -= OnConfigChanged;
            ReleaseBottomAppBar();
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HOTKEY_TOGGLE_TASKBAR)
            {
                _taskbarService.ToggleTaskbar();
                _configService.Config.HideWindowsTaskbar = _taskbarService.IsTaskbarHidden;
                _configService.Save();
                handled = true;
            }
            else if (id == HOTKEY_SPOTLIGHT)
            {
                SpotlightRequested?.Invoke();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private double GetReservedBottomHeightDip()
    {
        double baseSize = Math.Clamp(_configService.Config.DockIconSize, 34, 68);
        // Fluent bar height (baseSize + 18) + 6px bottom margin + 2px hairline gap
        return baseSize + 26;
    }

    private void EnsureBottomAppBar()
    {
        // SHAppBarMessage only supports the primary monitor; secondary monitors stay cleanly positioned via SetWindowPos.
        if (!_isPrimaryMonitor) return;

        double reserve = GetReservedBottomHeightDip();
        if (_bottomAppBar is null)
        {
            _bottomAppBar = new BottomAppBarSpacer(_targetScreen, reserve, _monitorIndex);
            _bottomAppBar.Show();
        }
        else
        {
            _bottomAppBar.UpdateReservedHeight(reserve);
        }
    }

    private void ApplyPhysicalBounds()
    {
        if (_hwnd == IntPtr.Zero || _fullscreenSuppressed) return;
        var (_, sy) = Win32.GetScreenDpiScale(_targetScreen);
        int dockWinHeightPx = (int)Math.Round(124 * sy);
        Win32.SetWindowPos(
            _hwnd,
            Win32.HWND_TOPMOST,
            _targetScreen.Bounds.Left,
            _targetScreen.Bounds.Bottom - dockWinHeightPx,
            _targetScreen.Bounds.Width,
            dockWinHeightPx,
            Win32.SWP_NOACTIVATE);
    }

    public void SetFullscreenSuppressed(bool suppressed)
    {
        if (_fullscreenSuppressed == suppressed) return;
        _fullscreenSuppressed = suppressed;
        if (_hwnd == IntPtr.Zero) return;

        if (suppressed)
        {
            CloseWindowPreview();
            CloseActiveIslandFlyout();
            HoverTooltip.Visibility = Visibility.Collapsed;
            StopRenderLoop();
            Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        }
        else
        {
            Win32.ShowWindow(_hwnd, Win32.SW_SHOWNOACTIVATE);
            ApplyPhysicalBounds();
        }
    }

    private void ReleaseBottomAppBar()
    {
        if (_bottomAppBar is not null)
        {
            try
            {
                _bottomAppBar.Unregister();
                _bottomAppBar.Close();
            }
            catch { }
            _bottomAppBar = null;
        }
    }

    private void PositionWindow()
    {
        var (sx, sy) = Win32.GetScreenDpiScale(_targetScreen);
        Width = _targetScreen.Bounds.Width / sx;
        Height = 124;
        Left = _targetScreen.Bounds.Left / sx;
        Top = _targetScreen.Bounds.Bottom / sy - Height;
    }

    internal static void TriggerStartMenuOnScreen(System.Windows.Forms.Screen screen, IntPtr sourceHwnd)
    {
        if (screen.Primary)
        {
            Win32.TriggerStartMenu();
            return;
        }

        // On Windows 11, VK_LWIN always opens the Start Menu on the primary monitor.
        // To open Windows 11's native Start Menu directly on a secondary monitor at its exact native DPI
        // and reserved WorkArea, invoke the hidden Shell_SecondaryTrayWnd's XAML "StartButton" via UI Automation
        // while keeping it 100% transparent (WS_EX_LAYERED alpha=0) so the user never sees a single pixel of the native taskbar!
        _ = Task.Run(() =>
        {
            IntPtr secTray = FindSecondaryTrayForScreen(screen);
            if (secTray == IntPtr.Zero)
            {
                Win32.TriggerStartMenu();
                return;
            }

            bool wasHidden = !Win32.IsWindowVisible(secTray);
            IntPtr origEx = IntPtr.Zero;
            bool toggled = false;

            TaskbarService.SuppressTaskbarGuard = true;
            try
            {
                if (wasHidden)
                {
                    origEx = Win32.GetWindowLongPtr(secTray, Win32.GWL_EXSTYLE);
                    Win32.SetWindowLongPtr(secTray, Win32.GWL_EXSTYLE, new IntPtr(origEx.ToInt64() | Win32.WS_EX_LAYERED));
                    Win32.SetLayeredWindowAttributes(secTray, 0, 0, Win32.LWA_ALPHA);
                    Win32.ShowWindow(secTray, Win32.SW_SHOWNA);
                    Thread.Sleep(55);
                }

                var trayEl = System.Windows.Automation.AutomationElement.FromHandle(secTray);
                if (trayEl is not null)
                {
                    var cond = new System.Windows.Automation.PropertyCondition(
                        System.Windows.Automation.AutomationElement.AutomationIdProperty,
                        "StartButton");
                    var startBtn = trayEl.FindFirst(System.Windows.Automation.TreeScope.Descendants, cond);
                    if (startBtn is not null)
                    {
                        if (startBtn.TryGetCurrentPattern(System.Windows.Automation.TogglePattern.Pattern, out object? toggleObj) &&
                            toggleObj is System.Windows.Automation.TogglePattern togglePat)
                        {
                            togglePat.Toggle();
                            toggled = true;
                        }
                        else if (startBtn.TryGetCurrentPattern(System.Windows.Automation.InvokePattern.Pattern, out object? invokeObj) &&
                                 invokeObj is System.Windows.Automation.InvokePattern invokePat)
                        {
                            invokePat.Invoke();
                            toggled = true;
                        }
                    }
                }

                if (wasHidden)
                    Thread.Sleep(90);
            }
            catch { }
            finally
            {
                if (wasHidden)
                {
                    try
                    {
                        Win32.ShowWindow(secTray, Win32.SW_HIDE);
                        Win32.SetLayeredWindowAttributes(secTray, 0, 255, Win32.LWA_ALPHA);
                        Win32.SetWindowLongPtr(secTray, Win32.GWL_EXSTYLE, origEx);
                    }
                    catch { }
                }
                TaskbarService.SuppressTaskbarGuard = false;
            }

            if (!toggled)
                Win32.TriggerStartMenu();
        });
    }

    private static IntPtr FindSecondaryTrayForScreen(System.Windows.Forms.Screen screen)
    {
        IntPtr sec = IntPtr.Zero;
        while ((sec = Win32.FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
        {
            if (Win32.GetWindowRect(sec, out var r))
            {
                int midX = (r.Left + r.Right) / 2;
                int midY = (r.Top + r.Bottom) / 2;
                if (midX >= screen.Bounds.Left - 8 && midX <= screen.Bounds.Right + 8 &&
                    midY >= screen.Bounds.Top - 8 && midY <= screen.Bounds.Bottom + 8)
                {
                    return sec;
                }
            }
        }
        return IntPtr.Zero;
    }

    private void OnActiveWindowChanged(ActiveWindowInfo info)
    {
        // Primary & secondary WorkAreas are reserved cleanly via SHAppBarMessage / silent SPI_SETWORKAREA,
        // so Windows 11 natively positions Start Menu above the Dock on every monitor without needing CoreWindow hacks.
    }

    private void OnConfigChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _lastSignature = "";
            RebuildDock(_windowTracker.CurrentDockItems);
            UpdateAutoHideMode();
        });
    }

    private void OnDockItemsChanged(List<DockItem> items)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_draggingSlot is not null) return; // Don't interrupt active drag-and-drop!
            string sig = ComputeSignature(items);
            if (sig == _lastSignature) return;
            _lastSignature = sig;
            RebuildDock(items);
        });
    }

    private static string ComputeSignature(List<DockItem> items)
    {
        return string.Join("|", items.Select(i =>
            $"{i.Kind}:{i.Id}:{i.Name}:{i.IsPinned}:{i.IsRunning}:{i.IsActive}:{i.Windows.Count}:{i.Windows.FindIndex(w => w.IsActive)}:{i.RecycleBinItemCount > 0}"));
    }

    private void RebuildDock(List<DockItem> items)
    {
        DockItemsPanel.Children.Clear();
        _slots.Clear();
        _hoveredSlot = null;
        _tooltipHasPosition = false;
        HoverTooltip.Visibility = Visibility.Collapsed;

        double baseSize = Math.Clamp(_configService.Config.DockIconSize, 34, 68);
        double slotRestWidth = baseSize + 12;
        double sepWidth = 15;

        // Apply Windows 11 Fluent corner radius & optically balanced bar height (~10px top / ~10px bottom around icons)
        double radius = Math.Clamp(_configService.Config.DockCornerRadius, 4, 22);
        DockGlassBackdrop.CornerRadius = new CornerRadius(radius);
        DockInnerRim.CornerRadius = new CornerRadius(Math.Max(2, radius - 1));
        DockGlassBackdrop.Height = baseSize + 18;

        // Match the Bottom-Right Status Island's exact height, radius & visibility to the Dock!
        // Auto-hide Status Island on narrow portrait monitors (< 1220 DIP wide) so the Dock stays cleanly centered.
        var (monSx, _) = Win32.GetScreenDpiScale(_targetScreen);
        double monWidthDip = _targetScreen.Bounds.Width / monSx;
        bool hasRoomForIsland = monWidthDip >= 1220;

        StatusIslandBackdrop.CornerRadius = new CornerRadius(radius);
        StatusIslandInnerRim.CornerRadius = new CornerRadius(Math.Max(2, radius - 1));
        StatusIslandBackdrop.Height = baseSize + 18;
        BottomStatusIslandContainer.Visibility = (_configService.Config.ShowBottomStatusIsland && hasRoomForIsland)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Match the Bottom-Left Fluent Hardware Telemetry Island's exact height & radius!
        StatsIslandBackdrop.CornerRadius = new CornerRadius(radius);
        StatsIslandInnerRim.CornerRadius = new CornerRadius(Math.Max(2, radius - 1));
        StatsIslandBackdrop.Height = baseSize + 18;
        BottomStatsIslandContainer.Visibility = (_configService.Config.ShowBottomStatsWidget && hasRoomForIsland)
            ? Visibility.Visible
            : Visibility.Collapsed;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateDockCollisionShift);

        double totalRestWidth = 0;
        var entryWidths = new List<(DockItem Item, double Width)>();
        foreach (var item in items)
        {
            double w = item.Kind == DockItemKind.Separator ? sepWidth : slotRestWidth;
            entryWidths.Add((item, w));
            totalRestWidth += w;
        }

        double cursorX = -totalRestWidth / 2.0;

        foreach (var (item, w) in entryWidths)
        {
            if (item.Kind == DockItemKind.Separator)
            {
                var sep = new Border
                {
                    Width = 1,
                    Height = Math.Max(24, baseSize * 0.60),
                    Margin = new Thickness(7, 0, 7, Math.Round((baseSize + 18 - Math.Max(24, baseSize * 0.60)) / 2.0) - 2),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    SnapsToDevicePixels = true
                };
                sep.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
                DockItemsPanel.Children.Add(sep);
                cursorX += w;
                continue;
            }

            var slot = CreateDockSlot(item, baseSize, slotRestWidth);
            slot.RestingOffsetFromCenter = cursorX + w / 2.0;
            _slots.Add(slot);
            DockItemsPanel.Children.Add(slot.Container);
            cursorX += w;
        }
    }

    private DockSlot CreateDockSlot(DockItem item, double baseSize, double slotRestWidth)
    {
        var scaleTransform = new ScaleTransform(1.0, 1.0);
        var pulseTransform = new ScaleTransform(1.0, 1.0);
        var liftTransform = new TranslateTransform(0, 0);
        var bounceTransform = new TranslateTransform(0, 0);

        var transformGroup = new TransformGroup();
        transformGroup.Children.Add(pulseTransform);
        transformGroup.Children.Add(scaleTransform);
        transformGroup.Children.Add(liftTransform);
        transformGroup.Children.Add(bounceTransform);

        FrameworkElement iconVisual = item.Kind switch
        {
            DockItemKind.StartButton => BuildWindowsStartVisual(baseSize),
            DockItemKind.AppLauncher => BuildAppLauncherVisual(baseSize),
            DockItemKind.TaskView => BuildTaskViewVisual(baseSize),
            DockItemKind.RecycleBin => BuildRecycleBinVisual(baseSize, item.RecycleBinItemCount > 0),
            _ => BuildAppIconVisual(item, baseSize)
        };

        var glowBackdrop = new Border
        {
            CornerRadius = new CornerRadius(Math.Max(6, baseSize * 0.22)),
            Margin = new Thickness(-3),
            Opacity = 0,
            IsHitTestVisible = false,
            BorderThickness = new Thickness(1.2)
        };
        glowBackdrop.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        glowBackdrop.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");

        // Drop shadow lives directly on the scaled iconVisual so it ALWAYS matches the icon shape & size!
        var iconHost = new Grid
        {
            Width = baseSize,
            Height = baseSize,
            RenderTransformOrigin = new WpfPoint(0.5, 1.0),
            RenderTransform = transformGroup,
            ClipToBounds = false
        };
        iconHost.Children.Add(glowBackdrop);
        iconHost.Children.Add(iconVisual);

        // Multi-window indicator dots underneath icon (1 pill for single window, 2-3 dots for multi-window!)
        var indicators = BuildWindowIndicators(item);

        var stack = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            ClipToBounds = false
        };
        stack.Children.Add(iconHost);
        stack.Children.Add(indicators);

        var dragTransform = new TranslateTransform(0, 0);
        var container = new Grid
        {
            Width = slotRestWidth,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = WpfBrushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand,
            ClipToBounds = false,
            RenderTransform = dragTransform
        };
        container.Children.Add(stack);

        var slot = new DockSlot
        {
            Item = item,
            Container = container,
            IconHost = iconHost,
            ScaleTransform = scaleTransform,
            PulseTransform = pulseTransform,
            GlowBackdrop = glowBackdrop,
            LiftTransform = liftTransform,
            BounceTransform = bounceTransform,
            DragTransform = dragTransform
        };

        container.MouseLeftButtonDown += (_, e) =>
        {
            if (item.Kind == DockItemKind.App && item.IsPinned)
            {
                _dragCandidate = slot;
                _dragStartX = e.GetPosition(RootGrid).X;
                _dragAnchorX = _dragStartX;
            }
        };

        container.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            if (_dragCandidate != slot && _draggingSlot != slot) return;

            double curX = e.GetPosition(RootGrid).X;
            if (_draggingSlot is null && Math.Abs(curX - _dragStartX) > 6)
            {
                _draggingSlot = slot;
                StartRenderLoop();
                CloseWindowPreview();
                HoverTooltip.Visibility = Visibility.Collapsed;
                System.Windows.Controls.Panel.SetZIndex(container, 100);
                container.Opacity = 0.92;
                container.CaptureMouse();
            }

            if (_draggingSlot == slot)
            {
                slot.DragTransform.X = curX - _dragAnchorX;
                TrySwapDraggedSlot(slot, curX);
            }
        };

        container.LostMouseCapture += (_, _) =>
        {
            if (_draggingSlot == slot)
                FinishDrag(slot, saveOrder: true);
        };

        container.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (_draggingSlot == slot)
            {
                FinishDrag(slot, saveOrder: true);
                return;
            }
            _dragCandidate = null;

            if (item.Kind == DockItemKind.StartButton)
            {
                CloseWindowPreview();
                TriggerStartMenuOnScreen(_targetScreen, _hwnd);
                return;
            }

            if (item.Kind == DockItemKind.AppLauncher)
            {
                CloseWindowPreview();
                AppLauncherRequested?.Invoke();
                return;
            }

            if (item.Kind == DockItemKind.TaskView)
            {
                CloseWindowPreview();
                ToggleDesktopsFlyout(slot);
                return;
            }

            if (item.Kind == DockItemKind.App && item.Windows.Count > 1)
            {
                if (_previewPopup is not null && _previewPopup.DockItemId == item.Id && _previewPopup.IsLoaded)
                    CloseWindowPreview();
                else
                    ShowWindowPreview(slot);
                return;
            }

            CloseWindowPreview();
            if (item.Kind == DockItemKind.App && !item.IsRunning)
                PlayBounceAnimation(slot);
            WindowTrackerService.ActivateOrToggleItem(item);
        };

        container.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            CloseWindowPreview();
            ShowDockContextMenu(slot);
        };

        if (item.Kind == DockItemKind.TaskView)
        {
            container.MouseWheel += (_, e) =>
            {
                e.Handled = true;
                Win32.TriggerSwitchVirtualDesktop(next: e.Delta < 0);
            };
        }

        return slot;
    }

    private static FrameworkElement BuildWindowIndicators(DockItem item)
    {
        var panel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Height = 3.5,
            Margin = new Thickness(0, 3, 0, 0)
        };

        if (!item.IsRunning)
            return panel;

        int count = Math.Max(1, item.Windows.Count);
        if (count == 1)
        {
            var pill = new Border
            {
                Width = item.IsActive ? 14 : 5,
                Height = 3.2,
                CornerRadius = new CornerRadius(1.6),
                Opacity = item.IsActive ? 1.0 : 0.75
            };
            pill.SetResourceReference(Border.BackgroundProperty, item.IsActive ? "AccentBrush" : "ActiveDotBrush");
            panel.Children.Add(pill);
            return panel;
        }

        // Multiple windows open: render 2 or 3 crisp dots (highlighting whichever window is currently active!)
        int dotsToShow = Math.Min(count, 3);
        int activeIdx = item.Windows.FindIndex(w => w.IsActive);
        int highlightDot = activeIdx >= 0 ? Math.Min(activeIdx, dotsToShow - 1) : -1;

        for (int i = 0; i < dotsToShow; i++)
        {
            bool isThisActive = i == highlightDot;
            var dot = new Border
            {
                Width = isThisActive ? 9 : 4.0,
                Height = 3.2,
                CornerRadius = new CornerRadius(1.6),
                Margin = new Thickness(1.5, 0, 1.5, 0),
                Opacity = isThisActive ? 1.0 : 0.78
            };
            dot.SetResourceReference(Border.BackgroundProperty, isThisActive ? "AccentBrush" : "ActiveDotBrush");
            panel.Children.Add(dot);
        }

        return panel;
    }

    private void ShowWindowPreview(DockSlot slot)
    {
        if (slot.Item.Windows.Count <= 1) return;

        _previewOpenTimer.Stop();
        _previewCloseTimer.Stop();

        if (_previewPopup is not null && _previewPopup.DockItemId == slot.Item.Id && _previewPopup.IsLoaded)
            return;

        CloseWindowPreview();
        HoverTooltip.Visibility = Visibility.Collapsed;

        var centerScreen = slot.IconHost.PointToScreen(new WpfPoint(slot.IconHost.ActualWidth / 2.0, 0));

        var popup = new WindowPreviewPopup(slot.Item, _themeService, _targetScreen, (int)Math.Round(centerScreen.X), GetIslandTopPhysY());
        popup.PointerLeftPopup += () =>
        {
            _previewCloseTimer.Stop();
            _previewCloseTimer.Start();
        };
        popup.Closed += (_, _) =>
        {
            if (_previewPopup == popup) _previewPopup = null;
        };

        _previewPopup = popup;
        popup.Show();
    }

    private void CloseWindowPreview()
    {
        _previewOpenTimer.Stop();
        _previewCloseTimer.Stop();
        if (_previewPopup is not null)
        {
            var p = _previewPopup;
            _previewPopup = null;
            p.SafeClose();
        }
    }

    private void TrySwapDraggedSlot(DockSlot dragged, double curX)
    {
        var pinnedSlots = _slots.Where(s => s.Item.Kind == DockItemKind.App && s.Item.IsPinned).ToList();
        int pinnedIdx = pinnedSlots.IndexOf(dragged);
        if (pinnedIdx < 0) return;

        double dockCenterX = RootGrid.ActualWidth / 2.0 + DockShiftTransform.X;
        int swapWithPinnedIdx = -1;

        if (pinnedIdx > 0 && curX < dockCenterX + pinnedSlots[pinnedIdx - 1].RestingOffsetFromCenter + 4)
            swapWithPinnedIdx = pinnedIdx - 1;
        else if (pinnedIdx < pinnedSlots.Count - 1 && curX > dockCenterX + pinnedSlots[pinnedIdx + 1].RestingOffsetFromCenter - 4)
            swapWithPinnedIdx = pinnedIdx + 1;

        if (swapWithPinnedIdx < 0) return;

        var neighbor = pinnedSlots[swapWithPinnedIdx];
        int slotIdxA = _slots.IndexOf(dragged);
        int slotIdxB = _slots.IndexOf(neighbor);
        int childIdxA = DockItemsPanel.Children.IndexOf(dragged.Container);
        int childIdxB = DockItemsPanel.Children.IndexOf(neighbor.Container);
        if (slotIdxA < 0 || slotIdxB < 0 || childIdxA < 0 || childIdxB < 0) return;

        // 1. Update persisted config list order silently (save on mouse release)
        _configService.ReorderPinnedAppSilent(pinnedIdx, swapWithPinnedIdx);

        // 2. Swap in _slots and swap resting offsets
        (_slots[slotIdxA], _slots[slotIdxB]) = (_slots[slotIdxB], _slots[slotIdxA]);
        double oldOffset = dragged.RestingOffsetFromCenter;
        double newOffset = neighbor.RestingOffsetFromCenter;
        dragged.RestingOffsetFromCenter = newOffset;
        neighbor.RestingOffsetFromCenter = oldOffset;

        // 3. Reorder in visual StackPanel
        DockItemsPanel.Children.RemoveAt(childIdxA);
        DockItemsPanel.Children.Insert(childIdxB, dragged.Container);

        // 4. Keep dragged icon glued smoothly under cursor without jumping
        _dragAnchorX += (newOffset - oldOffset);
        dragged.DragTransform.X = curX - _dragAnchorX;
    }

    private void FinishDrag(DockSlot slot, bool saveOrder)
    {
        slot.DragTransform.X = 0;
        System.Windows.Controls.Panel.SetZIndex(slot.Container, 0);
        slot.Container.Opacity = 1.0;
        if (slot.Container.IsMouseCaptured)
            slot.Container.ReleaseMouseCapture();

        _draggingSlot = null;
        _dragCandidate = null;

        if (saveOrder)
        {
            _configService.Save();
        }
    }

    private void ToggleDesktopsFlyout(DockSlot slot)
    {
        bool wasSame = _activeIslandFlyout is DesktopsFlyoutWindow && _activeIslandFlyout.IsLoaded;
        CloseActiveIslandFlyout();
        if (wasSame) return;

        var pt = slot.IconHost.PointToScreen(new WpfPoint(slot.IconHost.ActualWidth / 2.0, 0));

        var flyout = new DesktopsFlyoutWindow(_targetScreen, (int)Math.Round(pt.X), GetIslandTopPhysY());
        flyout.Closed += (_, _) =>
        {
            if (_activeIslandFlyout == flyout) _activeIslandFlyout = null;
        };
        _activeIslandFlyout = flyout;
        flyout.Show();
        flyout.Activate();
    }

    private static FrameworkElement BuildTaskViewVisual(double size)
    {
        // Sleek Windows 11 Fluent overlapping Virtual Desktops emblem
        var canvas = new Canvas { Width = 36, Height = 36 };

        // Back desktop card
        var backCard = new Border
        {
            Width = 20,
            Height = 14,
            CornerRadius = new CornerRadius(3.5),
            Background = new SolidColorBrush(WpfColor.FromArgb(0xB8, 0x9C, 0xA8, 0xBE)),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0x70, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1)
        };
        Canvas.SetLeft(backCard, 4);
        Canvas.SetTop(backCard, 7);
        canvas.Children.Add(backCard);

        // Front active desktop card (Fluent blue gradient)
        var frontCard = new Border
        {
            Width = 21,
            Height = 15,
            CornerRadius = new CornerRadius(3.8),
            Background = new LinearGradientBrush(
                WpfColor.FromRgb(0x6C, 0xD4, 0xFF),
                WpfColor.FromRgb(0x00, 0x78, 0xD4),
                45),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0xAA, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1)
        };
        Canvas.SetLeft(frontCard, 11);
        Canvas.SetTop(frontCard, 15);
        canvas.Children.Add(frontCard);

        return new Border
        {
            Width = size * 0.90,
            Height = size * 0.90,
            CornerRadius = new CornerRadius(Math.Max(6, size * 0.17)),
            Background = new SolidColorBrush(WpfColor.FromArgb(0x1E, 0x9C, 0xA8, 0xBE)),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0x36, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = new Viewbox { Width = size * 0.72, Height = size * 0.72, Child = canvas }
        };
    }

    private static FrameworkElement BuildAppLauncherVisual(double size)
    {
        // Sleek Windows 11 Fluent 3x3 All-Apps grid in matching Fluent blue & crisp white tones
        double inner = size * 0.58;
        double tile = Math.Max(4.2, inner * 0.26);

        var grid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Rows = 3,
            Columns = 3,
            Width = inner,
            Height = inner,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var colors = new[]
        {
            WpfColor.FromRgb(0x76, 0xD7, 0xFF), WpfColor.FromRgb(0x52, 0xC2, 0xFF), WpfColor.FromRgb(0xD8, 0xEC, 0xFF),
            WpfColor.FromRgb(0x45, 0xB4, 0xFA), WpfColor.FromRgb(0x28, 0x99, 0xEE), WpfColor.FromRgb(0x76, 0xD7, 0xFF),
            WpfColor.FromRgb(0xD8, 0xEC, 0xFF), WpfColor.FromRgb(0x16, 0x82, 0xDB), WpfColor.FromRgb(0x00, 0x67, 0xC0)
        };

        foreach (var c in colors)
        {
            grid.Children.Add(new Border
            {
                Width = tile,
                Height = tile,
                CornerRadius = new CornerRadius(1.6),
                Background = new SolidColorBrush(c),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        return new Border
        {
            Width = size * 0.90,
            Height = size * 0.90,
            CornerRadius = new CornerRadius(Math.Max(6, size * 0.17)),
            Background = new LinearGradientBrush(
                WpfColor.FromArgb(0x28, 0x60, 0xCD, 0xFF),
                WpfColor.FromArgb(0x16, 0x00, 0x78, 0xD4),
                90),
            BorderBrush = new SolidColorBrush(WpfColor.FromArgb(0x48, 0x76, 0xD7, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = grid
        };
    }

    private static FrameworkElement BuildWindowsStartVisual(double size)
    {
        double pad = size * 0.14;
        double tileGridSize = size - pad * 2;
        double gap = Math.Max(2.0, tileGridSize * 0.08);
        double pane = (tileGridSize - gap) / 2.0;
        double r = Math.Max(2.0, pane * 0.16);

        var grid = new Grid
        {
            Width = tileGridSize,
            Height = tileGridSize,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(pane) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(gap) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(pane) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(pane) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(gap) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(pane) });

        var b1 = MakePane(WpfColor.FromRgb(0x6C, 0xD4, 0xFF), WpfColor.FromRgb(0x3B, 0xB2, 0xF6), new CornerRadius(r, 1, 1, 1));
        var b2 = MakePane(WpfColor.FromRgb(0x4F, 0xC1, 0xFF), WpfColor.FromRgb(0x1E, 0x96, 0xEB), new CornerRadius(1, r, 1, 1));
        var b3 = MakePane(WpfColor.FromRgb(0x3B, 0xB2, 0xF6), WpfColor.FromRgb(0x0D, 0x7D, 0xD8), new CornerRadius(1, 1, 1, r));
        var b4 = MakePane(WpfColor.FromRgb(0x1E, 0x96, 0xEB), WpfColor.FromRgb(0x00, 0x67, 0xC0), new CornerRadius(1, 1, r, 1));

        Grid.SetRow(b1, 0); Grid.SetColumn(b1, 0);
        Grid.SetRow(b2, 0); Grid.SetColumn(b2, 2);
        Grid.SetRow(b3, 2); Grid.SetColumn(b3, 0);
        Grid.SetRow(b4, 2); Grid.SetColumn(b4, 2);

        grid.Children.Add(b1);
        grid.Children.Add(b2);
        grid.Children.Add(b3);
        grid.Children.Add(b4);

        return new Border
        {
            Width = size * 0.90,
            Height = size * 0.90,
            CornerRadius = new CornerRadius(Math.Max(6, size * 0.17)),
            Background = new SolidColorBrush(WpfColor.FromArgb(0x1E, 0x60, 0xCD, 0xFF)),
            Child = grid
        };

        static Border MakePane(WpfColor c1, WpfColor c2, CornerRadius cr) => new()
        {
            CornerRadius = cr,
            Background = new LinearGradientBrush(c1, c2, 45)
        };
    }

    private static FrameworkElement BuildAppIconVisual(DockItem item, double size)
    {
        if (item.Icon is not null)
        {
            var img = new System.Windows.Controls.Image
            {
                Source = item.Icon,
                Width = size * 0.92,
                Height = size * 0.92,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = true
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }

        var border = new Border
        {
            Width = size * 0.9,
            Height = size * 0.9,
            CornerRadius = new CornerRadius(size * 0.22),
            Background = new LinearGradientBrush(
                WpfColor.FromRgb(0x3A, 0x96, 0xFF),
                WpfColor.FromRgb(0x00, 0x67, 0xC0),
                90)
        };
        string initial = string.IsNullOrWhiteSpace(item.Name) ? "?" : item.Name[..1].ToUpperInvariant();
        border.Child = new TextBlock
        {
            Text = initial,
            Foreground = WpfBrushes.White,
            FontSize = size * 0.42,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        return border;
    }

    private static FrameworkElement BuildRecycleBinVisual(double size, bool hasItems)
    {
        var canvas = new Canvas { Width = 48, Height = 48 };

        var body = new System.Windows.Shapes.Path
        {
            Fill = new LinearGradientBrush(
                WpfColor.FromArgb(0xE8, 0xD8, 0xDC, 0xE6),
                WpfColor.FromArgb(0xD8, 0x8E, 0x96, 0xA6),
                90),
            Stroke = new SolidColorBrush(WpfColor.FromArgb(0x90, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1.2,
            Data = Geometry.Parse("M11,13 L37,13 L34,42 C33.8,43.8 32.4,45 30.6,45 L17.4,45 C15.6,45 14.2,43.8 14,42 Z")
        };
        canvas.Children.Add(body);

        if (hasItems)
        {
            var p1 = new Ellipse
            {
                Width = 11,
                Height = 9,
                Fill = new SolidColorBrush(WpfColor.FromRgb(0xFA, 0xFA, 0xFC)),
                Stroke = new SolidColorBrush(WpfColor.FromRgb(0xC2, 0xC6, 0xD0)),
                StrokeThickness = 0.8
            };
            Canvas.SetLeft(p1, 14);
            Canvas.SetTop(p1, 8);
            canvas.Children.Add(p1);

            var p2 = new Ellipse
            {
                Width = 12,
                Height = 10,
                Fill = new SolidColorBrush(WpfColor.FromRgb(0xEE, 0xF2, 0xFA)),
                Stroke = new SolidColorBrush(WpfColor.FromRgb(0xBC, 0xC2, 0xCE)),
                StrokeThickness = 0.8
            };
            Canvas.SetLeft(p2, 22);
            Canvas.SetTop(p2, 7);
            canvas.Children.Add(p2);
        }

        var rim = new Ellipse
        {
            Width = 28,
            Height = 6,
            Fill = new SolidColorBrush(WpfColor.FromArgb(0xB0, 0xE6, 0xEA, 0xF2)),
            Stroke = new SolidColorBrush(WpfColor.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1
        };
        Canvas.SetLeft(rim, 10);
        Canvas.SetTop(rim, 10);
        canvas.Children.Add(rim);

        foreach (double x in new[] { 18.0, 24.0, 30.0 })
        {
            var rib = new Line
            {
                X1 = x,
                Y1 = 18,
                X2 = x + (24 - x) * 0.14,
                Y2 = 40,
                Stroke = new SolidColorBrush(WpfColor.FromArgb(0x55, 0x3A, 0x3F, 0x4C)),
                StrokeThickness = 1.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            canvas.Children.Add(rib);
        }

        return new Viewbox
        {
            Width = size * 0.92,
            Height = size * 0.92,
            Child = canvas
        };
    }

    private void DockSlideContainer_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void DockSlideContainer_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is not string[] files) return;

        foreach (string file in files)
        {
            if (string.IsNullOrWhiteSpace(file)) continue;
            string ext = System.IO.Path.GetExtension(file);
            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                string name = System.IO.Path.GetFileNameWithoutExtension(file);
                _configService.PinApp(name, file);
            }
        }
        e.Handled = true;
    }

    private void DockBlankArea_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        e.Handled = true;
        CloseWindowPreview();

        var ptScreen = PointToScreen(e.GetPosition(this));

        var entries = new List<PopupMenuEntry>
        {
            new("Administrador de tareas", () => WindowTrackerService.LaunchApp("taskmgr.exe"), "Ctrl+Shift+Esc"),
            new("Configuración de la barra de tareas", () => WindowTrackerService.LaunchApp("ms-settings:taskbar")),
            PopupMenuEntry.Separator,
            new("Mostrar escritorio", Win32.TriggerShowDesktop, "Win+D"),
            new("Ejecutar...", Win32.TriggerRunDialog, "Win+R"),
            PopupMenuEntry.Separator,
            new(_configService.Config.DockAutoHide ? "Desactivar Auto-ocultar Dock" : "Activar Auto-ocultar Dock", () =>
            {
                _configService.Config.DockAutoHide = !_configService.Config.DockAutoHide;
                _configService.Save();
            }),
            new(_configService.Config.ShowTopBar ? "Ocultar Barra Superior" : "Mostrar Barra Superior", () =>
            {
                _configService.Config.ShowTopBar = !_configService.Config.ShowTopBar;
                _configService.Save();
            }),
            new(_configService.Config.ShowBottomStatusIsland ? "Ocultar Panel Reloj (inferior derecho)" : "Mostrar Panel Reloj (inferior derecho)", () =>
            {
                _configService.Config.ShowBottomStatusIsland = !_configService.Config.ShowBottomStatusIsland;
                _configService.Save();
            }),
            new(_configService.Config.ShowBottomStatsWidget ? "Ocultar Widget CPU / RAM / GPU" : "Mostrar Widget CPU / RAM / GPU", () =>
            {
                _configService.Config.ShowBottomStatsWidget = !_configService.Config.ShowBottomStatsWidget;
                _configService.Save();
            }),
            new(_configService.Config.ShowDockAppLauncher ? "Ocultar Cajón de Aplicaciones" : "Mostrar Cajón de Aplicaciones", () =>
            {
                _configService.Config.ShowDockAppLauncher = !_configService.Config.ShowDockAppLauncher;
                _configService.Save();
            }),
            new(_configService.Config.ShowDockVirtualDesktops ? "Ocultar Escritorios virtuales" : "Mostrar Escritorios virtuales", () =>
            {
                _configService.Config.ShowDockVirtualDesktops = !_configService.Config.ShowDockVirtualDesktops;
                _configService.Save();
            }),
            PopupMenuEntry.Separator,
            new("Configuración de WinFlow...", () => SettingsRequested?.Invoke())
        };

        var menu = new MacPopupMenuWindow(entries, _themeService, _targetScreen, (int)Math.Round(ptScreen.X), GetIslandTopPhysY(), anchorAbovePoint: true);
        menu.Show();
        menu.Activate();
    }

    private void DockOrIsland_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateDockCollisionShift();
    }

    /// <summary>
    /// Keeps the Dock centered while there is room, and smoothly shifts it into the open gap
    /// whenever it gets within 14px of either the Bottom-Left Telemetry Island or the Bottom-Right Status Island!
    /// </summary>
    private void UpdateDockCollisionShift()
    {
        if (RootGrid.ActualWidth <= 0)
        {
            DockShiftTransform.X = 0;
            return;
        }

        double screenW = RootGrid.ActualWidth;
        double dockW = DockSlideContainer.ActualWidth;
        if (dockW <= 0)
        {
            DockShiftTransform.X = 0;
            return;
        }

        const double edgeMargin = 10.0;
        const double minGap = 14.0;

        bool hasLeft = BottomStatsIslandContainer.Visibility == Visibility.Visible && BottomStatsIslandContainer.ActualWidth > 0;
        bool hasRight = BottomStatusIslandContainer.Visibility == Visibility.Visible && BottomStatusIslandContainer.ActualWidth > 0;

        double minDockLeft = hasLeft ? (edgeMargin + BottomStatsIslandContainer.ActualWidth + minGap) : edgeMargin;
        double maxDockRight = hasRight ? (screenW - edgeMargin - BottomStatusIslandContainer.ActualWidth - minGap) : (screenW - edgeMargin);

        double centeredLeft = (screenW - dockW) / 2.0;
        double centeredRight = centeredLeft + dockW;

        if (centeredRight > maxDockRight && centeredLeft >= minDockLeft)
        {
            double overlap = centeredRight - maxDockRight;
            double maxShiftLeft = Math.Max(0, centeredLeft - minDockLeft);
            DockShiftTransform.X = -Math.Min(overlap, maxShiftLeft);
        }
        else if (centeredLeft < minDockLeft && centeredRight <= maxDockRight)
        {
            double overlap = minDockLeft - centeredLeft;
            double maxShiftRight = Math.Max(0, maxDockRight - centeredRight);
            DockShiftTransform.X = Math.Min(overlap, maxShiftRight);
        }
        else if (centeredRight > maxDockRight && centeredLeft < minDockLeft)
        {
            // Both sides tight -> center neatly in the available gap between left & right islands
            double gapCenter = (minDockLeft + maxDockRight) / 2.0;
            DockShiftTransform.X = gapCenter - screenW / 2.0;
        }
        else
        {
            DockShiftTransform.X = 0;
        }
    }

    private void StartRenderLoop()
    {
        if (_isRenderLoopActive) return;
        _isRenderLoopActive = true;
        CompositionTarget.Rendering += CompositionTarget_Rendering;
    }

    private void StopRenderLoop()
    {
        if (!_isRenderLoopActive) return;
        _isRenderLoopActive = false;
        CompositionTarget.Rendering -= CompositionTarget_Rendering;
    }

    private void DockHitArea_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isPointerInDock = true;
        _pointerXInRoot = e.GetPosition(RootGrid).X;
        _previewCloseTimer.Stop();
        StartRenderLoop();
    }

    private void DockHitArea_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isPointerInDock = false;
        _hoveredSlot = null;
        _pendingPreviewSlot = null;
        _previewOpenTimer.Stop();
        _tooltipHasPosition = false;
        HoverTooltip.Visibility = Visibility.Collapsed;

        if (_previewPopup is not null)
        {
            _previewCloseTimer.Stop();
            _previewCloseTimer.Start();
        }
    }

    private void CompositionTarget_Rendering(object? sender, EventArgs e)
    {
        if (_slots.Count == 0) return;

        double baseSize = Math.Clamp(_configService.Config.DockIconSize, 34, 68);
        double slotRestWidth = baseSize + 12;
        bool magEnabled = _configService.Config.DockMagnification;
        double maxScale = magEnabled ? Math.Clamp(_configService.Config.DockMaxScale, 1.0, 1.65) : 1.0;
        double influenceRadius = slotRestWidth * 2.3;
        UpdateDockCollisionShift();
        double dockCenterX = RootGrid.ActualWidth / 2.0 + DockShiftTransform.X;

        DockSlot? closest = null;
        double closestDist = double.MaxValue;

        foreach (var slot in _slots)
        {
            if (_draggingSlot is not null)
            {
                // Keep dragged icon lifted & slightly enlarged while neighboring icons settle calmly for clean swapping
                slot.TargetScale = slot == _draggingSlot ? 1.18 : 1.0;
                double dDiff = slot.TargetScale - slot.CurrentScale;
                slot.CurrentScale = Math.Abs(dDiff) > 0.001 ? slot.CurrentScale + dDiff * 0.24 : slot.TargetScale;
                slot.ScaleTransform.ScaleX = slot.CurrentScale;
                slot.ScaleTransform.ScaleY = slot.CurrentScale;
                slot.LiftTransform.Y = slot == _draggingSlot ? -10 : 0;
                slot.Container.Width = slotRestWidth;
                continue;
            }

            if (_isPointerInDock)
            {
                double stableCenterX = dockCenterX + slot.RestingOffsetFromCenter;
                double dist = Math.Abs(_pointerXInRoot - stableCenterX);

                if (dist < closestDist && dist <= slotRestWidth * 0.65)
                {
                    closestDist = dist;
                    closest = slot;
                }

                if (magEnabled && dist < influenceRadius)
                {
                    double wave = 0.5 * (1.0 + Math.Cos(Math.PI * dist / influenceRadius));
                    slot.TargetScale = 1.0 + (maxScale - 1.0) * wave;
                }
                else
                {
                    slot.TargetScale = 1.0;
                }
            }
            else
            {
                slot.TargetScale = 1.0;
            }

            double diff = slot.TargetScale - slot.CurrentScale;
            slot.CurrentScale = Math.Abs(diff) > 0.001 ? slot.CurrentScale + diff * 0.20 : slot.TargetScale;

            slot.ScaleTransform.ScaleX = slot.CurrentScale;
            slot.ScaleTransform.ScaleY = slot.CurrentScale;

            // Smooth upward rise outside the glass capsule + proportional horizontal breathing room
            double extra = (slot.CurrentScale - 1.0) * baseSize;
            slot.LiftTransform.Y = -extra * 0.16;
            slot.Container.Width = slotRestWidth + extra * 0.72;
        }

        // Smooth gliding tooltip (or multi-window DWM live preview popup) above hovered icon
        if (_draggingSlot is not null)
        {
            HoverTooltip.Visibility = Visibility.Collapsed;
            return;
        }

        if (_isPointerInDock && closest is not null)
        {
            if (_hoveredSlot != closest)
            {
                _hoveredSlot = closest;

                // Trigger live DWM preview popup when hovering an app with 2+ open windows
                if (closest.Item.Kind == DockItemKind.App && closest.Item.Windows.Count > 1)
                {
                    _pendingPreviewSlot = closest;
                    _previewOpenTimer.Stop();
                    _previewOpenTimer.Start();
                }
                else
                {
                    _pendingPreviewSlot = null;
                    _previewOpenTimer.Stop();
                    if (_previewPopup is not null && !_previewPopup.IsPointerOverPopup)
                    {
                        _previewCloseTimer.Stop();
                        _previewCloseTimer.Start();
                    }
                }

                string label = closest.Item.Kind == DockItemKind.RecycleBin && closest.Item.RecycleBinItemCount > 0
                    ? $"Papelera ({closest.Item.RecycleBinItemCount})"
                    : (closest.Item.Windows.Count > 1
                        ? $"{closest.Item.Name} ({closest.Item.Windows.Count} ventanas)"
                        : closest.Item.Name);

                HoverTooltipText.Text = label;
                bool previewVisibleForThis = _previewPopup is not null && _previewPopup.DockItemId == closest.Item.Id && _previewPopup.IsLoaded;
                HoverTooltip.Visibility = previewVisibleForThis ? Visibility.Collapsed : Visibility.Visible;
                HoverTooltip.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            }

            if (_previewPopup is not null && _previewPopup.DockItemId == closest.Item.Id && _previewPopup.IsLoaded)
            {
                HoverTooltip.Visibility = Visibility.Collapsed;
            }
            else if (HoverTooltip.Visibility == Visibility.Visible)
            {
                var centerInRoot = closest.IconHost.TranslatePoint(new WpfPoint(closest.IconHost.ActualWidth / 2.0, 0), RootGrid);
                double tooltipW = HoverTooltip.DesiredSize.Width;
                double tooltipH = HoverTooltip.DesiredSize.Height;

                double targetTipX = Math.Clamp(centerInRoot.X - tooltipW / 2.0, 8, ActualWidth - tooltipW - 8);
                if (!_tooltipHasPosition)
                {
                    _tooltipCurrentX = targetTipX;
                    _tooltipHasPosition = true;
                }
                else
                {
                    _tooltipCurrentX += (targetTipX - _tooltipCurrentX) * 0.28;
                }

                double scaledHeight = baseSize * closest.CurrentScale;
                double tipY = Math.Max(4, centerInRoot.Y - (scaledHeight - baseSize) + closest.LiftTransform.Y - tooltipH - 12);

                Canvas.SetLeft(HoverTooltip, _tooltipCurrentX);
                Canvas.SetTop(HoverTooltip, tipY);
            }
        }
        else if (HoverTooltip.Visibility == Visibility.Visible)
        {
            _hoveredSlot = null;
            _tooltipHasPosition = false;
            HoverTooltip.Visibility = Visibility.Collapsed;
        }

        // Pause 60fps render loop automatically when idle -> 0.0% idle CPU & low GPU/RAM footprint!
        if (!_isPointerInDock && _draggingSlot is null && _slots.All(s => Math.Abs(s.CurrentScale - 1.0) < 0.002))
        {
            foreach (var s in _slots)
            {
                s.CurrentScale = 1.0;
                s.ScaleTransform.ScaleX = 1.0;
                s.ScaleTransform.ScaleY = 1.0;
                s.LiftTransform.Y = 0;
                s.Container.Width = slotRestWidth;
            }
            StopRenderLoop();
        }
    }

    private static void PlayBounceAnimation(DockSlot slot)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(-20, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(145)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(300)), new CubicEase { EasingMode = EasingMode.EaseIn }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(-10, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(540)), new CubicEase { EasingMode = EasingMode.EaseIn }));
        slot.BounceTransform.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    public void AnimateWindowMinimizeState(IntPtr hwnd, string? exePath, bool isMinimizing)
    {
        if (_fullscreenSuppressed || _isAutoHidden) return;

        DockSlot? slot = _slots.FirstOrDefault(s => s.Item.Windows.Any(w => w.Handle == hwnd));
        if (slot is null && !string.IsNullOrWhiteSpace(exePath))
        {
            string fileName = System.IO.Path.GetFileNameWithoutExtension(exePath);
            slot = _slots.FirstOrDefault(s =>
                s.Item.Kind == DockItemKind.App &&
                !string.IsNullOrWhiteSpace(s.Item.ExecutablePath) &&
                (string.Equals(s.Item.ExecutablePath, exePath, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(System.IO.Path.GetFileNameWithoutExtension(s.Item.ExecutablePath), fileName, StringComparison.OrdinalIgnoreCase)));
        }

        if (slot is null) return;

        if (isMinimizing)
        {
            // Tactile Fluent "cushion catch" dip + subtle squash + soft cyan accent ripple
            var yAnim = new DoubleAnimationUsingKeyFrames();
            yAnim.KeyFrames.Add(new EasingDoubleKeyFrame(6.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            yAnim.KeyFrames.Add(new EasingDoubleKeyFrame(-2.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(195)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
            yAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(285)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            slot.BounceTransform.BeginAnimation(TranslateTransform.YProperty, yAnim);

            var sxAnim = new DoubleAnimationUsingKeyFrames();
            sxAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.12, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            sxAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.97, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(195)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
            sxAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(285)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            slot.PulseTransform.BeginAnimation(ScaleTransform.ScaleXProperty, sxAnim);

            var syAnim = new DoubleAnimationUsingKeyFrames();
            syAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.86, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            syAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.04, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(195)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
            syAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(285)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            slot.PulseTransform.BeginAnimation(ScaleTransform.ScaleYProperty, syAnim);

            var glowAnim = new DoubleAnimationUsingKeyFrames();
            glowAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.75, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(85)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            glowAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(330)), new CubicEase { EasingMode = EasingMode.EaseIn }));
            slot.GlowBackdrop.BeginAnimation(OpacityProperty, glowAnim);
        }
        else
        {
            // Snappy Fluent upward "launch pop" lift + soft accent flash on restore
            var yAnim = new DoubleAnimationUsingKeyFrames();
            yAnim.KeyFrames.Add(new EasingDoubleKeyFrame(-10.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(105)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            yAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
            slot.BounceTransform.BeginAnimation(TranslateTransform.YProperty, yAnim);

            var sxAnim = new DoubleAnimationUsingKeyFrames();
            sxAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.93, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(85)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            sxAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.04, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(175)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
            sxAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            slot.PulseTransform.BeginAnimation(ScaleTransform.ScaleXProperty, sxAnim);

            var syAnim = new DoubleAnimationUsingKeyFrames();
            syAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.10, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            syAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.98, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(185)), new CubicEase { EasingMode = EasingMode.EaseInOut }));
            syAnim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(260)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            slot.PulseTransform.BeginAnimation(ScaleTransform.ScaleYProperty, syAnim);

            var glowAnim = new DoubleAnimationUsingKeyFrames();
            glowAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.60, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(75)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            glowAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(280)), new CubicEase { EasingMode = EasingMode.EaseIn }));
            slot.GlowBackdrop.BeginAnimation(OpacityProperty, glowAnim);
        }
    }

    private void ShowDockContextMenu(DockSlot slot)
    {
        var item = slot.Item;
        var entries = new List<PopupMenuEntry>();

        if (item.Kind == DockItemKind.StartButton)
        {
            // Authentic Windows 11 Start Button right-click (Win+X) menu
            entries.Add(new PopupMenuEntry("Aplicaciones instaladas", () => WindowTrackerService.LaunchApp("ms-settings:appsfeatures")));
            entries.Add(new PopupMenuEntry("Opciones de energía", () => WindowTrackerService.LaunchApp("ms-settings:powersleep")));
            entries.Add(new PopupMenuEntry("Visor de eventos", () => WindowTrackerService.LaunchApp("eventvwr.msc")));
            entries.Add(new PopupMenuEntry("Sistema", () => WindowTrackerService.LaunchApp("ms-settings:about")));
            entries.Add(new PopupMenuEntry("Administrador de dispositivos", () => WindowTrackerService.LaunchApp("devmgmt.msc")));
            entries.Add(new PopupMenuEntry("Conexiones de red", () => WindowTrackerService.LaunchApp("ncpa.cpl")));
            entries.Add(new PopupMenuEntry("Administración de discos", () => WindowTrackerService.LaunchApp("diskmgmt.msc")));
            entries.Add(new PopupMenuEntry("Administración de equipos", () => WindowTrackerService.LaunchApp("compmgmt.msc")));
            entries.Add(PopupMenuEntry.Separator);
            entries.Add(new PopupMenuEntry("Terminal", () => WindowTrackerService.LaunchApp("wt.exe")));
            entries.Add(new PopupMenuEntry("Terminal (Administrador)", () => WindowTrackerService.LaunchAsAdmin("wt.exe")));
            entries.Add(PopupMenuEntry.Separator);
            entries.Add(new PopupMenuEntry("Administrador de tareas", () => WindowTrackerService.LaunchApp("taskmgr.exe")));
            entries.Add(new PopupMenuEntry("Configuración", () => WindowTrackerService.LaunchApp("ms-settings:")));
            entries.Add(new PopupMenuEntry("Explorador de archivos", () => WindowTrackerService.LaunchApp("explorer.exe")));
            entries.Add(new PopupMenuEntry("Buscar", Win32.TriggerWindowsSearch, "Win+S"));
            entries.Add(new PopupMenuEntry("Ejecutar", Win32.TriggerRunDialog, "Win+R"));
            entries.Add(PopupMenuEntry.Separator);
            entries.Add(new PopupMenuEntry("Bloquear equipo", () => Win32.LockWorkStation()));
            entries.Add(new PopupMenuEntry("Suspender", () => Win32.SetSuspendState(false, false, false)));
            entries.Add(new PopupMenuEntry("Reiniciar...", () => ConfirmPower("¿Reiniciar el equipo ahora?", "/r /t 0")));
            entries.Add(new PopupMenuEntry("Apagar...", () => ConfirmPower("¿Apagar el equipo ahora?", "/s /t 0"), isDanger: true));
            entries.Add(PopupMenuEntry.Separator);
            entries.Add(new PopupMenuEntry("Escritorio", Win32.TriggerShowDesktop, "Win+D"));
        }
        else if (item.Kind == DockItemKind.AppLauncher)
        {
            entries.Add(new PopupMenuEntry("Abrir Menú de Aplicaciones", () => AppLauncherRequested?.Invoke()));
            entries.Add(PopupMenuEntry.Separator);
            entries.Add(new PopupMenuEntry("Ocultar Cajón de Aplicaciones del Dock", () =>
            {
                _configService.Config.ShowDockAppLauncher = false;
                _configService.Save();
            }));
            entries.Add(new PopupMenuEntry("Configuración de WinFlow...", () => SettingsRequested?.Invoke()));
        }
        else if (item.Kind == DockItemKind.TaskView)
        {
            entries.Add(new PopupMenuEntry("Vista de tareas de Windows", () => _ = Task.Delay(80).ContinueWith(_ => Win32.TriggerTaskView()), "Win+Tab"));
            entries.Add(PopupMenuEntry.Separator);
            entries.Add(new PopupMenuEntry("Nuevo escritorio", () => _ = Task.Delay(80).ContinueWith(_ => Win32.TriggerNewVirtualDesktop()), "Ctrl+Win+D"));
            entries.Add(new PopupMenuEntry("Escritorio anterior", () => Win32.TriggerSwitchVirtualDesktop(next: false), "Ctrl+Win+←"));
            entries.Add(new PopupMenuEntry("Escritorio siguiente", () => Win32.TriggerSwitchVirtualDesktop(next: true), "Ctrl+Win+→"));
            entries.Add(PopupMenuEntry.Separator);
            entries.Add(new PopupMenuEntry("Ocultar Escritorios del Dock", () =>
            {
                _configService.Config.ShowDockVirtualDesktops = false;
                _configService.Save();
            }));
            entries.Add(new PopupMenuEntry("Cerrar escritorio actual", () => Win32.TriggerCloseVirtualDesktop(), "Ctrl+Win+F4", isDanger: true));
        }
        else if (item.Kind == DockItemKind.RecycleBin)
        {
            entries.Add(new PopupMenuEntry("Abrir Papelera", () => WindowTrackerService.ActivateOrToggleItem(item)));
            entries.Add(new PopupMenuEntry("Vaciar Papelera...", () =>
            {
                var confirm = System.Windows.MessageBox.Show(
                    "¿Deseas vaciar la Papelera de reciclaje?",
                    "WinFlow",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm == MessageBoxResult.Yes)
                {
                    Win32.SHEmptyRecycleBin(_hwnd, null, Win32.SHERB_NOCONFIRMATION | Win32.SHERB_NOPROGRESSUI);
                    _windowTracker.RefreshNow();
                }
            }, isDanger: true));
        }
        else
        {
            if (item.Windows.Count > 1)
            {
                foreach (var win in item.Windows.Take(8))
                {
                    string shortTitle = win.Title.Length > 34 ? win.Title[..34] + "…" : win.Title;
                    string prefix = win.IsActive ? "● " : "   ";
                    IntPtr h = win.Handle;
                    entries.Add(new PopupMenuEntry($"{prefix}{shortTitle}", () => WindowTrackerService.FocusWindow(h)));
                }
            }
            else
            {
                entries.Add(new PopupMenuEntry(item.IsRunning ? $"Mostrar {item.Name}" : $"Abrir {item.Name}",
                    () => WindowTrackerService.ActivateOrToggleItem(item)));
            }

            if (item.IsRunning && !string.IsNullOrWhiteSpace(item.ExecutablePath))
            {
                entries.Add(new PopupMenuEntry("Nueva ventana", () => WindowTrackerService.LaunchApp(item.ExecutablePath, item.Arguments)));
            }

            entries.Add(PopupMenuEntry.Separator);

            if (item.IsPinned)
            {
                entries.Add(new PopupMenuEntry("Mover a la izquierda", () => _configService.MovePinnedApp(item.ExecutablePath, -1, item.Arguments)));
                entries.Add(new PopupMenuEntry("Mover a la derecha", () => _configService.MovePinnedApp(item.ExecutablePath, 1, item.Arguments)));
                entries.Add(new PopupMenuEntry("Quitar del Dock", () => _configService.UnpinApp(item.ExecutablePath, item.Arguments)));
            }
            else if (!string.IsNullOrWhiteSpace(item.ExecutablePath))
            {
                entries.Add(new PopupMenuEntry("Mantener en el Dock", () => _configService.PinApp(item.Name, item.ExecutablePath, item.Arguments)));
            }

            if (item.IsRunning)
            {
                entries.Add(PopupMenuEntry.Separator);
                entries.Add(new PopupMenuEntry($"Cerrar {item.Name}", () => WindowTrackerService.CloseAppWindows(item)));
                entries.Add(new PopupMenuEntry("Finalizar tarea", () =>
                {
                    WindowTrackerService.EndAppTask(item);
                    _windowTracker.RefreshNow();
                }, isDanger: true));
            }

            entries.Add(PopupMenuEntry.Separator);
            entries.Add(new PopupMenuEntry("Configuración de WinFlow...", () => SettingsRequested?.Invoke()));
        }

        var pt = slot.Container.PointToScreen(new WpfPoint(0, 0));

        var menu = new MacPopupMenuWindow(entries, _themeService, _targetScreen, (int)Math.Round(pt.X), GetIslandTopPhysY(), anchorAbovePoint: true);
        menu.Show();
        menu.Activate();
    }

    private static void ConfirmPower(string message, string shutdownArgs)
    {
        var res = System.Windows.MessageBox.Show(message, "WinFlow", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (res == MessageBoxResult.Yes)
            WindowTrackerService.LaunchApp("shutdown.exe", shutdownArgs);
    }

    // --- AUTO-HIDE & BOTTOM APPBAR LOGIC ---

    private void UpdateAutoHideMode()
    {
        if (_configService.Config.DockAutoHide)
        {
            ReleaseBottomAppBar();
            _autoHidePollTimer.Start();
        }
        else
        {
            _autoHidePollTimer.Stop();
            AnimateAutoHide(hide: false);
            EnsureBottomAppBar();
        }
    }

    private void AutoHidePollTimer_Tick(object? sender, EventArgs e)
    {
        if (_fullscreenSuppressed || !_configService.Config.DockAutoHide) return;

        if (!Win32.GetCursorPos(out var pt)) return;

        bool onThisMonitor = pt.X >= _targetScreen.Bounds.Left && pt.X <= _targetScreen.Bounds.Right &&
                             pt.Y >= _targetScreen.Bounds.Top && pt.Y <= _targetScreen.Bounds.Bottom;
        int distFromBottom = _targetScreen.Bounds.Bottom - pt.Y;

        if (_isAutoHidden)
        {
            if (onThisMonitor && distFromBottom <= 6)
                AnimateAutoHide(hide: false);
        }
        else
        {
            if (!_isPointerInDock && (!onThisMonitor || distFromBottom > 110))
                AnimateAutoHide(hide: true);
        }
    }

    private void AnimateAutoHide(bool hide)
    {
        if (_isAutoHidden == hide) return;
        _isAutoHidden = hide;

        var anim = new DoubleAnimation
        {
            To = hide ? 98 : 0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = hide ? EasingMode.EaseIn : EasingMode.EaseOut }
        };
        AutoHideTransform.BeginAnimation(TranslateTransform.YProperty, anim);
        IslandAutoHideTransform.BeginAnimation(TranslateTransform.YProperty, anim);
        StatsAutoHideTransform.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    // --- BOTTOM-LEFT FLUENT HARDWARE TELEMETRY ISLAND ---

    private void OnHardwareStatsUpdated(HardwareStatsSnapshot snap)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatsCpuText.Text = $"{snap.CpuPercent}%";
            UpdateMiniTelemetryBar(StatsCpuBar, snap.CpuPercent, 34, WpfColor.FromRgb(0x60, 0xCD, 0xFF));

            StatsRamText.Text = $"{snap.RamPercent}%";
            UpdateMiniTelemetryBar(StatsRamBar, snap.RamPercent, 36, WpfColor.FromRgb(0xA7, 0x8B, 0xFA));

            StatsGpuText.Text = snap.HasGpuData ? $"{snap.GpuPercent}%" : "—";
            UpdateMiniTelemetryBar(StatsGpuBar, snap.GpuPercent, 34, WpfColor.FromRgb(0x34, 0xD3, 0x99));

            string ramGb = snap.RamTotalGb > 0 ? $" ({snap.RamUsedGb:0.1}/{snap.RamTotalGb:0.0} GB)" : "";
            string gpuPart = snap.HasGpuData ? $"  ·  GPU {snap.GpuPercent}%" : "";
            StatsIslandBtn.ToolTip = $"CPU {snap.CpuPercent}%  ·  RAM {snap.RamPercent}%{ramGb}{gpuPart}  ·  ↓ {HardwareStatsService.FormatSpeed(snap.NetDownBytesPerSec)} (clic para detalles)";
        });
    }

    private static void UpdateMiniTelemetryBar(Border bar, int pct, double maxWidth, WpfColor normalColor)
    {
        bar.Width = Math.Max(3, maxWidth * Math.Clamp(pct, 0, 100) / 100.0);
        if (pct >= 85)
            bar.SetResourceReference(Border.BackgroundProperty, "DangerBrush");
        else if (pct >= 65)
            bar.Background = new SolidColorBrush(WpfColor.FromRgb(0xFB, 0xBF, 0x24));
        else
            bar.Background = new SolidColorBrush(normalColor);
    }

    private void StatsIsland_Click(object sender, RoutedEventArgs e)
    {
        bool wasSame = _activeIslandFlyout is SystemStatsFlyoutWindow && _activeIslandFlyout.IsLoaded;
        CloseActiveIslandFlyout();
        if (wasSame) return;

        var pt = StatsIslandBtn.PointToScreen(new WpfPoint(StatsIslandBtn.ActualWidth / 2.0, 0));

        var flyout = new SystemStatsFlyoutWindow(_hardwareStats, _targetScreen, (int)Math.Round(pt.X), GetIslandTopPhysY(), anchorAbove: true);
        flyout.Closed += (_, _) =>
        {
            if (_activeIslandFlyout == flyout) _activeIslandFlyout = null;
        };
        _activeIslandFlyout = flyout;
        flyout.Show();
        flyout.Activate();
    }

    private void StatsIsland_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseWindowPreview();

        var ptScreen = PointToScreen(e.GetPosition(this));
        var entries = new List<PopupMenuEntry>
        {
            new("Ver gráficas detalladas", () => StatsIsland_Click(this, new RoutedEventArgs())),
            new("Administrador de tareas", () => WindowTrackerService.LaunchApp("taskmgr.exe"), "Ctrl+Shift+Esc"),
            new("Monitor de recursos", () => WindowTrackerService.LaunchApp("resmon.exe")),
            PopupMenuEntry.Separator,
            new("Ocultar Widget CPU / RAM / GPU", () =>
            {
                _configService.Config.ShowBottomStatsWidget = false;
                _configService.Save();
            }),
            new("Configuración de WinFlow...", () => SettingsRequested?.Invoke())
        };

        var menu = new MacPopupMenuWindow(entries, _themeService, _targetScreen, (int)Math.Round(ptScreen.X), GetIslandTopPhysY(), anchorAbovePoint: true);
        menu.Show();
        menu.Activate();
    }

    // --- BOTTOM-RIGHT FLUENT STATUS ISLAND HANDLERS ---

    private void OnSystemStatusUpdated(SystemStatusSnapshot snap)
    {
        Dispatcher.BeginInvoke(() =>
        {
            IslandTimeText.Text = snap.ShortTime;
            IslandDateText.Text = snap.ShortDate;

            IslandLangCodeText.Text = snap.InputLangCode;
            if (!string.IsNullOrEmpty(snap.InputLangSubCode))
            {
                IslandLangSubText.Text = snap.InputLangSubCode;
                IslandLangSubText.Visibility = Visibility.Visible;
            }
            else
            {
                IslandLangSubText.Visibility = Visibility.Collapsed;
            }
            IslandLangBtn.ToolTip = snap.InputLangTooltip;

            IslandNetworkBtn.ToolTip = snap.IsNetworkConnected
                ? $"{(snap.IsWifi ? "Wi-Fi" : "Ethernet")}: {snap.NetworkName}"
                : "Sin conexión a Internet";
            double netOp = snap.IsNetworkConnected ? 1.0 : 0.35;
            IslandWifi1.Opacity = netOp;
            IslandWifi2.Opacity = netOp;
            IslandWifi3.Opacity = netOp;
            IslandWifiDot.Opacity = netOp;

            IslandVolumeBtn.ToolTip = snap.IsMuted
                ? "Sonido: Silenciado"
                : $"Sonido: {snap.VolumePercent}% (clic para dispositivos, rueda para ajustar)";
            IslandVolMute.Visibility = snap.IsMuted || snap.VolumePercent == 0 ? Visibility.Visible : Visibility.Collapsed;
            IslandVol1.Visibility = !snap.IsMuted && snap.VolumePercent > 0 ? Visibility.Visible : Visibility.Collapsed;
            IslandVol2.Visibility = !snap.IsMuted && snap.VolumePercent >= 50 ? Visibility.Visible : Visibility.Collapsed;

            IslandBatteryBtn.Visibility = snap.HasBattery ? Visibility.Visible : Visibility.Collapsed;
            if (snap.HasBattery)
            {
                IslandBatteryPct.Text = $"{snap.BatteryPercent}%";
                IslandBatteryFill.Width = Math.Max(2, 14.0 * snap.BatteryPercent / 100.0);
                IslandChargingBolt.Visibility = snap.IsCharging ? Visibility.Visible : Visibility.Collapsed;

                if (snap.BatteryPercent <= 20 && !snap.IsCharging)
                    IslandBatteryFill.SetResourceReference(Border.BackgroundProperty, "DangerBrush");
                else if (snap.IsCharging)
                    IslandBatteryFill.SetResourceReference(Border.BackgroundProperty, "SuccessBrush");
                else
                    IslandBatteryFill.SetResourceReference(Border.BackgroundProperty, "PrimaryTextBrush");

                IslandBatteryBtn.ToolTip = snap.IsCharging
                    ? $"Batería: {snap.BatteryPercent}% (Cargando)"
                    : $"Batería: {snap.BatteryPercent}%";
            }
        });
    }

    private int GetIslandTopPhysY()
    {
        var (_, sy) = Win32.GetScreenDpiScale(_targetScreen);
        return _targetScreen.Bounds.Bottom - (int)Math.Round(GetReservedBottomHeightDip() * sy);
    }

    private void ToggleIslandFlyout<T>(FrameworkElement anchor, Func<int, int, T> factory) where T : Window
    {
        bool wasSame = _activeIslandFlyout is T && _activeIslandFlyout.IsLoaded;
        CloseActiveIslandFlyout();
        if (wasSame) return;

        var pt = anchor.PointToScreen(new WpfPoint(anchor.ActualWidth, 0));

        var flyout = factory((int)Math.Round(pt.X), GetIslandTopPhysY());
        flyout.Closed += (_, _) =>
        {
            if (_activeIslandFlyout == flyout) _activeIslandFlyout = null;
        };
        _activeIslandFlyout = flyout;
        flyout.Show();
        flyout.Activate();
    }

    private void CloseActiveIslandFlyout()
    {
        if (_activeIslandFlyout is not null && _activeIslandFlyout.IsLoaded)
        {
            try
            {
                _activeIslandFlyout.Opacity = 0;
                _activeIslandFlyout.Hide();
                _activeIslandFlyout.Close();
            }
            catch { }
        }
        _activeIslandFlyout = null;
    }

    private void IslandSpotlight_Click(object sender, RoutedEventArgs e) => SpotlightRequested?.Invoke();
    private void IslandNotifications_Click(object sender, RoutedEventArgs e) => Win32.TriggerNotificationCenter();

    private void IslandTrayApps_Click(object sender, RoutedEventArgs e)
    {
        bool wasSame = _activeIslandFlyout is BackgroundAppsFlyoutWindow && _activeIslandFlyout.IsLoaded;
        CloseActiveIslandFlyout();
        if (wasSame) return;

        var pt = IslandTrayAppsBtn.PointToScreen(new WpfPoint(IslandTrayAppsBtn.ActualWidth / 2.0, 0));

        var flyout = new BackgroundAppsFlyoutWindow(_themeService, _targetScreen, (int)Math.Round(pt.X), GetIslandTopPhysY());
        flyout.Closed += (_, _) =>
        {
            if (_activeIslandFlyout == flyout) _activeIslandFlyout = null;
        };
        _activeIslandFlyout = flyout;
        flyout.Show();
        flyout.Activate();
    }

    private void IslandNetwork_Click(object sender, RoutedEventArgs e) =>
        ToggleIslandFlyout<NetworkFlyoutWindow>(IslandNetworkBtn, (x, y) => new NetworkFlyoutWindow(_systemInfo, _targetScreen, x, y, anchorAbove: true));

    private void IslandBluetooth_Click(object sender, RoutedEventArgs e) =>
        ToggleIslandFlyout<BluetoothFlyoutWindow>(IslandBluetoothBtn, (x, y) => new BluetoothFlyoutWindow(_targetScreen, x, y, anchorAbove: true));

    private void IslandVolume_Click(object sender, RoutedEventArgs e) =>
        ToggleIslandFlyout<AudioFlyoutWindow>(IslandVolumeBtn, (x, y) => new AudioFlyoutWindow(_systemInfo, _targetScreen, x, y, anchorAbove: true));

    private void IslandVolume_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var (vol, _) = CoreAudio.GetVolumeState();
        CoreAudio.SetVolumePercent(vol + (e.Delta > 0 ? 5 : -5));
        _systemInfo.Poll(forceAll: true);
    }

    private void IslandBattery_Click(object sender, RoutedEventArgs e) =>
        ToggleIslandFlyout<BatteryFlyoutWindow>(IslandBatteryBtn, (x, y) => new BatteryFlyoutWindow(_systemInfo, _targetScreen, x, y, anchorAbove: true));

    private void IslandClock_Click(object sender, RoutedEventArgs e) =>
        ToggleIslandFlyout<CalendarFlyoutWindow>(IslandClockBtn, (x, y) => new CalendarFlyoutWindow(_targetScreen, x, y, anchorAbove: true, alignCenterX: false));

    private void IslandLang_Click(object sender, RoutedEventArgs e) =>
        ToggleIslandFlyout<InputLanguageFlyoutWindow>(IslandLangBtn, (x, y) => new InputLanguageFlyoutWindow(_systemInfo, _targetScreen, x, y, anchorAbove: true));

    private void IslandLang_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        InputLanguageService.CycleLayout(next: e.Delta < 0);
        _ = Task.Delay(120).ContinueWith(_ => _systemInfo.Poll(forceAll: false));
    }

    private void IslandControlCenter_Click(object sender, RoutedEventArgs e)
    {
        CloseActiveIslandFlyout();
        var (sx, _) = Win32.GetScreenDpiScale(_targetScreen);
        int rightEdgePhys = _targetScreen.Bounds.Right - (int)Math.Round(10 * sx);
        ControlCenterRequested?.Invoke(_targetScreen, rightEdgePhys, GetIslandTopPhysY(), true);
    }
}
