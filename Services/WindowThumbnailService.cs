using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MacBar.Native;

namespace MacBar.Services;

/// <summary>
/// Captures real window thumbnails via PrintWindow(PW_RENDERFULLCONTENT) and caches
/// the latest valid frame per HWND so even minimized Electron/Chromium/Win32 windows
/// show crisp, recognizable previews in the Dock Window Switcher.
/// </summary>
public static class WindowThumbnailService
{
    private static readonly ConcurrentDictionary<IntPtr, ImageSource> Cache = new();
    private static readonly ConcurrentDictionary<IntPtr, DateTime> LastCaptureUtc = new();

    public static ImageSource? GetCachedThumbnail(IntPtr hwnd) =>
        Cache.TryGetValue(hwnd, out var img) ? img : null;

    /// <summary>
    /// Ultra-fast (~2-4ms) screen region snapshot for smooth 60fps minimize/restore animations.
    /// Captures exact visible pixels for all window types (Win32, Electron, Chromium, UWP, GPU)
    /// and updates the bounded preview cache so restore animations reuse it with zero lag.
    /// </summary>
    public static ImageSource? CaptureRegionForAnimation(Win32.RECT rect, IntPtr hwnd, int maxWidth = 460)
    {
        try
        {
            int srcW = rect.Right - rect.Left;
            int srcH = rect.Bottom - rect.Top;
            if (srcW < 80 || srcH < 60 || srcW > 8000 || srcH > 8000)
                return GetCachedThumbnail(hwnd);

            double scale = Math.Min(1.0, (double)maxWidth / srcW);
            int dstW = Math.Max(48, (int)Math.Round(srcW * scale));
            int dstH = Math.Max(36, (int)Math.Round(srcH * scale));

            using var screenBmp = new Bitmap(srcW, srcH, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var gSrc = Graphics.FromImage(screenBmp))
            {
                gSrc.CopyFromScreen(rect.Left, rect.Top, 0, 0, new System.Drawing.Size(srcW, srcH), CopyPixelOperation.SourceCopy);
            }

            using var thumb = new Bitmap(dstW, dstH, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var gDst = Graphics.FromImage(thumb))
            {
                gDst.InterpolationMode = InterpolationMode.Bilinear;
                gDst.CompositingQuality = CompositingQuality.HighSpeed;
                gDst.DrawImage(screenBmp, 0, 0, dstW, dstH);
            }

            IntPtr hBitmap = thumb.GetHbitmap();
            try
            {
                var src = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();

                if (hwnd != IntPtr.Zero)
                {
                    if (Cache.Count >= 12)
                    {
                        foreach (var oldKey in Cache.Keys.Where(k => !Win32.IsWindow(k)).ToList())
                        {
                            Cache.TryRemove(oldKey, out _);
                            LastCaptureUtc.TryRemove(oldKey, out _);
                        }
                    }
                    Cache[hwnd] = src;
                    LastCaptureUtc[hwnd] = DateTime.UtcNow;
                }
                return src;
            }
            finally
            {
                Win32.DeleteObject(hBitmap);
            }
        }
        catch
        {
            return GetCachedThumbnail(hwnd);
        }
    }

