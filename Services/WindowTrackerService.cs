using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using MacBar.Models;
using MacBar.Native;

namespace MacBar.Services;

public class WindowTrackerService : IDisposable
{
    private readonly AppConfigService _configService;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _syncTimer;
    private readonly DispatcherTimer _debounceTimer;
    private readonly Win32.WinEventDelegate _winEventCallback;
    private readonly List<IntPtr> _hooks = [];
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly ConcurrentDictionary<IntPtr, Win32.RECT> _lastVisibleRects = new();
    private readonly ConcurrentDictionary<IntPtr, DateTime> _lastAnimEventUtc = new();
    private IntPtr _activeInputSwitchHwnd;

    public ActiveWindowInfo CurrentActiveWindow { get; private set; } = new();
    public List<DockItem> CurrentDockItems { get; private set; } = [];

    public event Action<ActiveWindowInfo>? ActiveWindowChanged;
    public event Action<List<DockItem>>? DockItemsChanged;
    public event Action<IntPtr, bool, Win32.RECT>? WindowMinimizeStateAnimating;

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "DV2ControlHost", "MsgrIMEWindowClass",
        "SysShadow", "Button", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
        "Xaml_WindowedPopupClass", "Shell_InputSwitchTopLevelWindow"
    };

    private static readonly Dictionary<string, string> FriendlyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["explorer"] = "Explorador",
        ["code"] = "VS Code",
        ["brave"] = "Brave",
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["firefox"] = "Firefox",
        ["windowsterminal"] = "Terminal",
        ["wt"] = "Terminal",
        ["powershell"] = "PowerShell",
        ["pwsh"] = "PowerShell",
        ["notepad"] = "Bloc de notas",
        ["spotify"] = "Spotify",
        ["discord"] = "Discord",
        ["antigravity"] = "Antigravity",
        ["startmenuexperiencehost"] = "Menú Inicio",
        ["searchhost"] = "Menú Inicio",
        ["taskmgr"] = "Administrador de tareas",
        ["systemsettings"] = "Configuración",
        ["applicationframehost"] = "Aplicación"
    };

    public WindowTrackerService(AppConfigService configService, Dispatcher dispatcher)
    {
        _configService = configService;
        _dispatcher = dispatcher;
        _winEventCallback = OnWinEvent;

        _debounceTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(110)
        };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            RefreshNow();
        };

        _syncTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(3500)
        };
        _syncTimer.Tick += (_, _) => RefreshNow();

        _configService.ConfigChanged += () => _dispatcher.BeginInvoke(RefreshNow);

        InstallHooks();
        _syncTimer.Start();
        RefreshNow();
    }

    private void InstallHooks()
    {
        uint flags = Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS;

        AddHook(Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND, flags);
        AddHook(Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZEEND, flags);
        AddHook(Win32.EVENT_OBJECT_CREATE, Win32.EVENT_OBJECT_HIDE, flags);
        AddHook(Win32.EVENT_OBJECT_NAMECHANGE, Win32.EVENT_OBJECT_NAMECHANGE, flags);
    }

    private void AddHook(uint min, uint max, uint flags)
    {
        IntPtr h = Win32.SetWinEventHook(min, max, IntPtr.Zero, _winEventCallback, 0, 0, flags);
        if (h != IntPtr.Zero) _hooks.Add(h);
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (idObject != 0 || hwnd == IntPtr.Zero) return;

        // Fluent macOS-style Genie/Scale animation on window minimize & restore!
        if (eventType == Win32.EVENT_SYSTEM_MINIMIZESTART || eventType == Win32.EVENT_SYSTEM_MINIMIZEEND)
        {
            bool isMinimizing = eventType == Win32.EVENT_SYSTEM_MINIMIZESTART;
            DateTime now = DateTime.UtcNow;
            if (!_lastAnimEventUtc.TryGetValue(hwnd, out var prevTs) || (now - prevTs).TotalMilliseconds > 150)
            {
                _lastAnimEventUtc[hwnd] = now;
                Win32.RECT rect = ResolveWindowScreenRect(hwnd);
                if ((rect.Right - rect.Left) >= 160 && (rect.Bottom - rect.Top) >= 110)
                {
                    // Capture fast screen snapshot right before the window disappears on minimize!
                    if (isMinimizing)
                        WindowThumbnailService.CaptureRegionForAnimation(rect, hwnd);

                    _dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
                        WindowMinimizeStateAnimating?.Invoke(hwnd, isMinimizing, rect));
                }
            }
        }

        // Intercept Windows 11 Win+Space Input/Language Switcher and center it cleanly on screen (macOS/Spotlight style)
        if (eventType == Win32.EVENT_OBJECT_SHOW ||
            eventType == Win32.EVENT_OBJECT_CREATE ||
            eventType == Win32.EVENT_SYSTEM_FOREGROUND)
        {
            string cls = GetClassName(hwnd);
            if (cls.Equals("Shell_InputSwitchTopLevelWindow", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Shell_InputSwitchTopLevelWorkspace", StringComparison.OrdinalIgnoreCase))
            {
                CenterInputSwitcherWindow(hwnd);
                TrackAndCenterInputSwitcher(hwnd);
                return;
            }
        }

        _dispatcher.BeginInvoke(() =>
        {
            _debounceTimer.Stop();
            _debounceTimer.Start();
        });
    }

    private void TrackAndCenterInputSwitcher(IntPtr hwnd)
    {
        if (_activeInputSwitchHwnd == hwnd) return;
        _activeInputSwitchHwnd = hwnd;

        _ = Task.Run(async () =>
        {
            try
            {
                // Keep centered while Win+Space is held (exits immediately when released -> 0% idle CPU)
                for (int i = 0; i < 400; i++)
                {
                    await Task.Delay(25);
                    if (!Win32.IsWindow(hwnd) || !Win32.IsWindowVisible(hwnd))
                        break;
                    CenterInputSwitcherWindow(hwnd);
                }
            }
            catch { }
            finally
            {
                if (_activeInputSwitchHwnd == hwnd)
                    _activeInputSwitchHwnd = IntPtr.Zero;
            }
        });
    }

    private static void CenterInputSwitcherWindow(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd) || !Win32.IsWindowVisible(hwnd)) return;
            if (!Win32.GetWindowRect(hwnd, out var rect)) return;

            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w < 40 || h < 30) return;

            // Center cleanly on the monitor where Windows opened the Input Switcher (keeps native DPI crisp)
            var screen = System.Windows.Forms.Screen.FromRectangle(
                new System.Drawing.Rectangle(rect.Left, rect.Top, w, h));

            int targetX = screen.Bounds.Left + (screen.Bounds.Width - w) / 2;
            int targetY = screen.Bounds.Top + (screen.Bounds.Height - h) / 2;

            if (Math.Abs(rect.Left - targetX) > 2 || Math.Abs(rect.Top - targetY) > 2)
            {
                Win32.SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    targetX,
                    targetY,
                    0,
                    0,
                    Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
            }
        }
        catch { }
    }

    public void RefreshNow()
    {
        var active = ReadActiveWindow();
        if (active.Handle != CurrentActiveWindow.Handle ||
            active.AppName != CurrentActiveWindow.AppName ||
            active.WindowTitle != CurrentActiveWindow.WindowTitle)
        {
            CurrentActiveWindow = active;
            ActiveWindowChanged?.Invoke(active);
        }

        var dockItems = BuildDockItems(active);
        CurrentDockItems = dockItems;
        DockItemsChanged?.Invoke(dockItems);
    }

    private Win32.RECT ResolveWindowScreenRect(IntPtr hwnd)
    {
        if (Win32.GetWindowRect(hwnd, out var r) && r.Left > -10000 && r.Top > -10000 &&
            (r.Right - r.Left) >= 120 && (r.Bottom - r.Top) >= 90)
        {
            _lastVisibleRects[hwnd] = r;
            return r;
        }

        if (_lastVisibleRects.TryGetValue(hwnd, out var cached) &&
            (cached.Right - cached.Left) >= 120 && (cached.Bottom - cached.Top) >= 90)
        {
            return cached;
        }

        var wp = new Win32.WINDOWPLACEMENT { length = Marshal.SizeOf<Win32.WINDOWPLACEMENT>() };
        if (Win32.GetWindowPlacement(hwnd, ref wp))
        {
            var nr = wp.rcNormalPosition;
            if ((wp.flags & Win32.WPF_RESTORETOMAXIMIZED) != 0)
            {
                var sc = System.Windows.Forms.Screen.FromRectangle(
                    new System.Drawing.Rectangle(nr.Left, nr.Top, Math.Max(1, nr.Right - nr.Left), Math.Max(1, nr.Bottom - nr.Top)));
                if (Win32.TryGetMonitorWorkArea(sc, out var work))
                    return work;
                return new Win32.RECT { Left = sc.Bounds.Left, Top = sc.Bounds.Top, Right = sc.Bounds.Right, Bottom = sc.Bounds.Bottom };
            }
            return nr;
        }

        return default;
    }

    private ActiveWindowInfo ReadActiveWindow()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero)
            return new ActiveWindowInfo { AppName = "Escritorio" };

        Win32.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == _ownPid)
            return CurrentActiveWindow; // Keep previous app name when interacting with MacBar itself

        string className = GetClassName(fg);
        if (className is "Progman" or "WorkerW")
            return new ActiveWindowInfo { Handle = fg, AppName = "Escritorio", WindowTitle = "Escritorio", ProcessId = pid };
        if (className.Equals("Shell_InputSwitchTopLevelWindow", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("Shell_InputSwitchTopLevelWorkspace", StringComparison.OrdinalIgnoreCase))
            return CurrentActiveWindow;

        string title = GetWindowTitle(fg);
        string? exePath = Win32.GetProcessPath(pid);
        string appName = GetFriendlyAppName(exePath, title, pid);
        var icon = IconHelper.GetIconForWindow(fg, exePath);

        return new ActiveWindowInfo
        {
            Handle = fg,
            AppName = appName,
            WindowTitle = title,
            ExecutablePath = exePath ?? "",
            ProcessId = pid,
            Icon = icon
        };
    }

    private List<DockItem> BuildDockItems(ActiveWindowInfo active)
    {
        // Enumerate all visible taskbar-worthy top-level windows
        var runningGroups = new Dictionary<string, (string Name, string ExePath, string Args, List<DockWindowEntry> Entries)>(StringComparer.OrdinalIgnoreCase);

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!IsTaskbarWindow(hwnd)) return true;

            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == _ownPid) return true;

            string? exePath = Win32.GetProcessPath(pid);
            string title = GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(exePath) && string.IsNullOrWhiteSpace(title))
                return true;

            string key = !string.IsNullOrWhiteSpace(exePath)
                ? exePath
                : $"pid:{pid}";

            // Separate UWP apps hosted by ApplicationFrameHost by AUMID / real child process / window title
            string? uwpAumid = null;
            if (!string.IsNullOrWhiteSpace(exePath) &&
                Path.GetFileNameWithoutExtension(exePath).Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            {
                uwpAumid = Win32.GetWindowAppUserModelId(hwnd);
                var (_, realChildExe) = Win32.ResolveUwpRealProcess(hwnd, pid);
                if (!string.IsNullOrWhiteSpace(realChildExe))
                    exePath = realChildExe;

                key = !string.IsNullOrWhiteSpace(uwpAumid)
                    ? $"uwp:{uwpAumid}"
                    : $"uwp:{title}";
            }

            if (!runningGroups.TryGetValue(key, out var group))
            {
                string name = !string.IsNullOrWhiteSpace(uwpAumid) && !string.IsNullOrWhiteSpace(title)
                    ? title
                    : GetFriendlyAppName(exePath, title, pid);
                string launchExe = !string.IsNullOrWhiteSpace(uwpAumid) ? "explorer.exe" : (exePath ?? "");
                string launchArgs = !string.IsNullOrWhiteSpace(uwpAumid) ? $"shell:AppsFolder\\{uwpAumid}" : "";
                group = (name, launchExe, launchArgs, new List<DockWindowEntry>());
                runningGroups[key] = group;
            }
            bool isMin = Win32.IsIconic(hwnd);
            if (!isMin && Win32.GetWindowRect(hwnd, out var visRect) && visRect.Left > -10000 &&
                (visRect.Right - visRect.Left) >= 120 && (visRect.Bottom - visRect.Top) >= 90)
            {
                _lastVisibleRects[hwnd] = visRect;
            }
            group.Entries.Add(new DockWindowEntry
            {
                Handle = hwnd,
                Title = string.IsNullOrWhiteSpace(title) ? group.Name : title,
                IsActive = hwnd == active.Handle,
                IsMinimized = isMin
            });
            return true;
        }, IntPtr.Zero);

        var items = new List<DockItem>();
        var matchedRunningKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 0. Windows 11 Start Button + optional WinFlow App Launcher & Virtual Desktops anchored on the left of the Dock
        items.Add(new DockItem
        {
            Kind = DockItemKind.StartButton,
            Id = "sys:start",
            Name = "Inicio"
        });
        if (_configService.Config.ShowDockAppLauncher)
        {
            items.Add(new DockItem
            {
                Kind = DockItemKind.AppLauncher,
                Id = "sys:apps",
                Name = "Aplicaciones"
            });
        }
        if (_configService.Config.ShowDockVirtualDesktops)
        {
            items.Add(new DockItem
            {
                Kind = DockItemKind.TaskView,
                Id = "sys:desktops",
                Name = "Escritorios"
            });
        }
        items.Add(new DockItem { Kind = DockItemKind.Separator, Id = "sep:start" });

        // 1. Pinned apps first
        foreach (var pinned in _configService.Config.PinnedApps)
        {
            string pinnedPath = Environment.ExpandEnvironmentVariables(pinned.Path);
            string pinnedArgs = pinned.Arguments ?? "";
            bool isStoreShellApp = pinnedArgs.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase);
            string pinnedFile = Path.GetFileNameWithoutExtension(pinnedPath);

            // Match running group by full path, exe filename, or friendly display name (prevents duplicates!)
            string? matchKey = runningGroups.Keys.FirstOrDefault(k =>
                (isStoreShellApp && string.Equals(runningGroups[k].Args, pinnedArgs, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(runningGroups[k].Name, pinned.Name, StringComparison.OrdinalIgnoreCase) ||
                runningGroups[k].Name.StartsWith(pinned.Name + " ", StringComparison.OrdinalIgnoreCase) ||
                pinned.Name.StartsWith(runningGroups[k].Name + " ", StringComparison.OrdinalIgnoreCase) ||
                (!isStoreShellApp &&
                 (string.Equals(k, pinnedPath, StringComparison.OrdinalIgnoreCase) ||
                  (!k.StartsWith("uwp:") && !k.StartsWith("pid:") &&
                   (string.Equals(Path.GetFileName(k), Path.GetFileName(pinnedPath), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileNameWithoutExtension(k), pinnedFile, StringComparison.OrdinalIgnoreCase) ||
                    (pinnedFile.Equals("wt", StringComparison.OrdinalIgnoreCase) && Path.GetFileNameWithoutExtension(k).Equals("WindowsTerminal", StringComparison.OrdinalIgnoreCase)) ||
                    (pinned.Name.Equals("Discord", StringComparison.OrdinalIgnoreCase) && Path.GetFileNameWithoutExtension(k).Equals("Discord", StringComparison.OrdinalIgnoreCase)))))));

            bool isRunning = matchKey is not null;
            List<DockWindowEntry> winEntries = isRunning ? runningGroups[matchKey!].Entries : [];
            List<IntPtr> hwnds = winEntries.Select(w => w.Handle).ToList();
            if (matchKey is not null) matchedRunningKeys.Add(matchKey);

            bool isActive = hwnds.Contains(active.Handle);

            var iconSource = isStoreShellApp
                ? IconHelper.GetIconForPath(pinnedArgs)
                : (isRunning && hwnds.Count > 0
                    ? IconHelper.GetIconForWindow(hwnds[0], pinnedPath)
                    : IconHelper.GetIconForPath(pinnedPath));

            items.Add(new DockItem
            {
                Kind = DockItemKind.App,
                Id = $"pin:{pinnedPath}|{pinnedArgs}",
                Name = pinned.Name,
                ExecutablePath = pinnedPath,
                Arguments = pinnedArgs,
                IsPinned = true,
                IsRunning = isRunning,
                IsActive = isActive,
                WindowHandles = hwnds,
                Windows = winEntries,
                Icon = iconSource
            });
        }

        // 2. Non-pinned running apps (separated by a divider if any exist)
        var unpinnedRunning = runningGroups
            .Where(kv => !matchedRunningKeys.Contains(kv.Key))
            .ToList();

        if (unpinnedRunning.Count > 0 && items.Count > 0)
        {
            items.Add(new DockItem { Kind = DockItemKind.Separator, Id = "sep:running" });
        }

        foreach (var (key, group) in unpinnedRunning)
        {
            var hwnds = group.Entries.Select(w => w.Handle).ToList();
            bool isUwpShell = group.Args.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase);
            var icon = isUwpShell
                ? (IconHelper.GetIconForPath(group.Args) ?? (hwnds.Count > 0 ? IconHelper.GetIconForWindow(hwnds[0], group.ExePath) : null))
                : (hwnds.Count > 0 ? IconHelper.GetIconForWindow(hwnds[0], group.ExePath) : IconHelper.GetIconForPath(group.ExePath));

            items.Add(new DockItem
            {
                Kind = DockItemKind.App,
                Id = $"run:{key}",
                Name = group.Name,
                ExecutablePath = group.ExePath,
                Arguments = group.Args,
                IsPinned = false,
                IsRunning = true,
                IsActive = hwnds.Contains(active.Handle),
                WindowHandles = hwnds,
                Windows = group.Entries,
                Icon = icon
            });
        }

        // 3. Divider + Recycle Bin (just like macOS Trash on the right)
        items.Add(new DockItem { Kind = DockItemKind.Separator, Id = "sep:trash" });
        items.Add(new DockItem
        {
            Kind = DockItemKind.RecycleBin,
            Id = "sys:trash",
            Name = "Papelera",
            RecycleBinItemCount = QueryRecycleBinCount()
        });

        return items;
    }

    private bool IsTaskbarWindow(IntPtr hwnd)
    {
        if (!Win32.IsWindowVisible(hwnd)) return false;

        // Exclude windows with an owner (dialogs, owned popups) unless explicitly WS_EX_APPWINDOW
        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        if ((exStyle & Win32.WS_EX_TOOLWINDOW) != 0) return false;

        IntPtr owner = Win32.GetWindow(hwnd, Win32.GW_OWNER);
        if (owner != IntPtr.Zero && (exStyle & Win32.WS_EX_APPWINDOW) == 0)
            return false;

        // Exclude cloaked UWP/virtual-desktop/background windows on Windows 11
        if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        string className = GetClassName(hwnd);
        if (IgnoredClasses.Contains(className)) return false;

        int titleLen = Win32.GetWindowTextLength(hwnd);
        if (titleLen == 0) return false;

        return true;
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        int len = Win32.GetWindowTextLength(hwnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        Win32.GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        Win32.GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetFriendlyAppName(string? exePath, string windowTitle, uint pid)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            string fileNoExt = Path.GetFileNameWithoutExtension(exePath);
            if (fileNoExt.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(windowTitle))
                return windowTitle;

            if (FriendlyNames.TryGetValue(fileNoExt, out string? friendly))
                return friendly;

            try
            {
                var info = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(info.ProductName) && info.ProductName.Length <= 28)
                    return info.ProductName.Trim();
                if (!string.IsNullOrWhiteSpace(info.FileDescription) && info.FileDescription.Length <= 28)
                    return info.FileDescription.Trim();
            }
            catch { }

            return fileNoExt;
        }

        if (!string.IsNullOrWhiteSpace(windowTitle))
            return windowTitle.Length > 28 ? windowTitle[..28] + "…" : windowTitle;

        try
        {
            return Process.GetProcessById((int)pid).ProcessName;
        }
        catch
        {
            return "Aplicación";
        }
    }

    public static long QueryRecycleBinCount()
    {
        try
        {
            var info = new Win32.SHQUERYRBINFO { cbSize = Marshal.SizeOf<Win32.SHQUERYRBINFO>() };
            if (Win32.SHQueryRecycleBin(null, ref info) == 0)
                return info.i64NumItems;
        }
        catch { }
        return 0;
    }

    public static void ActivateOrToggleItem(DockItem item)
    {
        if (item.Kind == DockItemKind.StartButton)
        {
            Win32.TriggerStartMenu();
            return;
        }

        if (item.Kind == DockItemKind.RecycleBin)
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true });
            }
            catch { }
            return;
        }

        if (item.WindowHandles.Count > 0)
        {
            IntPtr fg = Win32.GetForegroundWindow();
            IntPtr target = item.WindowHandles[0];

            // If one of this app's windows is already focused:
            // cycle to next window if multiple, or minimize if single
            int fgIdx = item.WindowHandles.IndexOf(fg);
            if (fgIdx >= 0)
            {
                if (item.WindowHandles.Count > 1)
                {
                    target = item.WindowHandles[(fgIdx + 1) % item.WindowHandles.Count];
                }
                else
                {
                    Win32.ShowWindow(fg, Win32.SW_MINIMIZE);
                    return;
                }
            }

            if (Win32.IsIconic(target))
                Win32.ShowWindow(target, Win32.SW_RESTORE);
            else
                Win32.ShowWindow(target, Win32.SW_SHOW);

            Win32.BringWindowToTop(target);
            Win32.SetForegroundWindow(target);
            return;
        }

        // Launch pinned app
        LaunchApp(item.ExecutablePath, item.Arguments);
    }

    public static void LaunchApp(string path, string arguments = "")
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string expanded = Environment.ExpandEnvironmentVariables(path);
            var psi = new ProcessStartInfo
            {
                FileName = expanded,
                Arguments = arguments,
                UseShellExecute = true
            };
            if (File.Exists(expanded))
            {
                string? dir = Path.GetDirectoryName(expanded);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    psi.WorkingDirectory = dir;
            }
            Process.Start(psi);
        }
        catch { }
    }

    public static void FocusWindow(IntPtr target)
    {
        if (target == IntPtr.Zero || !Win32.IsWindow(target)) return;
        if (Win32.IsIconic(target))
            Win32.ShowWindow(target, Win32.SW_RESTORE);
        else
            Win32.ShowWindow(target, Win32.SW_SHOW);

        Win32.BringWindowToTop(target);
        Win32.SetForegroundWindow(target);
    }

    public static void CloseWindow(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero && Win32.IsWindow(hwnd))
            Win32.PostMessage(hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    public static void CloseAppWindows(DockItem item)
    {
        foreach (IntPtr hwnd in item.WindowHandles)
        {
            if (Win32.IsWindow(hwnd))
                Win32.PostMessage(hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public static void EndAppTask(DockItem item)
    {
        int ownPid = Environment.ProcessId;
        var pids = new HashSet<uint>();

        foreach (IntPtr hwnd in item.WindowHandles)
        {
            if (!Win32.IsWindow(hwnd)) continue;
            Win32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0 && pid != (uint)ownPid)
                pids.Add(pid);
        }

        // Guard against killing explorer.exe desktop shell when ending Explorer folder windows
        string exeName = Path.GetFileNameWithoutExtension(item.ExecutablePath ?? "");
        if (exeName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
        {
            CloseAppWindows(item);
            return;
        }

        foreach (uint pid in pids)
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                if (proc.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                    continue;
                proc.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    public static void LaunchAsAdmin(string fileName, string arguments = "")
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch { }
    }

    public void Dispose()
    {
        _syncTimer.Stop();
        _debounceTimer.Stop();
        foreach (IntPtr h in _hooks)
        {
            Win32.UnhookWinEvent(h);
        }
        _hooks.Clear();
    }
}
