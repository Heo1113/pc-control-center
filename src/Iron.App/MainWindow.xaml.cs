using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Iron.App.Hosting;
using Iron.App.Presentation;

namespace Iron.App;

/// <summary>
/// The IRON window. Two placements, both taken from the work area of the monitor the window is on at that moment (so
/// a taskbar, a second monitor or another DPI are followed, and no screen size is assumed): <see cref="WindowLayout.Full"/>
/// = maximized to exactly the work area (4K 175 %: 2194×1186 DIP), <see cref="WindowLayout.Half"/> = the left or right half
/// (1097×1186 DIP). Closing hides the window to the tray when the setting says so.
/// </summary>
public partial class MainWindow : Window
{
    private readonly ShellViewModel _vm;
    private WindowLayout _layout;
    private bool _halfOnRight = true;
    private bool _exiting;

    // Tray restore keeps the user's placement (PlacementRules): where the app last put the window, whether the user moved it
    // since, and the state to return to from minimized.
    private WindowPlacement? _applied;
    private bool _userPlaced;
    private WindowState _restoreState = WindowState.Maximized;

    public MainWindow(ShellViewModel vm, WindowLayout layout)
    {
        InitializeComponent();
        _vm = vm;
        _layout = layout;
        DataContext = vm;
        Shell.DataContext = vm;
        Shell.TrayRequested += (_, _) => HideToTray();
        Shell.LayoutToggleRequested += (_, _) => ToggleLayout();
        Shell.CloseRequested += (_, _) => Close();
        SourceInitialized += (_, _) =>
        {
            HwndSource.FromHwnd(Handle)?.AddHook(WndProc);
            ApplyLayout();
        };
        StateChanged += (_, _) =>
        {
            FitContentToWorkArea();
            UpdateVisibility();
            TrackPlacement();
        };
        IsVisibleChanged += (_, _) => UpdateVisibility();
        SizeChanged += (_, _) =>
        {
            FitContentToWorkArea();
            TrackPlacement();
        };
        LocationChanged += (_, _) =>
        {
            FitContentToWorkArea();
            TrackPlacement();
        };
        DpiChanged += (_, _) => FitContentToWorkArea();
    }

    /// <summary>Raised when the window is hidden to the tray (the app may show a hint once).</summary>
    public event EventHandler? HiddenToTray;

    /// <summary>Windows said devices changed or the PC resumed from sleep (the reason, in Korean): the disk list is out of date.</summary>
    public event Action<string>? DevicesOrPowerChanged;

    public nint Handle => new WindowInteropHelper(this).Handle;

    /// <summary>Hidden to the tray or minimized: the view model slows the window's refresh (the tray popup keeps it fast).</summary>
    private void UpdateVisibility() => _vm.IsWindowVisible = IsVisible && WindowState != WindowState.Minimized;

    public WindowLayout Layout => _layout;

    /// <summary>Closes for real (tray menu "완전 종료"), skipping the close-to-tray rule.</summary>
    public void CloseForExit()
    {
        _exiting = true;
        Close();
    }

