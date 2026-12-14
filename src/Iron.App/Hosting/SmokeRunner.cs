using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Iron.App.Presentation;

namespace Iron.App.Hosting;

/// <summary>
/// --smoke-test DIR: drives the real window (not an offscreen copy) through every visible tab with the external devices hidden
/// and shown, the presets (real-like included), one to four GPUs, the USB handover, the 1.5 s flash, both placements, the tray
/// popup and close-to-tray (the settings file is never read or written); saves what the window shows at the
/// monitor's own DPI, the window and work-area rectangles, layout issues and binding errors; then exits.
/// </summary>
internal sealed class SmokeRunner
{
    private readonly MainWindow _window;
    private readonly ShellViewModel _vm;
    private readonly TrayPopup _popup;
    private readonly string _dir;
    private readonly Action<int> _exit;
    private readonly BindingErrorListener _errors = BindingErrorListener.Attach();
    private readonly List<object> _steps = [];
    private readonly Queue<(string Name, TimeSpan Wait, Action Act, bool Capture)> _plan = new();
    private readonly DispatcherTimer _timer;
    private int _issues;

    public SmokeRunner(MainWindow window, ShellViewModel vm, TrayPopup popup, string dir, Action<int> exit)
    {
        _window = window;
        _vm = vm;
        _popup = popup;
        _dir = Path.GetFullPath(dir);
        _exit = exit;
        Directory.CreateDirectory(_dir);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        _timer.Tick += (_, _) => Step();
        Plan();
    }

    public void Start() => _timer.Start();

