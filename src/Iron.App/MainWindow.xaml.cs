using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Iron.App.Hosting;
using Iron.App.Presentation;

namespace Iron.App;

/// <summary>
/// The viewer, half-width and maximized placements follow the current monitor's work area and DPI.
/// A manual move or resize takes precedence on tray restore.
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
        Shell.PopupRequested += (_, _) => PopupRequested?.Invoke();
        SourceInitialized += (_, _) =>
        {
            HwndSource.FromHwnd(Handle)?.AddHook(WndProc);
            ApplyLayout();
        };
        StateChanged += (_, _) =>
        {
            UpdateVisibility();
            TrackPlacement();
        };
        IsVisibleChanged += (_, _) => UpdateVisibility();
        SizeChanged += (_, _) =>
        {
            TrackPlacement();
        };
        LocationChanged += (_, _) =>
        {
            TrackPlacement();
        };
    }

    /// <summary>Raised when the window is hidden to the tray (the app may show a hint once).</summary>
    public event EventHandler? HiddenToTray;
    public event Action? PopupRequested;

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

    internal void OnTrayClick(Action togglePopup)
    {
        // Unlike the refresh policy, a minimized taskbar window still counts as open.
        if (IsVisible && ShowInTaskbar)
            ShowFromTray();
        else
            togglePopup();
    }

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
        var next = PlacementRules.NextLayout(_layout);
        if (next == WindowLayout.Half && Native.ForWindow(Handle) is { } m && Native.WindowRect(Handle) is { } r)
        {
            // Half on the side the window is on now (right by default).
            _halfOnRight = !_userPlaced || (r.Left + r.Right) / 2 >= (m.WorkArea.Left + m.WorkArea.Right) / 2;
        }

        SetLayout(next);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.D0 or Key.NumPad0)
        {
            if (!e.IsRepeat) SetLayout(WindowLayout.Viewer);
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    public void SetLayout(WindowLayout layout, bool? rightHalf = null)
    {
        // Startup overrides and monitor changes must not rewrite the user's preference.
        _vm.PreferredLayout = layout;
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
        if (Handle == 0)
        {
            return;
        }

        if (_layout == WindowLayout.Full)
        {
            // Windows owns the non-client area and the maximize/restore interaction.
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
        var dpi = VisualTreeHelper.GetDpi(this);
        if (_layout == WindowLayout.Viewer)
        {
            var bounds = PlacementRules.ViewerBounds(work.Left, work.Top, work.Width, work.Height, dpi.DpiScaleX, dpi.DpiScaleY);
            Native.Move(Handle, bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            RememberApplied();
            return;
        }

        // Half of the work area, but never narrower than the window's minimum and never past the work area.
        var minPx = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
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

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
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
