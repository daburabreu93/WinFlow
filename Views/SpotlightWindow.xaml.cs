using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using MacBar.Models;
using MacBar.Native;
using MacBar.Services;

namespace MacBar.Views;

public partial class SpotlightWindow : Window
{
    private readonly SpotlightIndexService _indexService;
    private readonly Action _openSettings;
    private readonly Action _toggleTheme;
    private readonly Action _toggleTaskbar;
    private readonly System.Windows.Forms.Screen _screen;
    private IntPtr _hwnd;
    private bool _isClosing;

    public SpotlightWindow(
        SpotlightIndexService indexService,
        Action openSettings,
        Action toggleTheme,
        Action toggleTaskbar)
    {
        InitializeComponent();

        _indexService = indexService;
        _openSettings = openSettings;
        _toggleTheme = toggleTheme;
        _toggleTaskbar = toggleTaskbar;
        _screen = Win32.GetCursorPos(out var curPt)
            ? System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(curPt.X, curPt.Y))
            : System.Windows.Forms.Screen.PrimaryScreen!;

        Opacity = 0;
        MultiMonitorPopupPositioner.PrePlaceOnScreen(this, _screen, estimatedWidthDip: 640);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32.MakeToolWindow(_hwnd);
            Win32.DisableDwmTransitions(_hwnd);
        };

        Loaded += (_, _) =>
        {
            RepositionPhysical();
            Opacity = 1;
            if (_hwnd != IntPtr.Zero)
                Win32.SetForegroundWindow(_hwnd);
            Activate();
            SearchBox.Focus();
        };

        SizeChanged += (_, _) => { if (IsLoaded && !_isClosing) RepositionPhysical(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (!_isClosing) RepositionPhysical(); });
        Deactivated += (_, _) => SafeClose();
    }

    private void RepositionPhysical()
    {
        if (_hwnd == IntPtr.Zero || _isClosing) return;
        var (sx, sy) = Win32.GetScreenDpiScale(_screen);
        int anchorX = _screen.Bounds.Left + _screen.Bounds.Width / 2;
        int anchorY = _screen.Bounds.Top + Math.Max((int)Math.Round(70 * sy), (int)Math.Round(_screen.Bounds.Height * 0.18));
        MultiMonitorPopupPositioner.Place(this, _hwnd, _screen, anchorX, anchorY, alignCenterX: true, anchorAbove: false);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string text = SearchBox.Text;
        PlaceholderText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;

        var items = _indexService.Search(text, _openSettings, _toggleTheme, _toggleTaskbar);
        ResultsList.ItemsSource = items;

        bool hasResults = items.Count > 0;
        ResultsDivider.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
        ResultsList.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;

        if (hasResults)
            ResultsList.SelectedIndex = 0;
    }

    private void SearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SafeClose();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && ResultsList.Items.Count > 0)
        {
            ResultsList.SelectedIndex = Math.Min(ResultsList.Items.Count - 1, ResultsList.SelectedIndex + 1);
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && ResultsList.Items.Count > 0)
        {
            ResultsList.SelectedIndex = Math.Max(0, ResultsList.SelectedIndex - 1);
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            LaunchSelected();
            e.Handled = true;
        }
    }

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => LaunchSelected();

    private void ResultsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ResultsList.SelectedItem is SpotlightItem)
            LaunchSelected();
    }

    private void LaunchSelected()
    {
        if (ResultsList.SelectedItem is SpotlightItem item)
        {
            SafeClose();
            SpotlightIndexService.Execute(item);
        }
    }

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Opacity = 0; Hide(); Close(); } catch { }
    }
}
