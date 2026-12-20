using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using MacBar.Native;
using Microsoft.Win32;

namespace MacBar.Services;

public class BackgroundTrayApp
{
    public string Name { get; set; } = "";
    public string Tooltip { get; set; } = "";
    public string ProcessName { get; set; } = "";
    public string ExecutablePath { get; set; } = "";
    public int ProcessId { get; set; }
    public ImageSource? Icon { get; set; }
}

/// <summary>
/// Discovers currently running background system-tray apps by cross-referencing Windows 11's
/// native HKCU\Control Panel\NotifyIconSettings registry entries against live running processes.
/// </summary>
public static class BackgroundAppsService
{
    private static readonly Dictionary<string, Func<string>> KnownFolderGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{6D809377-6AF0-444B-8957-A3773F02200E}"] = () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        ["{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}"] = () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        ["{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}"] = () => Environment.GetFolderPath(Environment.SpecialFolder.System),
        ["{F38BF404-1D43-42F2-9305-67DE0B28FC23}"] = () => Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        ["{905E63B6-C1BF-494E-B29C-65B732D3D21A}"] = () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        ["{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}"] = () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ["{3EB685DB-65F9-4CF6-A03A-E3EF65729F3D}"] = () => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        ["{62AB5D82-FDC1-4DC3-A9DD-070D1D495D97}"] = () => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
    };

    public static Task<List<BackgroundTrayApp>> GetRunningTrayAppsAsync()
    {
        var tcs = new TaskCompletionSource<List<BackgroundTrayApp>>();

        var sta = new Thread(() =>
        {
            try { tcs.TrySetResult(QueryOnSta()); }
            catch { tcs.TrySetResult([]); }
        })
        {
            IsBackground = true
        };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();

        return tcs.Task;
    }

    private static List<BackgroundTrayApp> QueryOnSta()
    {
        var runningByName = new Dictionary<string, (int Pid, string ExePath)>(StringComparer.OrdinalIgnoreCase);
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                string procName = proc.ProcessName;
                if (runningByName.ContainsKey(procName)) continue;
                string? path = Win32.GetProcessPath((uint)proc.Id);
                runningByName[procName] = (proc.Id, path ?? "");
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        var found = new Dictionary<string, BackgroundTrayApp>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root is not null)
            {
                foreach (string subName in root.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = root.OpenSubKey(subName);
                        if (sub is null) continue;

                        string? rawPath = sub.GetValue("ExecutablePath") as string;
                        string? tooltip = sub.GetValue("InitialTooltip") as string;
                        if (string.IsNullOrWhiteSpace(rawPath)) continue;

                        string resolvedPath = ResolveKnownFolderPath(rawPath);
                        string exeNoExt = Path.GetFileNameWithoutExtension(resolvedPath);
                        if (string.IsNullOrWhiteSpace(exeNoExt)) continue;

                        if (exeNoExt.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
                            exeNoExt.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                            exeNoExt.Equals("MoNotificationUx", StringComparison.OrdinalIgnoreCase) ||
                            exeNoExt.Equals("WinFlow", StringComparison.OrdinalIgnoreCase) ||
                            exeNoExt.Equals("MacBar", StringComparison.OrdinalIgnoreCase) ||
                            exeNoExt.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                            exeNoExt.Equals("SearchHost", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!string.IsNullOrWhiteSpace(tooltip) &&
                            tooltip.Trim().StartsWith("notifyIcon", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!runningByName.TryGetValue(exeNoExt, out var liveProc))
                            continue;

                        string finalPath = !string.IsNullOrWhiteSpace(liveProc.ExePath) && File.Exists(liveProc.ExePath)
                            ? liveProc.ExePath
                            : resolvedPath;

                        if (found.ContainsKey(exeNoExt)) continue;

                        string cleanTip = (tooltip ?? "").Replace("\r", " ").Replace("\n", " — ").Trim();
                        string displayName = !string.IsNullOrWhiteSpace(cleanTip)
                            ? cleanTip.Split('—', '-')[0].Trim()
                            : exeNoExt;
                        if (displayName.Length > 28) displayName = displayName[..28] + "…";

                        found[exeNoExt] = new BackgroundTrayApp
                        {
                            Name = string.IsNullOrWhiteSpace(displayName) ? exeNoExt : displayName,
                            Tooltip = string.IsNullOrWhiteSpace(cleanTip) ? exeNoExt : cleanTip,
                            ProcessName = exeNoExt,
                            ExecutablePath = finalPath,
                            ProcessId = liveProc.Pid,
                            Icon = IconHelper.GetIconForPath(finalPath, size: 48, cacheResult: false)
                        };
                    }
                    catch { }
                }
            }
        }
        catch { }

        return found.Values
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static void ActivateBackgroundApp(BackgroundTrayApp app)
    {
        try
        {
            // 1. Collect ALL PIDs of this process name (multi-process apps like Chrome/Epic/WhatsApp)
            var pids = new HashSet<uint>();
            if (!string.IsNullOrWhiteSpace(app.ProcessName))
            {
                foreach (var p in Process.GetProcessesByName(app.ProcessName))
                {
                    try { pids.Add((uint)p.Id); } catch { }
                    finally { p.Dispose(); }
                }
            }
            if (app.ProcessId > 0) pids.Add((uint)app.ProcessId);

            // 2. Look ONLY for a real top-level visible UI window (ignore 0x0 hidden/message/tool windows!)
            IntPtr realVisibleWindow = IntPtr.Zero;
            Win32.EnumWindows((hwnd, _) =>
            {
                if (!Win32.IsWindowVisible(hwnd)) return true;

                Win32.GetWindowThreadProcessId(hwnd, out uint pid);
                if (!pids.Contains(pid)) return true;

                long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
                if ((exStyle & Win32.WS_EX_TOOLWINDOW) != 0) return true;
                if (Win32.GetWindow(hwnd, Win32.GW_OWNER) != IntPtr.Zero && (exStyle & Win32.WS_EX_APPWINDOW) == 0) return true;
                if (Win32.GetWindowTextLength(hwnd) == 0) return true;

                if (Win32.GetWindowRect(hwnd, out var rc))
                {
                    if (!Win32.IsIconic(hwnd) && (rc.Right - rc.Left < 120 || rc.Bottom - rc.Top < 80))
                        return true;
                }

                realVisibleWindow = hwnd;
                return false;
            }, IntPtr.Zero);

            if (realVisibleWindow != IntPtr.Zero)
            {
                WindowTrackerService.FocusWindow(realVisibleWindow);
                return;
            }

            // 3. Special known tray apps whose main UI opens via URI or companion executable
            string proc = app.ProcessName ?? "";
            if (proc.Equals("SecurityHealthSystray", StringComparison.OrdinalIgnoreCase))
            {
                LaunchUri("windowsdefender:");
                return;
            }
            if (proc.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase))
            {
                LaunchUri("whatsapp:");
                return;
            }
            if (proc.Equals("ONENOTEM", StringComparison.OrdinalIgnoreCase) || proc.Equals("OneNote", StringComparison.OrdinalIgnoreCase))
            {
                LaunchUri("onenote:");
                return;
            }
            if (proc.Equals("FortiTray", StringComparison.OrdinalIgnoreCase) ||
                proc.Equals("FortiClient", StringComparison.OrdinalIgnoreCase))
            {
                // Prefer the official Start Menu shortcut (carries Fortinet's exact working dir & flags)
                string? lnk = FindStartMenuShortcut("FortiClient");
                if (lnk is not null)
                {
                    WindowTrackerService.LaunchApp(lnk);
                    return;
                }
                if (!string.IsNullOrEmpty(app.ExecutablePath))
                {
                    string? dir = Path.GetDirectoryName(app.ExecutablePath);
                    if (dir is not null)
                    {
                        string mainUi = Path.Combine(dir, "FortiClient.exe");
                        if (File.Exists(mainUi))
                        {
                            WindowTrackerService.LaunchApp(mainUi);
                            return;
                        }
                    }
                }
            }
            if (proc.Equals("OneDrive", StringComparison.OrdinalIgnoreCase))
            {
                string odFolder = Environment.GetEnvironmentVariable("OneDrive")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive");
                if (Directory.Exists(odFolder))
                {
                    WindowTrackerService.LaunchApp("explorer.exe", $"\"{odFolder}\"");
                    return;
                }
            }

            // 4. For MSIX/Store apps inside Program Files\WindowsApps, launch via shell:AppsFolder if possible
            if (!string.IsNullOrWhiteSpace(app.ExecutablePath) &&
                app.ExecutablePath.Contains(@"\Program Files\WindowsApps\", StringComparison.OrdinalIgnoreCase))
            {
                if (TryLaunchMsixByStartApps(app.Name, app.ProcessName))
                    return;
            }

            // 5. Standard single-instance desktop tray app: re-launching its .exe brings its window to front
            if (!string.IsNullOrWhiteSpace(app.ExecutablePath) && File.Exists(app.ExecutablePath))
            {
                WindowTrackerService.LaunchApp(app.ExecutablePath);
            }
        }
        catch { }
    }

    private static string? FindStartMenuShortcut(string keyword)
    {
        var dirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
        };
        foreach (string dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                var match = Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories)
                    .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Contains(keyword, StringComparison.OrdinalIgnoreCase) &&
                                         !Path.GetFileNameWithoutExtension(f).Contains("Uninstall", StringComparison.OrdinalIgnoreCase));
                if (match is not null) return match;
            }
            catch { }
        }
        return null;
    }

    private static bool TryLaunchMsixByStartApps(string name, string procName)
    {
        try
        {
            string query = string.IsNullOrWhiteSpace(name) ? procName : name;
            string safe = query.Replace("'", "''");
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -WindowStyle Hidden -Command \"$a = Get-StartApps | Where-Object {{ $_.Name -like '*{safe}*' }} | Select-Object -First 1; if ($a) {{ Start-Process explorer.exe ('shell:AppsFolder\\' + $a.AppID) }}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            return p is not null;
        }
        catch { return false; }
    }

    private static void LaunchUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true });
        }
        catch { }
    }

    public static void EndBackgroundApp(BackgroundTrayApp app)
    {
        int ownPid = Environment.ProcessId;
        if (!string.IsNullOrWhiteSpace(app.ProcessName) &&
            !app.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var proc in Process.GetProcessesByName(app.ProcessName))
            {
                try
                {
                    if (proc.Id != ownPid)
                        proc.Kill(entireProcessTree: true);
                }
                catch { }
                finally { proc.Dispose(); }
            }
            return;
        }

        if (app.ProcessId > 0 && app.ProcessId != ownPid)
        {
            try
            {
                using var proc = Process.GetProcessById(app.ProcessId);
                if (!proc.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    private static string ResolveKnownFolderPath(string raw)
    {
        string path = raw.Trim();
        foreach (var (guid, resolver) in KnownFolderGuids)
        {
            if (path.StartsWith(guid, StringComparison.OrdinalIgnoreCase))
            {
                string rest = path[guid.Length..].TrimStart('\\');
                return Path.Combine(resolver(), rest);
            }
        }
        return Environment.ExpandEnvironmentVariables(path);
    }
}
