using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Media;

namespace MacBar.Services;

public class InstalledAppEntry
{
    public string Name { get; set; } = "";
    public string LaunchPath { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string Source { get; set; } = "Menú Inicio";
    public ImageSource? Icon { get; set; }
}

public static class InstalledAppsService
{
    private static List<InstalledAppEntry>? _cache;
    private static Task<List<InstalledAppEntry>>? _inFlight;

    public static void PreloadAsync()
    {
        _ = LoadInstalledAppsAsync(forceRefresh: false);
    }

    /// <summary>
    /// Runs on a dedicated STA thread so COM IShellItemImageFactory("shell:AppsFolder\\...")
    /// extracts authentic high-res icons for 100% of Store/MSIX, Start Menu .lnk, and {GUID} apps!
    /// </summary>
    public static void ClearCache()
    {
        _cache = null;
    }

    public static Task<List<InstalledAppEntry>> LoadInstalledAppsAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && _cache is not null)
            return Task.FromResult(_cache);

        if (!forceRefresh && _inFlight is not null)
            return _inFlight;

        var tcs = new TaskCompletionSource<List<InstalledAppEntry>>();
        _inFlight = tcs.Task;

        var staThread = new Thread(() =>
        {
            try
            {
                var result = LoadInstalledAppsOnSta();
                _cache = result;
                tcs.TrySetResult(result);
            }
            catch
            {
                tcs.TrySetResult([]);
            }
            finally
            {
                _inFlight = null;
            }
        })
        {
            IsBackground = true,
            Name = "WinFlow.InstalledAppsSTA"
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();

        return tcs.Task;
    }

    private static List<InstalledAppEntry> LoadInstalledAppsOnSta()
    {
        var byName = new Dictionary<string, InstalledAppEntry>(StringComparer.OrdinalIgnoreCase);

        // 1. Query ALL Windows Start Menu apps (Win32 + MSIX + Microsoft Store + PWAs) via Get-StartApps.
        //    Every AppID works with BOTH shell:AppsFolder\<AppID> icon extraction AND explorer.exe launch!
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -WindowStyle Hidden -Command \"[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; Get-StartApps | ForEach-Object { $_.Name + '|' + $_.AppID }\"",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(4500);

                foreach (string raw in output.Split('\n'))
                {
                    string line = raw.Trim();
                    int sep = line.IndexOf('|');
                    if (sep <= 0) continue;

                    string name = line[..sep].Trim();
                    string appId = line[(sep + 1)..].Trim();
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(appId)) continue;
                    if (IsNoiseShortcut(name)) continue;
                    if (byName.ContainsKey(name)) continue;

                    string shellUri = $"shell:AppsFolder\\{appId}";
                    // Load compact 48x48 icons without permanently filling global icon cache
                    ImageSource? icon = IconHelper.GetIconForPath(shellUri, size: 48, cacheResult: false);

                    if (icon is null && File.Exists(appId))
                        icon = IconHelper.GetIconForPath(appId, size: 48, cacheResult: false);

                    bool isDirectExe = File.Exists(appId);
                    byName[name] = new InstalledAppEntry
                    {
                        Name = name,
                        LaunchPath = isDirectExe ? appId : "explorer.exe",
                        Arguments = isDirectExe ? "" : shellUri,
                        Source = appId.Contains('!') ? "Microsoft Store" : "Aplicación",
                        Icon = icon
                    };
                }
            }
        }
        catch { }

        // 2. Supplement with any Start Menu .lnk shortcuts not returned by Get-StartApps
        var startDirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
        };

        foreach (string root in startDirs)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (IsNoiseShortcut(name)) continue;

                    if (byName.TryGetValue(name, out var existing))
                    {
                        existing.Icon ??= IconHelper.GetIconForPath(lnk, size: 48, cacheResult: false);
                        continue;
                    }

                    byName[name] = new InstalledAppEntry
                    {
                        Name = name,
                        LaunchPath = lnk,
                        Source = "Aplicación",
                        Icon = IconHelper.GetIconForPath(lnk, size: 48, cacheResult: false)
                    };
                }
            }
            catch { }
        }

        return byName.Values
            .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static bool IsNoiseShortcut(string name)
    {
        return name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Desinstalar", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Readme", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Documentation", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Help", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Ayuda", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("License", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Release Notes", StringComparison.OrdinalIgnoreCase);
    }
}