    /// <summary>True once the user moved, resized, snapped or maximized the window away from the app's layout.</summary>
    public bool IsUserPlaced => _userPlaced;

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            // back to what it was before it was minimized (maximized stays maximized)
            WindowState = _restoreState;
        }

        if (PlacementRules.ReapplyLayout(_applied, _userPlaced))
        {
            ApplyLayout();
        }

        Activate();
    }

    /// <summary>The window's placement now; null while hidden, minimized or without a handle.</summary>
    public WindowPlacement? CurrentPlacement()
    {
        if (Handle == 0 || !IsVisible || WindowState == WindowState.Minimized || Native.WindowRect(Handle) is not { } r)
        {
            return null;
        }

        return new WindowPlacement(WindowState == WindowState.Maximized, r.Left, r.Top, r.Width, r.Height);
    }

    private void TrackPlacement()
    {
        if (WindowState != WindowState.Minimized)
        {
            _restoreState = WindowState;
        }

        if (CurrentPlacement() is { } now)
        {
            _userPlaced = PlacementRules.IsUserPlaced(_applied, now);
        }
    }

    /// <summary>A display, DPI or taskbar change: the app's layout follows the new work area, a user's placement is kept.</summary>
    private void ReapplyUnlessUserPlaced()
    {
        if (PlacementRules.ReapplyLayout(_applied, _userPlaced))
        {
            ApplyLayout();
        }
    }

    public void HideToTray()
    {
        Hide();
        HiddenToTray?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleLayout()
    {
        if (_layout == WindowLayout.Full && Native.ForWindow(Handle) is { } m && Native.WindowRect(Handle) is { } r)
        {
            // Half on the side the window is on now (right by default).
            _halfOnRight = (r.Left + r.Right) / 2 >= (m.WorkArea.Left + m.WorkArea.Right) / 2 || WindowState == WindowState.Maximized;
        }

        SetLayout(_layout == WindowLayout.Full ? WindowLayout.Half : WindowLayout.Full);
    }

    public void SetLayout(WindowLayout layout, bool? rightHalf = null)
    {
        _layout = layout;
        if (rightHalf is bool right)
        {
            _halfOnRight = right;
        }

        ApplyLayout();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && _vm?.CloseToTray == true)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        base.OnClosing(e);
    }

    private void ApplyLayout()
    {
        _vm.IsHalfWidth = _layout == WindowLayout.Half;
        if (Handle == 0)
        {
            return;
        }

        if (_layout == WindowLayout.Full)
        {
            // WM_GETMINMAXINFO (below) makes "maximized" exactly the work area of this window's monitor.
            WindowState = WindowState.Maximized;
            RememberApplied();
            return;
        }

        if (Native.ForWindow(Handle) is not { } monitor)
        {
            return;
        }

        WindowState = WindowState.Normal;
        var work = monitor.WorkArea;
        // Half of the work area, but never narrower than the window's minimum and never past the work area.
        var minPx = (int)Math.Ceiling(MinWidth * VisualTreeHelper.GetDpi(this).DpiScaleX);
        var width = Math.Min(work.Width, Math.Max(work.Width / 2, minPx));
        var x = _halfOnRight ? work.Right - width : work.Left;
        Native.Move(Handle, x, work.Top, width, work.Height);
        RememberApplied();
    }

    /// <summary>The placement the app just set: anything else later is the user's.</summary>
    private void RememberApplied()
    {
        if (Native.WindowRect(Handle) is { } r && WindowState != WindowState.Minimized)
        {
            _applied = new WindowPlacement(WindowState == WindowState.Maximized, r.Left, r.Top, r.Width, r.Height);
            _userPlaced = false;
        }
    }

    /// <summary>
    /// Windows places a maximized window a few pixels past the monitor's edges (its resize frame). With the custom title
    /// bar those pixels would cut the content, so the content is inset by exactly what lies outside the work area.
    /// </summary>
    private void FitContentToWorkArea()
    {
        var chrome = WindowChrome.GetWindowChrome(this);
        if (Handle == 0 || WindowState != WindowState.Maximized || Native.ForWindow(Handle) is not { } m || Native.WindowRect(Handle) is not { } r)
        {
            Shell.Margin = new Thickness(0);
            if (chrome is not null)
            {
                chrome.CaptionHeight = 44;
            }

            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var w = m.WorkArea;
        var inset = new Thickness(
            Math.Max(0, w.Left - r.Left) / dpi.DpiScaleX,
            Math.Max(0, w.Top - r.Top) / dpi.DpiScaleY,
            Math.Max(0, r.Right - w.Right) / dpi.DpiScaleX,
            Math.Max(0, r.Bottom - w.Bottom) / dpi.DpiScaleY);
        Shell.Margin = inset;
        if (chrome is not null)
        {
            chrome.CaptionHeight = 44 + inset.Top;
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case Native.WM_GETMINMAXINFO:
                Native.FitMaximizedToWorkArea(hwnd, lParam);
                break;
            case Native.WM_NCLBUTTONDBLCLK when wParam == Native.HTCAPTION:
                // Double-clicking the title bar switches full ↔ half instead of maximize ↔ restore.
                ToggleLayout();
                handled = true;
                break;
            case Native.WM_DPICHANGED:
            case Native.WM_DISPLAYCHANGE:
            case Native.WM_SETTINGCHANGE when wParam == Native.SPI_SETWORKAREA:
                // Another monitor, DPI or taskbar: place the window again once Windows and WPF are done.
                Dispatcher.BeginInvoke(DispatcherPriority.Background, ReapplyUnlessUserPlaced);
                break;
            case Native.WM_DEVICECHANGE:
                DevicesOrPowerChanged?.Invoke("장치 변경");
                break;
            case Native.WM_POWERBROADCAST when wParam == Native.PBT_APMRESUMEAUTOMATIC || wParam == Native.PBT_APMRESUMESUSPEND:
                DevicesOrPowerChanged?.Invoke("절전 복귀");
                break;
        }

        return 0;
    }
}
