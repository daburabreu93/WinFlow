using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using MacBar.Native;

namespace MacBar.Services;

public static class IconHelper
{
    private static readonly ConcurrentDictionary<string, ImageSource?> PathIconCache = new(StringComparer.OrdinalIgnoreCase);
    private static ImageSource? _appLogoIcon;

    public static ImageSource? GetAppLogoIcon()
    {
        if (_appLogoIcon is not null) return _appLogoIcon;
        try
        {
            var bmp = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/WinFlow.ico", UriKind.Absolute));
            if (bmp.CanFreeze) bmp.Freeze();
            _appLogoIcon = bmp;
            return _appLogoIcon;
        }
        catch { return null; }
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    private const uint SIIGBF_BIGGERSIZEOK = 0x00;
    private const uint SIIGBF_ICONONLY = 0x04;
    private static readonly Guid IID_IShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    // Known Windows 11 MSIX package prefixes for execution aliases in LocalAppData\Microsoft\WindowsApps
    private static readonly Dictionary<string, string> KnownMsixPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wt"] = "Microsoft.WindowsTerminal",
        ["windowsterminal"] = "Microsoft.WindowsTerminal",
        ["notepad"] = "Microsoft.WindowsNotepad",
        ["mspaint"] = "Microsoft.Paint",
        ["calc"] = "Microsoft.WindowsCalculator",
        ["snippingtool"] = "Microsoft.ScreenSketch",
        ["screensketch"] = "Microsoft.ScreenSketch",
        ["photos"] = "Microsoft.Windows.Photos",
        ["whatsapp"] = "5319275A.WhatsAppDesktop",
        ["onenote"] = "Microsoft.Office.OneNote"
    };

    public static ImageSource? GetIconForPath(string? path, int size = 64, bool cacheResult = true)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        if (cacheResult && PathIconCache.TryGetValue(path, out var existing) && existing is not null)
            return existing;

