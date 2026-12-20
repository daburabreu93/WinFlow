using System.Windows.Threading;
using MacBar.Native;

namespace MacBar.Services;

/// <summary>
/// Safely hides and restores the native Windows taskbar (compatible with Windhawk).
/// Guarantees restoring the taskbar on exit or emergency hotkey.
/// </summary>
public class TaskbarService : IDisposable
{
    private readonly DispatcherTimer _guardTimer;
    private readonly Dictionary<string, Win32.RECT> _originalSecondaryWorkAreas = new(StringComparer.OrdinalIgnoreCase);
    private bool _secondaryWorkAreasActive;
    private bool _lastShowTopBar = true;
    private bool _lastDockAutoHide;
    private double _lastDockIconSize = 48;

    public static volatile bool SuppressTaskbarGuard;

    public bool IsTaskbarHidden { get; private set; }

    public event Action<bool>? TaskbarVisibilityChanged;

    public TaskbarService()
    {
        _guardTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _guardTimer.Tick += (_, _) =>
        {
            if (IsTaskbarHidden && !SuppressTaskbarGuard)
                SetNativeTaskbarsVisible(false);
            if (_secondaryWorkAreasActive)
                EnsureSecondaryWorkAreasInternal();
        };
    }

    /// <summary>
    /// Reserves top and bottom work area on secondary monitors using SPI_SETWORKAREA so maximized windows
    /// never go underneath WinFlow's Top Bar or Dock on extended displays.
    /// (Primary monitor uses SHAppBarMessage directly.)
    /// </summary>
    public void ApplySecondaryMonitorWorkAreas(bool showOnAllMonitors, bool showTopBar, bool dockAutoHide, double dockIconSize)
    {
        _lastShowTopBar = showTopBar;
        _lastDockAutoHide = dockAutoHide;
        _lastDockIconSize = dockIconSize;

        if (!showOnAllMonitors)
        {
            RestoreSecondaryWorkAreas();
            return;
        }

        _secondaryWorkAreasActive = true;
        EnsureSecondaryWorkAreasInternal();
        if (!_guardTimer.IsEnabled)
            _guardTimer.Start();
    }

    private void EnsureSecondaryWorkAreasInternal()
    {
        try
        {
            foreach (var screen in System.Windows.Forms.Screen.AllScreens)
            {
                if (screen.Primary) continue;

                if (!Win32.TryGetMonitorWorkArea(screen, out var curWork))
                    continue;

                if (!_originalSecondaryWorkAreas.ContainsKey(screen.DeviceName))
                {
                    _originalSecondaryWorkAreas[screen.DeviceName] = curWork;
                }

                var (_, sy) = Win32.GetScreenDpiScale(screen);
                int topPx = _lastShowTopBar ? (int)Math.Round(38 * sy) : 0;
                double dockDip = Math.Clamp(_lastDockIconSize, 34, 68) + 26;
                int bottomPx = _lastDockAutoHide ? 0 : (int)Math.Round(dockDip * sy);

                var desired = new Win32.RECT
                {
                    Left = screen.Bounds.Left,
                    Top = screen.Bounds.Top + topPx,
                    Right = screen.Bounds.Right,
                    Bottom = screen.Bounds.Bottom - bottomPx
                };

                if (curWork.Left != desired.Left || curWork.Top != desired.Top ||
                    curWork.Right != desired.Right || curWork.Bottom != desired.Bottom)
                {
                    Win32.SetMonitorWorkArea(desired);
                }
            }
        }
        catch { }
    }

    public void RestoreSecondaryWorkAreas()
    {
        _secondaryWorkAreasActive = false;
        try
        {
            foreach (var screen in System.Windows.Forms.Screen.AllScreens)
            {
                if (screen.Primary) continue;

                if (_originalSecondaryWorkAreas.TryGetValue(screen.DeviceName, out var orig))
                {
                    // Ensure saved rect still belongs to this monitor's current bounds
                    bool valid = orig.Left >= screen.Bounds.Left && orig.Right <= screen.Bounds.Right &&
                                 orig.Top >= screen.Bounds.Top && orig.Bottom <= screen.Bounds.Bottom;
                    var restore = valid
                        ? orig
                        : new Win32.RECT
                        {
                            Left = screen.Bounds.Left,
                            Top = screen.Bounds.Top,
                            Right = screen.Bounds.Right,
                            Bottom = screen.Bounds.Bottom
                        };
                    Win32.SetMonitorWorkArea(restore);
                }
            }
            _originalSecondaryWorkAreas.Clear();
        }
        catch { }
    }

    public void SetTaskbarHidden(bool hide)
    {
        IsTaskbarHidden = hide;
        SetNativeTaskbarsVisible(!hide);

        if (hide || _secondaryWorkAreasActive)
            _guardTimer.Start();
        else
            _guardTimer.Stop();

        TaskbarVisibilityChanged?.Invoke(IsTaskbarHidden);
    }

    public void ToggleTaskbar()
    {
        SetTaskbarHidden(!IsTaskbarHidden);
    }

    public void RestoreTaskbar()
    {
        IsTaskbarHidden = false;
        RestoreSecondaryWorkAreas();
        _guardTimer.Stop();
        SetNativeTaskbarsVisible(true);
        TaskbarVisibilityChanged?.Invoke(false);
    }

    private static void SetNativeTaskbarsVisible(bool visible)
    {
        int cmd = visible ? Win32.SW_SHOW : Win32.SW_HIDE;

        // Primary taskbar (Windhawk hooks this same window without needing explorer restart)
        IntPtr primary = Win32.FindWindow("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero)
        {
            Win32.ShowWindow(primary, cmd);
        }

        // Secondary monitor taskbars
        IntPtr secondary = IntPtr.Zero;
        while (true)
        {
            secondary = Win32.FindWindowEx(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null);
            if (secondary == IntPtr.Zero) break;
            Win32.ShowWindow(secondary, cmd);
        }
    }

    public void Dispose()
    {
        RestoreTaskbar();
    }
}
