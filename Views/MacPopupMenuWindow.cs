using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using MacBar.Native;
using MacBar.Services;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;

namespace MacBar.Views;

public class PopupMenuEntry
{
    public bool IsSeparator { get; init; }
    public string Label { get; init; } = "";
    public string Shortcut { get; init; } = "";
    public Action? Command { get; init; }
    public bool IsDanger { get; init; }

    public static PopupMenuEntry Separator => new() { IsSeparator = true };

    public PopupMenuEntry() { }

    public PopupMenuEntry(string label, Action command, string shortcut = "", bool isDanger = false)
    {
        Label = label;
        Command = command;
        Shortcut = shortcut;
        IsDanger = isDanger;
    }
}

/// <summary>
/// Sleek macOS-style frosted glass dropdown menu popup.
/// </summary>
public class MacPopupMenuWindow : Window
{
    private readonly ThemeService _themeService;
    private readonly System.Windows.Forms.Screen _screen;
    private readonly int _anchorPhysX;
    private readonly int _anchorPhysY;
    private readonly bool _anchorAbove;
    private IntPtr _hwnd;
    private bool _isClosing;

    public MacPopupMenuWindow(
        List<PopupMenuEntry> entries,
        ThemeService themeService,
        System.Windows.Forms.Screen screen,
        int anchorPhysX,
        int anchorPhysY,
        bool anchorAbovePoint = false)
    {
        _themeService = themeService;
        _screen = screen;
        _anchorPhysX = anchorPhysX;
        _anchorPhysY = anchorPhysY;
        _anchorAbove = anchorAbovePoint;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Opacity = 0;
        MultiMonitorPopupPositioner.PrePlaceOnScreen(this, _screen, _anchorPhysX, _anchorPhysY, 250, alignCenterX: false, anchorAbove: _anchorAbove);
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Segoe UI");

        var stack = new StackPanel { Margin = new Thickness(5) };

        foreach (var entry in entries)
        {
            if (entry.IsSeparator)
            {
                var sep = new Border
                {
                    Height = 1,
                    Margin = new Thickness(10, 4, 10, 4)
                };
                sep.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
                stack.Children.Add(sep);
                continue;
            }

            var grid = new Grid { MinWidth = 215 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var labelText = new TextBlock
            {
                Text = entry.Label,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            labelText.SetResourceReference(TextBlock.ForegroundProperty, entry.IsDanger ? "DangerBrush" : "PrimaryTextBrush");
            Grid.SetColumn(labelText, 0);
            grid.Children.Add(labelText);

            if (!string.IsNullOrEmpty(entry.Shortcut))
            {
                var sc = new TextBlock
                {
                    Text = entry.Shortcut,
                    FontSize = 11,
                    Margin = new Thickness(18, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                sc.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
                Grid.SetColumn(sc, 1);
                grid.Children.Add(sc);
            }

            var row = new Border
            {
                Child = grid,
                Padding = new Thickness(10, 6, 10, 6),
                CornerRadius = new CornerRadius(6),
                Background = WpfBrushes.Transparent,
                Cursor = System.Windows.Input.Cursors.Hand
            };

            row.MouseEnter += (_, _) =>
            {
                row.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                labelText.Foreground = WpfBrushes.White;
            };
            row.MouseLeave += (_, _) =>
            {
                row.Background = WpfBrushes.Transparent;
                labelText.SetResourceReference(TextBlock.ForegroundProperty, entry.IsDanger ? "DangerBrush" : "PrimaryTextBrush");
            };
            row.MouseLeftButtonUp += (_, _) =>
            {
                var cmd = entry.Command;
                // Keep foreground ownership while invoking cmd so newly opened windows (e.g. Settings) come to front!
                Opacity = 0;
                cmd?.Invoke();
                SafeClose();
            };

            stack.Children.Add(row);
        }

        var scroll = new ScrollViewer
        {
            MaxHeight = Math.Max(300, SystemParameters.PrimaryScreenHeight - 130),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };

        var shell = new Border
        {
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(10),
            Child = scroll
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
            RepositionPhysical();
            Opacity = 1;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
            {
                if (!_isClosing) RepositionPhysical();
            });
        };
        SizeChanged += (_, _) => { if (IsLoaded && !_isClosing) RepositionPhysical(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (!_isClosing) RepositionPhysical(); });

        Deactivated += (_, _) => SafeClose();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };
    }

    private void RepositionPhysical()
    {
        if (_hwnd == IntPtr.Zero || _isClosing || !IsLoaded || ActualWidth <= 1 || ActualHeight <= 1) return;
        var (targetSx, targetSy) = Win32.GetScreenDpiScale(_screen);
        int shadowPx = (int)Math.Round(10 * targetSx);
        int padPx = (int)Math.Round(4 * targetSx);

        // Always compute exact physical dimensions from WPF ActualWidth/ActualHeight at target DPI
        // (avoids stale pre-SizeToContent HWND height from GetWindowRect pushing short menus too high!)
        int wPx = (int)Math.Round(ActualWidth * targetSx);
        int hPx = (int)Math.Round(ActualHeight * targetSy);

        int x = _anchorPhysX - shadowPx;
        int y = _anchorAbove
            ? _anchorPhysY - hPx + shadowPx - padPx
            : _anchorPhysY - shadowPx + padPx;

        int minX = _screen.Bounds.Left;
        int maxX = Math.Max(minX, _screen.Bounds.Right - wPx);
        int minY = _screen.Bounds.Top;
        int maxY = Math.Max(minY, _screen.Bounds.Bottom - hPx);

        x = Math.Clamp(x, minX, maxX);
        y = Math.Clamp(y, minY, maxY);

        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, x, y, 0, 0, Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Opacity = 0; Hide(); Close(); } catch { }
    }
}