    private void Plan()
    {
        var quick = TimeSpan.FromMilliseconds(900);
        foreach (var layout in new[] { "full", "half" })
        {
            var place = layout == "full" ? (Action)(() => _window.SetLayout(WindowLayout.Full)) : () => _window.SetLayout(WindowLayout.Half, rightHalf: true);

            // default: external devices hidden (three tabs), then every visible tab
            Add($"{layout}-overview-normal", TimeSpan.FromSeconds(layout == "full" ? 0.9 : 2), () =>
            {
                place();
                _vm.ShowExternalDevices = false;
                _vm.ApplyPreset("normal");
                _vm.SelectTab("overview");
            });
            foreach (var tab in new[] { "processes", "settings" })
            {
                Add($"{layout}-{tab}", quick, () => _vm.SelectTab(tab));
            }

            Add($"{layout}-settings-diagnostics", quick, () => _vm.OpenDiagnostics());
            Add($"{layout}-overview-real-like", TimeSpan.FromSeconds(2), () => { _vm.SelectTab("overview"); _vm.ApplyPreset("real-like"); });
            Add($"{layout}-overview-alert", TimeSpan.FromSeconds(4), () => _vm.ApplyPreset("alert"));
            Add($"{layout}-overview-disconnected", quick, () => _vm.ApplyPreset("disconnected"));
            Add($"{layout}-overview-loading", quick, () => _vm.ApplyPreset("loading"));
            Add($"{layout}-overview-4gpu", TimeSpan.FromSeconds(1.5), () => { _vm.ApplyPreset("normal"); _vm.SetMockGpus("4"); });
            Add($"{layout}-overview-1gpu", TimeSpan.FromSeconds(1.5), () => _vm.SetMockGpus("1"));

            // external devices shown: five tabs, the USB handover and the 1.5 s flash
            Add($"{layout}-overview-external", TimeSpan.FromSeconds(1.5), () => { _vm.SetMockGpus("2"); _vm.ShowExternalDevices = true; });
            foreach (var tab in new[] { "processes", "power", "devices", "settings" })
            {
                Add($"{layout}-external-{tab}", quick, () => _vm.SelectTab(tab));
            }

            Add($"{layout}-overview-external-alert", TimeSpan.FromSeconds(4), () => { _vm.SelectTab("overview"); _vm.ApplyPreset("alert"); });
            Add($"{layout}-overview-usb-released", TimeSpan.FromSeconds(1.5), () => _vm.ToggleUsb());
            Add($"{layout}-power-usb-released", quick, () => _vm.SelectTab("power"));
            Add($"{layout}-overview-usb-resumed", TimeSpan.FromSeconds(1.5), () => { _vm.ToggleUsb(); _vm.SelectTab("overview"); });
            Add($"{layout}-overview-flash", TimeSpan.FromMilliseconds(500), () => { _vm.ApplyPreset("normal"); _vm.FlashImbalance(); });
            Add($"{layout}-external-off-from-power", quick, () => { _vm.SelectTab("power"); _vm.ShowExternalDevices = false; });
        }

        // settings › 진단: the summary on screen and its accessible name are the current reading, not the first one
        Add("diagnostics-open", TimeSpan.FromSeconds(3), () => { _window.SetLayout(WindowLayout.Full); _vm.SelectTab("settings"); _vm.OpenDiagnostics(); });
        Add("diagnostics-summary-current", TimeSpan.Zero, CheckDiagnosticsSummary, capture: false);
        Add("diagnostics-close", quick, () => _vm.SelectTab("overview"), capture: false);

        if (_vm.IsMockSource) PlanMonitorChecks(quick);
        Add("tray-popup", quick, () => _popup.ShowNearTray(), capture: false);
        Add("close-to-tray", quick, () => { _popup.Hide(); _window.Close(); }, capture: false);
        Add("show-from-tray", quick, () => _window.ShowFromTray());

        // tray restore keeps the placement: the app's ◧ half, a size set by hand, maximized by the user, minimized, Windows Snap
        PlacementRoundTrip("restore-half-button", () => _window.SetLayout(WindowLayout.Half, rightHalf: true));
        PlacementRoundTrip("restore-custom-size", () =>
        {
            if (Native.ForWindow(_window.Handle) is { } m)
            {
                var w = m.WorkArea;
                Native.Move(_window.Handle, w.Left + w.Width / 8, w.Top + w.Height / 10, w.Width * 5 / 8, w.Height * 3 / 4);
            }
        });
        PlacementRoundTrip("restore-user-maximized", () => _window.WindowState = WindowState.Maximized);
        var snapSent = false;
        PlacementRoundTrip("restore-snap-left", () =>
        {
            _window.SetLayout(WindowLayout.Half, rightHalf: true);
            _window.Activate();
            snapSent = Native.SnapLeft(_window.Handle);
        }, settle: TimeSpan.FromSeconds(1.5));
        Add("snap-observation", TimeSpan.Zero, () =>
        {
            var matched = Native.ForWindow(_window.Handle) is { } m && Native.WindowRect(_window.Handle) is { } r
                && Math.Abs(m.WorkArea.Left - r.Left) < 32 && Math.Abs(m.WorkArea.Width / 2 - r.Width) < 48;
            _steps.Add(new { step = "native-snap-observation", snapSent, leftHalfObserved = snapSent && matched });
        }, capture: false);
        Add("restore-minimized-maximized-before", quick, () =>
        {
            _window.WindowState = WindowState.Maximized;
            _window.WindowState = WindowState.Minimized;
        }, capture: false);
        Add("restore-minimized-maximized-hide", quick, () => _window.Close(), capture: false);
        Add("restore-minimized-maximized-show", quick, () => _window.ShowFromTray(), capture: false);
        Add("restore-minimized-maximized-check", TimeSpan.Zero, () =>
        {
            var ok = _window.IsVisible && _window.WindowState == WindowState.Maximized;
            Placement("restore-minimized-maximized", ok, "최대화 → 최소화 → 트레이 → 복귀", "Maximized", _window.WindowState.ToString(), null);
        }, capture: false);
        Add("restore-back-to-full", quick, () => _window.SetLayout(WindowLayout.Full), capture: false);
        Add("done", TimeSpan.Zero, Finish, capture: false);
    }

    private void Add(string name, TimeSpan wait, Action act, bool capture = true) => _plan.Enqueue((name, wait, act, capture));