        var loaded = ExtractIconCore(path, size);
        if (cacheResult && loaded is not null)
            PathIconCache[path] = loaded;
        return loaded;
    }

    private static ImageSource? ExtractIconCore(string p, int size)
    {
        try
        {
            string resolved = Environment.ExpandEnvironmentVariables(p);

            // 0. Direct shell:AppsFolder\<AppID> icons via IShellItemImageFactory (works for Store/UWP & StartApps!)
            if (resolved.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                var shellIcon = TryGetShellItemIcon(resolved, size);
                if (shellIcon is not null) return shellIcon;

                const string prefix = "shell:AppsFolder\\";
                if (resolved.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string appId = resolved[prefix.Length..];
                    int under = appId.IndexOf('_');
                    if (under > 0)
                        return GetIconForPackagePrefix(appId[..under], cacheResult: false);
                }
                return null;
            }

            if (!File.Exists(resolved) && !Directory.Exists(resolved))
            {
                var onPath = ResolveOnPath(resolved);
                if (onPath is not null) resolved = onPath;
            }

            bool isWindowsAppsAlias = resolved.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase);
            bool isMsixPackage = resolved.Contains(@"\Program Files\WindowsApps\", StringComparison.OrdinalIgnoreCase);

            if (isWindowsAppsAlias || isMsixPackage)
            {
                var msixIcon = TryGetMsixPackageIcon(resolved);
                if (msixIcon is not null) return msixIcon;
            }

            if (!isWindowsAppsAlias && (File.Exists(resolved) || Directory.Exists(resolved)))
            {
                var shellBmp = TryGetShellItemIcon(resolved, size);
                if (shellBmp is not null) return shellBmp;
            }

            // 3. Fallback: SHGetFileInfo
            if (!isWindowsAppsAlias)
            {
                var shfi = new Win32.SHFILEINFO();
                IntPtr res = Win32.SHGetFileInfo(
                    resolved,
                    0,
                    ref shfi,
                    (uint)Marshal.SizeOf(shfi),
                    Win32.SHGFI_ICON | Win32.SHGFI_LARGEICON);

                if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
                {
                    try { return HIconToImageSource(shfi.hIcon); }
                    finally { Win32.DestroyIcon(shfi.hIcon); }
                }
            }

            // 4. Fallback for WindowsApps alias if package folder wasn't readable: try System32 equivalent
            if (isWindowsAppsAlias)
            {
                string fileName = Path.GetFileName(resolved);
                string sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), fileName);
                if (File.Exists(sys32))
                {
                    var sysIcon = TryGetShellItemIcon(sys32, 96);
                    if (sysIcon is not null) return sysIcon;
                }
            }

            if (File.Exists(resolved) && !isWindowsAppsAlias)
            {
                using var icon = Icon.ExtractAssociatedIcon(resolved);
                if (icon is not null)
                    return HIconToImageSource(icon.Handle);
            }
        }
        catch { }

        return null;
    }

    public static ImageSource? GetIconForWindow(IntPtr hwnd, string? exePath)
    {
        // 1. For UWP / ApplicationFrameHost windows (Microsoft Store, Settings, Calculator, Photos, etc.):
        //    resolve the real AppUserModelId via SHGetPropertyStoreForWindow OR real CoreWindow child process!
        bool isFrameHost = !string.IsNullOrWhiteSpace(exePath) &&
                           Path.GetFileNameWithoutExtension(exePath).Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase);

        if (isFrameHost)
        {
            string? aumid = Win32.GetWindowAppUserModelId(hwnd);
            if (!string.IsNullOrWhiteSpace(aumid))
            {
                var fromAumid = GetIconForPath($"shell:AppsFolder\\{aumid}");
                if (fromAumid is not null) return fromAumid;
            }

            Win32.GetWindowThreadProcessId(hwnd, out uint hostPid);
            var (_, realExe) = Win32.ResolveUwpRealProcess(hwnd, hostPid);
            if (!string.IsNullOrWhiteSpace(realExe))
            {
                var fromReal = GetIconForPath(realExe);
                if (fromReal is not null) return fromReal;
            }
        }

        // 2. For normal Win32 / Electron / MSIX executables, try path extraction first (crisp 64-96px icons)
        if (!string.IsNullOrWhiteSpace(exePath) && !isFrameHost)
        {
            var fromExe = GetIconForPath(exePath);
            if (fromExe is not null) return fromExe;
        }

        // 3. Also check window's AUMID even for non-ApplicationFrameHost modern apps
        string? directAumid = Win32.GetWindowAppUserModelId(hwnd);
        if (!string.IsNullOrWhiteSpace(directAumid))
        {
            var fromAumid = GetIconForPath($"shell:AppsFolder\\{directAumid}");
            if (fromAumid is not null) return fromAumid;
        }

        // 4. Fallback to window's own HICON
        try
        {
            IntPtr hIcon = IntPtr.Zero;
            Win32.SendMessageTimeout(hwnd, Win32.WM_GETICON, new IntPtr(Win32.ICON_BIG), IntPtr.Zero, Win32.SMTO_ABORTIFHUNG, 100, out hIcon);
            if (hIcon == IntPtr.Zero)
                Win32.SendMessageTimeout(hwnd, Win32.WM_GETICON, new IntPtr(Win32.ICON_SMALL2), IntPtr.Zero, Win32.SMTO_ABORTIFHUNG, 100, out hIcon);
            if (hIcon == IntPtr.Zero)
                hIcon = Win32.GetClassLongPtr(hwnd, Win32.GCL_HICON);
            if (hIcon == IntPtr.Zero)
                hIcon = Win32.GetClassLongPtr(hwnd, Win32.GCL_HICONSM);

            if (hIcon != IntPtr.Zero)
                return HIconToImageSource(hIcon);
        }
        catch { }

        return null;
    }

    private static ImageSource? TryGetShellItemIcon(string path, int size)
    {
        try
        {
            Guid iid = IID_IShellItemImageFactory;
            int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
            if (hr != 0 || factory is null) return null;

            try
            {
                // Try ICONONLY first, then allow thumbnail fallback (required for some MSIX/AppsFolder items)
                hr = factory.GetImage(new SIZE { cx = size, cy = size }, SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK, out IntPtr hBitmap);
                if (hr != 0 || hBitmap == IntPtr.Zero)
                    hr = factory.GetImage(new SIZE { cx = size, cy = size }, SIIGBF_BIGGERSIZEOK, out hBitmap);

                if (hr == 0 && hBitmap != IntPtr.Zero)
                {
                    try
                    {
                        var src = Imaging.CreateBitmapSourceFromHBitmap(
                            hBitmap,
                            IntPtr.Zero,
                            Int32Rect.Empty,
                            BitmapSizeOptions.FromEmptyOptions());
                        src.Freeze();
                        return src;
                    }
                    finally
                    {
                        Win32.DeleteObject(hBitmap);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch { }
        return null;
    }

    private static ImageSource? TryGetMsixPackageIcon(string exeOrAliasPath)
    {
        try
        {
            string? packageDir = FindPackageRoot(exeOrAliasPath);
            if (string.IsNullOrEmpty(packageDir) || !Directory.Exists(packageDir))
                return null;

            string manifestPath = Path.Combine(packageDir, "AppxManifest.xml");
            string? logoRelPath = null;

            if (File.Exists(manifestPath))
            {
                var doc = XDocument.Load(manifestPath);
                // Prefer VisualElements Square44x44Logo / Square150x150Logo, then Properties/Logo
                var visualElements = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "VisualElements");
                logoRelPath = visualElements?.Attribute("Square44x44Logo")?.Value
                           ?? visualElements?.Attribute("Square150x150Logo")?.Value
                           ?? doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Logo")?.Value;
            }

            string? bestPng = ResolveBestMsixLogoPng(packageDir, logoRelPath);
            if (!string.IsNullOrEmpty(bestPng) && File.Exists(bestPng))
            {
                return LoadPngImageSource(bestPng);
            }
        }
        catch { }
        return null;
    }

    private static string? FindPackageRoot(string path)
    {
        // Case A: Already inside C:\Program Files\WindowsApps\<PackageFolder>\...
        string winAppsRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        if (path.StartsWith(winAppsRoot, StringComparison.OrdinalIgnoreCase))
        {
            string? dir = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(dir) && dir.Length > winAppsRoot.Length)
            {
                if (File.Exists(Path.Combine(dir, "AppxManifest.xml")))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }
        }

        // Case B: Alias inside LocalAppData\Microsoft\WindowsApps\<name>.exe
        string exeNoExt = Path.GetFileNameWithoutExtension(path);
        if (KnownMsixPrefixes.TryGetValue(exeNoExt, out string? prefix))
        {
            // Check LocalAppData\Packages\<prefix>* or read via PowerShell Get-AppxPackage cache?
            // Even faster: Windows stores package install locations in registry under HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages
            var fromReg = FindPackagePathInRegistry(prefix);
            if (!string.IsNullOrEmpty(fromReg)) return fromReg;
        }

        return null;
    }

    public static ImageSource? GetIconForPackagePrefix(string packagePrefix, bool cacheResult = true)
    {
        if (string.IsNullOrWhiteSpace(packagePrefix)) return null;
        string key = $"pkg:{packagePrefix}";
        if (cacheResult && PathIconCache.TryGetValue(key, out var existing) && existing is not null)
            return existing;

        string? folder = FindPackagePathInRegistry(packagePrefix);
        if (string.IsNullOrEmpty(folder)) return null;
        var img = TryGetMsixPackageIcon(Path.Combine(folder, "AppxManifest.xml"));
        if (cacheResult && img is not null)
            PathIconCache[key] = img;
        return img;
    }

    private static string? FindPackagePathInRegistry(string packageNamePrefix)
    {
        try
        {
            const string regPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(regPath);
            if (root is null) return null;

            foreach (string subName in root.GetSubKeyNames())
            {
                if (!subName.StartsWith(packageNamePrefix + "_", StringComparison.OrdinalIgnoreCase))
                    continue;

                using var sub = root.OpenSubKey(subName);
                string? folder = sub?.GetValue("PackageRootFolder") as string;
                if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                    return folder;
            }
        }
        catch { }
        return null;
    }

    private static string? ResolveBestMsixLogoPng(string packageDir, string? relLogo)
    {
        if (!string.IsNullOrWhiteSpace(relLogo))
        {
            string full = Path.Combine(packageDir, relLogo.Replace('/', '\\'));
            if (File.Exists(full)) return full;

            string? dir = Path.GetDirectoryName(full);
            string baseName = Path.GetFileNameWithoutExtension(full);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                // Prefer unplated dark-friendly targetsize-48/64/96/256 or scale-200 PNGs!
                var candidates = Directory.EnumerateFiles(dir, $"{baseName}*.png")
                    .OrderByDescending(f => f.Contains("altform-unplated", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(f => f.Contains("targetsize-96", StringComparison.OrdinalIgnoreCase) || f.Contains("targetsize-64", StringComparison.OrdinalIgnoreCase) || f.Contains("targetsize-48", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(f => f.Contains("scale-200", StringComparison.OrdinalIgnoreCase) || f.Contains("scale-400", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(f => new FileInfo(f).Length)
                    .ToList();

                if (candidates.Count > 0) return candidates[0];
            }
        }

        // Fallback search in Assets folder
        string assetsDir = Path.Combine(packageDir, "Assets");
        if (Directory.Exists(assetsDir))
        {
            var any = Directory.EnumerateFiles(assetsDir, "*Logo*.png")
                .OrderByDescending(f => f.Contains("44x44", StringComparison.OrdinalIgnoreCase) && f.Contains("unplated", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => f.Contains("scale-200", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            if (any is not null) return any;
        }

        return null;
    }

    private static ImageSource? LoadPngImageSource(string pngPath)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 96;
            bmp.UriSource = new Uri(pngPath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private static ImageSource? HIconToImageSource(IntPtr hIcon)
    {
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
    }

    private static string? ResolveOnPath(string fileName)
    {
        if (Path.IsPathRooted(fileName)) return null;
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;

        foreach (string dir in pathEnv.Split(';'))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                string candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }
}
