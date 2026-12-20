using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MacBar.Native;
using Microsoft.Win32;

namespace MacBar.Services;

public class VirtualDesktopItem
{
    public int Index { get; set; }
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string WallpaperPath { get; set; } = "";
    public bool IsCurrent { get; set; }
    public ImageSource? PreviewImage { get; set; }
}

/// <summary>
/// Reads Windows 11's native Virtual Desktops (names, order, active desktop, per-desktop wallpaper)
/// and caches compact 280px preview screenshots per desktop GUID for instant visual cards.
/// </summary>
public static class VirtualDesktopService
{
    private const string VdRegPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";
    private static readonly ConcurrentDictionary<Guid, ImageSource> DesktopSnapshotCache = new();
    private static readonly ConcurrentDictionary<string, ImageSource> WallpaperThumbCache = new(StringComparer.OrdinalIgnoreCase);

    public static List<VirtualDesktopItem> GetDesktops(bool captureCurrentScreen = false)
    {
        var result = new List<VirtualDesktopItem>();
        string defaultWallpaper = GetDefaultWallpaperPath();

        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(VdRegPath);
            if (root is null)
            {
                result.Add(new VirtualDesktopItem { Index = 0, Name = "Escritorio 1", WallpaperPath = defaultWallpaper, IsCurrent = true });
            }
            else
            {
                byte[]? allBytes = root.GetValue("VirtualDesktopIDs") as byte[];
                byte[]? curBytes = root.GetValue("CurrentVirtualDesktop") as byte[];

                Guid currentGuid = (curBytes is not null && curBytes.Length == 16)
                    ? new Guid(curBytes)
                    : Guid.Empty;

                if (allBytes is null || allBytes.Length < 16)
                {
                    result.Add(new VirtualDesktopItem { Index = 0, Id = currentGuid, Name = "Escritorio 1", WallpaperPath = defaultWallpaper, IsCurrent = true });
                }
                else
                {
                    int count = allBytes.Length / 16;
                    using var desktopsSub = root.OpenSubKey("Desktops");

                    for (int i = 0; i < count; i++)
                    {
                        var slice = new byte[16];
                        Array.Copy(allBytes, i * 16, slice, 0, 16);
                        var id = new Guid(slice);

                        string? customName = null;
                        string? customWall = null;
                        try
                        {
                            using var dKey = desktopsSub?.OpenSubKey($"{{{id:D}}}");
                            customName = dKey?.GetValue("Name") as string;
                            customWall = dKey?.GetValue("Wallpaper") as string;
                        }
                        catch { }

                        string displayName = string.IsNullOrWhiteSpace(customName)
                            ? $"Escritorio {i + 1}"
                            : customName.Trim();

                        string wall = !string.IsNullOrWhiteSpace(customWall) && File.Exists(customWall)
                            ? customWall
                            : defaultWallpaper;

                        result.Add(new VirtualDesktopItem
                        {
                            Index = i,
                            Id = id,
                            Name = displayName,
                            WallpaperPath = wall,
                            IsCurrent = currentGuid == Guid.Empty ? i == 0 : id == currentGuid
                        });
                    }

                    if (result.Count > 0 && !result.Any(d => d.IsCurrent))
                        result[0].IsCurrent = true;
                }
            }
        }
        catch
        {
            result.Clear();
            result.Add(new VirtualDesktopItem { Index = 0, Name = "Escritorio 1", WallpaperPath = defaultWallpaper, IsCurrent = true });
        }

        // Attach preview thumbnails (live compact screen capture for current desktop + cached or per-desktop wallpaper for others)
        foreach (var d in result)
        {
            if (d.IsCurrent && captureCurrentScreen)
            {
                var live = CapturePrimaryScreenThumbnail(maxWidth: 280);
                if (live is not null)
                {
                    if (d.Id != Guid.Empty)
                        DesktopSnapshotCache[d.Id] = live;
                    d.PreviewImage = live;
                    continue;
                }
            }

            if (d.Id != Guid.Empty && DesktopSnapshotCache.TryGetValue(d.Id, out var cachedSnap))
            {
                d.PreviewImage = cachedSnap;
            }
            else if (!string.IsNullOrWhiteSpace(d.WallpaperPath) && File.Exists(d.WallpaperPath))
            {
                d.PreviewImage = LoadWallpaperThumb(d.WallpaperPath);
            }
        }

        // Keep cache pruned to active desktops
        var liveIds = result.Select(r => r.Id).Where(id => id != Guid.Empty).ToHashSet();
        foreach (var k in DesktopSnapshotCache.Keys.ToList())
        {
            if (!liveIds.Contains(k))
                DesktopSnapshotCache.TryRemove(k, out _);
        }

        return result;
    }

    public static async Task SwitchToIndexAsync(int targetIndex)
    {
        var desktops = GetDesktops(captureCurrentScreen: false);
        int curIndex = desktops.FindIndex(d => d.IsCurrent);
        if (curIndex < 0) curIndex = 0;

        int delta = targetIndex - curIndex;
        if (delta == 0) return;

        bool goNext = delta > 0;
        int steps = Math.Abs(delta);

        for (int i = 0; i < steps; i++)
        {
            Win32.TriggerSwitchVirtualDesktop(goNext);
            if (i + 1 < steps)
                await Task.Delay(120);
        }
    }

    public static async Task CloseIndexAsync(int targetIndex)
    {
        await SwitchToIndexAsync(targetIndex);
        await Task.Delay(120);
        Win32.TriggerCloseVirtualDesktop();
    }

    private static string GetDefaultWallpaperPath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            string? path = key?.GetValue("WallPaper") as string;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return path;
        }
        catch { }
        return "";
    }

    private static ImageSource? LoadWallpaperThumb(string path)
    {
        if (WallpaperThumbCache.TryGetValue(path, out var existing))
            return existing;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 280;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();

            if (WallpaperThumbCache.Count > 6) WallpaperThumbCache.Clear();
            WallpaperThumbCache[path] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? CapturePrimaryScreenThumbnail(int maxWidth)
    {
        try
        {
            var screen = System.Windows.Forms.Screen.PrimaryScreen;
            if (screen is null) return null;

            int srcW = screen.Bounds.Width;
            int srcH = screen.Bounds.Height;
            if (srcW <= 0 || srcH <= 0) return null;

            double scale = Math.Min(1.0, (double)maxWidth / srcW);
            int dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            int dstH = Math.Max(1, (int)Math.Round(srcH * scale));

            using var full = new Bitmap(srcW, srcH, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var gFull = Graphics.FromImage(full))
            {
                gFull.CopyFromScreen(screen.Bounds.Left, screen.Bounds.Top, 0, 0, new System.Drawing.Size(srcW, srcH), CopyPixelOperation.SourceCopy);
            }

            using var thumb = new Bitmap(dstW, dstH, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using (var gThumb = Graphics.FromImage(thumb))
            {
                gThumb.InterpolationMode = InterpolationMode.HighQualityBicubic;
                gThumb.DrawImage(full, 0, 0, dstW, dstH);
            }

            IntPtr hBmp = thumb.GetHbitmap();
            try
            {
                var src = Imaging.CreateBitmapSourceFromHBitmap(
                    hBmp,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally
            {
                Win32.DeleteObject(hBmp);
            }
        }
        catch
        {
            return null;
        }
    }
}