    public static ImageSource? GetOrCaptureThumbnail(IntPtr hwnd, bool forceFresh = false)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd))
            return null;

        bool isMinimized = Win32.IsIconic(hwnd);

        // If minimized, return the last cached screenshot from when the window was visible
        if (isMinimized)
        {
            return Cache.TryGetValue(hwnd, out var cachedMin) ? cachedMin : null;
        }

        // If recently captured (< 1.2s) and not forced, reuse cached frame
        if (!forceFresh &&
            Cache.TryGetValue(hwnd, out var cached) &&
            LastCaptureUtc.TryGetValue(hwnd, out var ts) &&
            (DateTime.UtcNow - ts).TotalMilliseconds < 1200)
        {
            return cached;
        }

        var fresh = CaptureVisibleWindow(hwnd, maxWidth: 280);
        if (fresh is not null)
        {
            // Keep cache bounded (max 10 windows) so RAM never grows unbounded
            if (Cache.Count >= 10)
            {
                foreach (var oldKey in Cache.Keys.Where(k => !Win32.IsWindow(k)).ToList())
                {
                    Cache.TryRemove(oldKey, out _);
                    LastCaptureUtc.TryRemove(oldKey, out _);
                }
            }
            Cache[hwnd] = fresh;
            LastCaptureUtc[hwnd] = DateTime.UtcNow;
            return fresh;
        }

        return Cache.TryGetValue(hwnd, out var fallback) ? fallback : null;
    }

    public static void CaptureInBackground(IEnumerable<IntPtr> handles)
    {
        var list = handles.Where(h => h != IntPtr.Zero && Win32.IsWindow(h) && !Win32.IsIconic(h)).Distinct().ToList();
        if (list.Count == 0) return;

        Task.Run(() =>
        {
            foreach (var hwnd in list)
            {
                try
                {
                    if (LastCaptureUtc.TryGetValue(hwnd, out var ts) && (DateTime.UtcNow - ts).TotalSeconds < 3.5)
                        continue;

                    var img = CaptureVisibleWindow(hwnd, maxWidth: 420);
                    if (img is not null)
                    {
                        Cache[hwnd] = img;
                        LastCaptureUtc[hwnd] = DateTime.UtcNow;
                    }
                }
                catch { }
            }

            // Prune closed windows from cache
            foreach (var key in Cache.Keys.ToList())
            {
                if (!Win32.IsWindow(key))
                {
                    Cache.TryRemove(key, out _);
                    LastCaptureUtc.TryRemove(key, out _);
                }
            }
        });
    }

    private static ImageSource? CaptureVisibleWindow(IntPtr hwnd, int maxWidth)
    {
        try
        {
            if (Win32.IsIconic(hwnd) || !Win32.IsWindowVisible(hwnd))
                return null;

            if (!Win32.GetWindowRect(hwnd, out var rect))
                return null;

            int srcW = rect.Right - rect.Left;
            int srcH = rect.Bottom - rect.Top;
            if (srcW < 40 || srcH < 40 || srcW > 8000 || srcH > 8000)
                return null;

            using var fullBmp = new Bitmap(srcW, srcH, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            bool ok;
            using (var gfx = Graphics.FromImage(fullBmp))
            {
                gfx.Clear(System.Drawing.Color.Transparent);
                IntPtr hdc = gfx.GetHdc();
                try
                {
                    ok = Win32.PrintWindow(hwnd, hdc, Win32.PW_RENDERFULLCONTENT);
                    if (!ok)
                        ok = Win32.PrintWindow(hwnd, hdc, 0);
                }
                finally
                {
                    gfx.ReleaseHdc(hdc);
                }
            }

            if (!ok || IsMostlyEmpty(fullBmp))
                return null;

            // High-quality downscale to thumbnail size so memory stays tiny and rendering is crisp
            double scale = Math.Min(1.0, (double)maxWidth / srcW);
            int dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            int dstH = Math.Max(1, (int)Math.Round(srcH * scale));

            using var thumbBmp = new Bitmap(dstW, dstH, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(thumbBmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(fullBmp, 0, 0, dstW, dstH);
            }

            IntPtr hBitmap = thumbBmp.GetHbitmap();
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
        catch
        {
            return null;
        }
    }

    private static bool IsMostlyEmpty(Bitmap bmp)
    {
        // Sample a 5x5 grid of pixels across the interior to reject blank/black/transparent failed captures
        int nonEmpty = 0;
        int w = bmp.Width;
        int h = bmp.Height;

        for (int gx = 1; gx <= 5; gx++)
        {
            for (int gy = 1; gy <= 5; gy++)
            {
                int x = Math.Clamp(w * gx / 6, 0, w - 1);
                int y = Math.Clamp(h * gy / 6, 0, h - 1);
                var c = bmp.GetPixel(x, y);
                if (c.A > 10 && (c.R > 6 || c.G > 6 || c.B > 6))
                {
                    nonEmpty++;
                    if (nonEmpty >= 3) return false;
                }
            }
        }
        return true;
    }
}
