using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using Iron.App.Presentation;
using Iron.App.Views;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Iron.App.Hosting;

/// <summary>
/// The notification area icon, its tooltip and menu. The left click follows the main window's taskbar presence.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    public const string HintText = "IRON이 트레이에서 계속 실행 중입니다. 끄려면 트레이 아이콘 메뉴의 '완전 종료'를 누르세요.";

    private readonly ShellViewModel _vm;
    private readonly Forms.NotifyIcon _icon;
    private readonly Dictionary<StatusKind, Drawing.Icon> _icons = [];
    private Drawing.Icon? _currentIcon;
    private string? _currentTip;
    private bool _hintShown;

    /// <summary>The first hide to the tray in a session says once that IRON keeps running there.</summary>
    public void ShowHintOnce()
    {
        if (_hintShown)
        {
            return;
        }

        _hintShown = true;
        _icon.ShowBalloonTip(4000, "IRON", HintText, Forms.ToolTipIcon.None);
    }

    public TrayIcon(ShellViewModel vm, MainWindow window, Action togglePopup, Action exit)
    {
        _vm = vm;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("IRON 열기", null, (_, _) => window.ShowFromTray());
        menu.Items.Add("트레이 팝업", null, (_, _) => togglePopup());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("완전 종료", null, (_, _) => exit());
        _icon = new Forms.NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                window.OnTrayClick(togglePopup);
            }
        };
        _icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                window.ShowFromTray();
            }
        };
        vm.PropertyChanged += OnChanged;
        Update();
    }

    public void Dispose()
    {
        _vm.PropertyChanged -= OnChanged;
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        foreach (var icon in _icons.Values)
        {
            icon.Dispose();
        }

    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.TrayToolTip) or nameof(ShellViewModel.Status) or nameof(ShellViewModel.SignalState))
        {
            Update();
        }
    }

    private void Update()
    {
        var icon = IconFor(_vm.TrayStatus);
        if (!ReferenceEquals(_currentIcon, icon))
        {
            _currentIcon = icon;
            _icon.Icon = icon;
        }

        var tip = _vm.TrayToolTip;
        if (tip.Length > 127)
        {
            tip = tip[..127];
        }

        if (!string.Equals(_currentTip, tip, StringComparison.Ordinal))
        {
            _currentTip = tip;
            _icon.Text = tip;
        }
    }

    /// <summary>The app icon drawn at the tray's size, with the LED dot in the status color.</summary>
    private Drawing.Icon IconFor(StatusKind status)
    {
        if (_icons.TryGetValue(status, out var cached))
        {
            return cached;
        }

        var size = Math.Max(16, Forms.SystemInformation.SmallIconSize.Width);
        using var bitmap = new Drawing.Bitmap(size, size);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            var s = size / 32f;
            var light = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "SystemUsesLightTheme", 0) is 1;
            var asset = light ? "tray-on-light" : "tray-on-dark";
            using var stream = Application.GetResourceStream(new Uri(
                $"pack://application:,,,/Iron.App;component/Assets/{asset}.ico", UriKind.Absolute))!.Stream;
            using var symbol = new Drawing.Icon(stream, size, size);
            g.DrawIcon(symbol, new Drawing.Rectangle(0, 0, size, size));
            var led = status switch
            {
                StatusKind.Online => Drawing.Color.FromArgb(0x6F, 0x87, 0x43),
                StatusKind.Alert => Drawing.Color.FromArgb(0xC8, 0x3E, 0x2B),
                StatusKind.Loading => Drawing.Color.FromArgb(0xD4, 0x9A, 0x35),
                _ => Drawing.Color.FromArgb(0x66, 0x69, 0x63),
            };
            using var ledBrush = new Drawing.SolidBrush(led);
            if (status != StatusKind.Online)
            {
                g.FillEllipse(ledBrush, 23 * s, 0, 9 * s, 9 * s);
            }
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Drawing.Icon.FromHandle(handle);
            var icon = (Drawing.Icon)temporary.Clone();
            _icons[status] = icon;
            return icon;
        }
        finally
        {
            Native.DestroyIcon(handle);
        }
    }
}

/// <summary>The tray popup window: shown next to the taskbar of the monitor the pointer is on; hides when it loses focus.</summary>
internal sealed class TrayPopup : Window
{
    private readonly TrayView _view;
    private bool _positionQueued;
    private bool _anchored;

    public TrayPopup(ShellViewModel vm, Action open)
    {
        var view = _view = new TrayView { DataContext = vm };
        view.CloseRequested += (_, _) => Hide();
        view.OpenRequested += (_, _) =>
        {
            // Restore before hiding so this handover never briefly switches both surfaces to background mode.
            open();
            Hide();
        };
        Content = view;
        DataContext = vm;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        Title = "IRON";
        Left = -32000;
        Top = -32000;
        Deactivated += (_, _) => Hide();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) _anchored = false;
            vm.IsTrayPopupOpen = IsVisible;
        };
        DpiChanged += (_, _) => RepositionAfterLayout();
        SizeChanged += (_, _) => RepositionAfterLayout();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key is System.Windows.Input.Key.Escape or System.Windows.Input.Key.T)
            {
                Hide();
                e.Handled = true;
            }
        };
    }

    public void Toggle()
    {
        if (IsVisible)
        {
            Hide();
            return;
        }

        ShowNearTray();
    }

    public void ShowNearTray()
    {
        _anchored = true;
        Show();
        UpdateLayout();
        Position(Native.ForCursor());
        Activate();
        System.Windows.Input.Keyboard.Focus(_view);
        // Moving onto another display may change the DPI after the first measure/arrange.
        RepositionAfterLayout();
    }

    private void RepositionAfterLayout()
    {
        if (!IsVisible || !_anchored || _positionQueued)
        {
            return;
        }

        _positionQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            _positionQueued = false;
            if (IsVisible && _anchored)
            {
                Position(null);
            }
        });
    }

    private void Position(Native.Monitor? target)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if ((target ?? Native.ForWindow(hwnd)) is not { } monitor)
        {
            return;
        }

        // Monitor work areas are physical pixels. Only the WPF constraint uses DIP.
        var work = monitor.WorkArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var pad = (int)Math.Round(12 * dpi.DpiScaleX);
        var area = InstrumentPopup.Inset(work.Left, work.Top, work.Width, work.Height, pad);
        _view.MaxWidth = area.Width / dpi.DpiScaleX;
        _view.MaxHeight = area.Height / dpi.DpiScaleY;
        UpdateLayout();
        if (Native.WindowRect(hwnd) is { } current)
        {
            var next = area.Anchor(current.Width, current.Height,
                work.Left > monitor.Bounds.Left, work.Top > monitor.Bounds.Top);
            if (current.Left != next.Left || current.Top != next.Top || current.Width != next.Width || current.Height != next.Height)
            {
                Native.Move(hwnd, next.Left, next.Top, next.Width, next.Height);
            }
        }
    }
}