    private void PlanMonitorChecks(TimeSpan wait)
    {
        var shell = _window.Shell;
        var processes = _vm.Processes;
        Add("narrow-window", wait, () =>
        {
            _vm.SelectTab("overview");
            _vm.ApplyPreset("normal");
            _vm.SetMockGpus("2");
            _window.WindowState = WindowState.Normal;
            _window.Width = 720;
            _window.Height = 692;
        });
        Add("pid-search", wait, () =>
        {
            shell.ProcessPane.FocusSearch();
            shell.ProcessPane.Search.SetCurrentValue(TextBox.TextProperty, "18421");
        });
        Add("pid-retain", wait, () =>
        {
            _vm.Tick();
            var id = processes.Selected?.Pid;
            Placement("pid-retained", id == 18421 && processes.Rows.Count == 1, "PID 검색 후 갱신", "18421", id?.ToString() ?? "—", null);
            processes.Search = "";
            _vm.IsTrend = true;
            shell.Timeline.MoveKey(Key.Home);
            shell.Timeline.MoveKey(Key.Right);
        });
        Add("restore-monitor", wait, () =>
        {
            _vm.IsTrend = false;
            _window.SetLayout(WindowLayout.Half);
            processes.Search = "18420";
            _window.HideToTray();
            _popup.ShowNearTray();
        }, capture: false);
        Add("invoke-gpu-leader", wait, () =>
        {
            // Exercise the real WPF button peer in this process. No UI automation of any other program.
            var leader = Descendants(_popup).OfType<Button>().Single(b => b.IsEnabled &&
                System.Windows.Automation.AutomationProperties.GetName(b).Contains("PID 18421", StringComparison.Ordinal));
            var peer = UIElementAutomationPeer.CreatePeerForElement(leader);
            if (peer?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
                throw new InvalidOperationException("트레이 프로세스 단추를 실행할 수 없습니다.");
            invoke.Invoke();
        }, capture: false);
        Add("verify-gpu-leader", wait, () =>
        {
            var recovered = _window.IsVisible && !_popup.IsVisible && _vm.IsProcesses && processes.DetailOpen &&
                processes.Search == "" && processes.Selected?.Pid == 18421 && processes.Filter == _vm.Gpus[1].Name;
            Placement("tray-gpu-pid", recovered, "트레이 GPU 1 → PID", "18421", processes.Selected?.Pid.ToString() ?? "—", _window.IsUserPlaced);
        });
        Add("normal-monitor", wait, () =>
        {
            processes.Filter = ProcessListViewModel.All;
            _vm.SelectTab("overview");
            _window.SetLayout(WindowLayout.Full);
        }, capture: false);
    }

    /// <summary>Place the window, note where it is, hide it to the tray, show it again: it must come back exactly there.</summary>
    private void PlacementRoundTrip(string name, Action place, TimeSpan? settle = null)
    {
        WindowPlacement? before = null;
        Add($"{name}-place", settle ?? TimeSpan.FromMilliseconds(900), place, capture: false);
        Add($"{name}-hide", TimeSpan.FromMilliseconds(900), () =>
        {
            before = _window.CurrentPlacement();
            _window.Close(); // close-to-tray
        }, capture: false);
        Add($"{name}-show", TimeSpan.FromMilliseconds(900), () => _window.ShowFromTray());
        Add($"{name}-check", TimeSpan.Zero, () =>
        {
            var after = _window.CurrentPlacement();
            var ok = before is not null && after == before;
            Placement(name, ok, "배치 → 트레이 → 복귀", Describe(before), Describe(after), _window.IsUserPlaced);
        }, capture: false);
    }

    private static string Describe(WindowPlacement? p) =>
        p is not { } x ? "없음" : x.Maximized ? "Maximized" : $"{x.Left},{x.Top} {x.Width}x{x.Height}";

    private void Placement(string name, bool ok, string what, string expected, string actual, bool? userPlaced)
    {
        if (!ok)
        {
            _issues++;
        }

        _steps.Add(new { step = name, placement = what, expected, actual, userPlaced, ok });
    }

    private void CheckDiagnosticsSummary()
    {
        var expected = _vm.SourceDescription;
        var block = Descendants(_window).OfType<System.Windows.Controls.TextBlock>()
            .FirstOrDefault(b => System.Windows.Data.BindingOperations.GetBindingExpression(b, System.Windows.Controls.TextBlock.TextProperty)
                ?.ParentBinding.Path?.Path == nameof(ShellViewModel.SourceDescription));
        var shown = block?.Text;
        var accessible = block is null ? null : System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(block)?.GetName();
        var ok = block is not null && shown == expected && accessible == expected;
        if (!ok)
        {
            _issues++;
        }

        _steps.Add(new { step = "diagnostics-summary-current", expected, shown, accessible, ok });
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child))
            {
                yield return d;
            }
        }
    }

    private DateTimeOffset _due = DateTimeOffset.MinValue;
    private (string Name, TimeSpan Wait, Action Act, bool Capture)? _current;

    private void Step()
    {
        if (_current is { } current)
        {
            if (DateTimeOffset.Now < _due)
            {
                return;
            }

            Record(current.Name, current.Capture);
            _current = null;
        }

        if (_plan.Count == 0)
        {
            return;
        }

        var next = _plan.Dequeue();
        try
        {
            next.Act();
        }
        catch (Exception ex)
        {
            _steps.Add(new { step = next.Name, error = ex.ToString() });
            _issues++;
        }

        _current = next;
        _due = DateTimeOffset.Now + next.Wait;
    }

    private void Record(string name, bool capture)
    {
        var hwnd = _window.Handle;
        var rect = Native.WindowRect(hwnd);
        var monitor = Native.ForWindow(hwnd);
        var dpi = VisualTreeHelper.GetDpi(_window).PixelsPerDip;
        object? popupRect = null;
        if (name == "tray-popup")
        {
            var r = Native.WindowRect(new System.Windows.Interop.WindowInteropHelper(_popup).Handle);
            popupRect = r is { } p ? new { p.Left, p.Top, p.Right, p.Bottom } : null;
            Save(_popup.Content as FrameworkElement, Path.Combine(_dir, "live-tray-popup.png"));
        }

        List<LayoutIssue> issues = [];
        string? file = null;
        if (capture && _window.IsVisible && _window.Content is FrameworkElement content && content.ActualWidth > 0)
        {
            file = $"live-{name}.png";
            Save(content, Path.Combine(_dir, file));
            issues = LayoutAudit.Check(content);
            _issues += issues.Count;
        }

        if (name == "close-to-tray" && (_window.IsVisible || Application.Current.MainWindow is null))
        {
            _issues++;
            issues.Add(new LayoutIssue("close-to-tray", "창이 숨겨지지 않았거나 앱이 끝났습니다", 0, 0, ""));
        }

        _steps.Add(new
        {
            step = name,
            file,
            windowVisible = _window.IsVisible,
            windowState = _window.WindowState.ToString(),
            layout = _vm.Layout.ToString(),
            status = _vm.StatusText,
            pixelsPerDip = dpi,
            windowPx = rect is { } w ? new { w.Left, w.Top, w.Right, w.Bottom, w.Width, w.Height } : null,
            workAreaPx = monitor is { } m ? new { m.WorkArea.Left, m.WorkArea.Top, m.WorkArea.Right, m.WorkArea.Bottom, m.WorkArea.Width, m.WorkArea.Height } : null,
            contentDip = new { width = (_window.Content as FrameworkElement)?.ActualWidth, height = (_window.Content as FrameworkElement)?.ActualHeight },
            popupPx = popupRect,
            issues,
        });
    }

    private void Finish()
    {
        _timer.Stop();
        var bindingErrors = _errors.Messages.Where(m => m.Contains("Error", StringComparison.Ordinal)).Distinct().ToList();
        var report = new { generated = DateTimeOffset.Now, issues = _issues, bindingErrors, steps = _steps };
        File.WriteAllText(Path.Combine(_dir, "smoke-report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        Console.WriteLine($"smoke test: {_steps.Count} steps, {_issues} issue(s), {bindingErrors.Count} binding error(s)");
        _exit(_issues == 0 && bindingErrors.Count == 0 ? 0 : 4);
    }

    private static void Save(FrameworkElement? element, string file)
    {
        if (element is null || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return;
        }

        var scale = VisualTreeHelper.GetDpi(element).PixelsPerDip;
        var bitmap = new RenderTargetBitmap((int)Math.Round(element.ActualWidth * scale), (int)Math.Round(element.ActualHeight * scale), 96 * scale, 96 * scale,
            PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }
}
