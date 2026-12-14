using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Iron.App.Presentation;
using Iron.App.Views;

namespace Iron.App.Hosting;

/// <summary>
/// --render-screens: draws every screen and state offscreen at the given window sizes (DIP) and scale (1.75 = 175 %),
/// exactly as the window draws it, into PNG files with a layout report (layout-report.json). Used by CI and for the
/// screenshots of the reports; files are named {W}x{H}@{scale}-{n}gpu-{scenario}.png; the window itself never uses fixed sizes.
/// </summary>
internal static class ScreenRenderer
{
    /// <param name="External">설정 › 외부 장치 표시 (the 전력 / 외부 장치 tabs need it).</param>
    private sealed record Scenario(string Name, IronTab Tab, MockPreset Preset, bool External = false, bool UsbReleased = false, Action<ShellViewModel>? Extra = null);

    private static readonly Scenario[] Scenarios =
    [
        new("overview-normal", IronTab.Overview, MockPreset.Normal),
        new("reference", IronTab.Overview, MockPreset.Normal),
        new("mixed-adapters", IronTab.Overview, MockPreset.Normal),
        new("wddm-stale", IronTab.Overview, MockPreset.Normal),
        new("nvml-stale", IronTab.Overview, MockPreset.Normal),
        new("wddm-failure", IronTab.Overview, MockPreset.Normal),
        new("optional-off", IronTab.Overview, MockPreset.Normal),
        new("trend-vram", IronTab.Overview, MockPreset.Normal, Extra: vm => vm.IsTrend = true),
        new("overview-real-like", IronTab.Overview, MockPreset.RealLike),
        new("overview-alert", IronTab.Overview, MockPreset.Alert),
        new("overview-disconnected", IronTab.Overview, MockPreset.Disconnected),
        new("overview-loading", IronTab.Overview, MockPreset.Loading),
        new("overview-hwinfo-offline", IronTab.Overview, MockPreset.Normal, Extra: vm => vm.Mock.HwInfoOffline = true),
        new("overview-many-processes", IronTab.Overview, MockPreset.Normal, Extra: vm => vm.Mock.ManyProcesses = true),
        new("overview-trend-temperature-power", IronTab.Overview, MockPreset.Normal, Extra: vm =>
        {
            vm.TrendA.Metric = TrendMetric.Temperature;
            vm.TrendB.Metric = TrendMetric.Power;
        }),
        new("overview-external-normal", IronTab.Overview, MockPreset.Normal, External: true),
        new("overview-external-alert-usb-released", IronTab.Overview, MockPreset.Alert, External: true, UsbReleased: true),
        new("overview-external-flux-conflict", IronTab.Overview, MockPreset.Normal, External: true, Extra: vm => vm.Mock.IUnityRunning = true),
        new("processes-normal", IronTab.Processes, MockPreset.Normal),
        new("processes-real-like", IronTab.Processes, MockPreset.RealLike),
        new("power-normal", IronTab.Power, MockPreset.Normal, External: true),
        new("power-alert", IronTab.Power, MockPreset.Alert, External: true),
        new("power-usb-released", IronTab.Power, MockPreset.Normal, External: true, UsbReleased: true),
        new("devices-normal", IronTab.Devices, MockPreset.Normal, External: true),
        new("devices-conflict", IronTab.Devices, MockPreset.Normal, External: true, Extra: vm => vm.Mock.IUnityRunning = true),
        new("settings-normal", IronTab.Settings, MockPreset.Normal),
        new("settings-diagnostics", IronTab.Settings, MockPreset.Normal, Extra: vm => vm.IsDiagnosticsExpanded = true),
        new("settings-external-invalid-input", IronTab.Settings, MockPreset.Normal, External: true, Extra: vm =>
        {
            vm.GpuTemperatureLimit.Text = "120";
            vm.PinCurrentLimit.Text = "abc";
        }),
    ];

    public static int Run(AppOptions options)
    {
        var dir = Path.GetFullPath(options.RenderScreensTo!);
        Directory.CreateDirectory(dir);
        var errors = BindingErrorListener.Attach();
        var screens = new List<object>();
        var total = 0;
        var scaleName = options.RenderScale.ToString("0.##", CultureInfo.InvariantCulture);
        foreach (var (width, height) in options.RenderSizes)
        {
            foreach (var gpus in options.RenderGpus)
            {
                var prefix = $"{width:0}x{height:0}@{scaleName}-{gpus}gpu";
                foreach (var scenario in Scenarios)
                {
                    var vm = CreateViewModel(scenario, gpus);
                    var view = new ShellView { DataContext = vm };
                    if (vm.IsTrend)
                    {
                        for (var i = 0; i < 30; i++) view.Timeline.MoveKey(System.Windows.Input.Key.Left);
                    }
                    var file = Path.Combine(dir, $"{prefix}-{scenario.Name}.png");
                    Render(view, width, height, options.RenderScale, file);
                    var issues = LayoutAudit.Check(view);
                    total += issues.Count;
                    screens.Add(new { file = Path.GetFileName(file), width, height, scale = options.RenderScale, gpus, external = scenario.External, layout = vm.Layout.ToString(),
                        gpuColumns = vm.GpuColumns, gpuCardSize = vm.GpuCardSize.ToString(), status = vm.StatusText, issues,
                        nameCells = NameCells(view, options.RenderScale, out var cellNames), nameCellProcesses = cellNames });
                }

                // The notification popup uses the same 408 DIP content width as the live window.
                foreach (var tray in new[]
                {
                    new Scenario("tray-normal", IronTab.Overview, MockPreset.Normal),
                    new Scenario("tray-reference", IronTab.Overview, MockPreset.Normal),
                    new Scenario("tray-nvml-stale", IronTab.Overview, MockPreset.Normal),
                    new Scenario("tray-external-alert-flux-conflict", IronTab.Overview, MockPreset.Alert, External: true, Extra: vm => vm.Mock.IUnityRunning = true),
                })
                {
                    var trayVm = CreateViewModel(tray, gpus);
                    var trayView = new TrayView { DataContext = trayVm };
                    var trayFile = Path.Combine(dir, $"{prefix}-{tray.Name}.png");
                    Render(trayView, 408, double.NaN, options.RenderScale, trayFile);
                    var trayIssues = LayoutAudit.Check(trayView);
                    var trayCells = NameCells(trayView, options.RenderScale, out var trayCellNames);
                    total += trayIssues.Count;
                    screens.Add(new { file = Path.GetFileName(trayFile), width = 408.0, height = trayView.ActualHeight, scale = options.RenderScale, gpus, external = tray.External,
                        layout = "Tray", gpuColumns = 0, gpuCardSize = "", status = trayVm.StatusText, issues = trayIssues, nameCells = trayCells, nameCellProcesses = trayCellNames });
                }
            }
        }

        var bindingErrors = errors.Messages.Where(m => m.Contains("Error", StringComparison.Ordinal)).Distinct().ToList();
        var report = new { generated = DateTimeOffset.Now, totalIssues = total, bindingErrors, screens };
        File.WriteAllText(Path.Combine(dir, "layout-report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        Console.WriteLine($"rendered {screens.Count} screens into {dir}: {total} layout issue(s), {bindingErrors.Count} binding error(s)");
        return total == 0 && bindingErrors.Count == 0 ? 0 : 3;
    }

    private static ShellViewModel CreateViewModel(Scenario scenario, int gpus)
    {
        var clock = new ManualScheduler(new DateTimeOffset(2026, 11, 24, 14, 30, 0, TimeSpan.FromHours(9)));
        var mock = new MockTelemetryProvider(jitter: false);
        mock.State.GpuCount = gpus;
        var reference = scenario.Name is "reference" or "trend-vram" or "nvml-stale" or "wddm-failure" or "optional-off"
            or "mixed-adapters" or "wddm-stale" or "tray-reference" or "tray-nvml-stale";
        var vm = new ShellViewModel(mock, clock, reference ? new ReferenceFrames(gpus, scenario.Name) : null);
        vm.ShowExternalDevices = scenario.External;
        vm.Tab = scenario.Tab;
        vm.Mock.Apply(scenario.Preset);
        vm.Mock.GpuCount = gpus;
        scenario.Extra?.Invoke(vm);
        // One minute of readings at 1 Hz: the trend and sparkline are full, the pin warning (three in a row) is settled.
        for (var i = 0; i < (reference ? 61 : 60); i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            vm.Tick();
        }

        if (scenario.UsbReleased)
        {
            vm.WireView.Release();
            clock.Advance(TimeSpan.FromSeconds(1));
            vm.Tick();
        }

        return vm;
    }

    /// <summary>Lays the element out at <paramref name="widthDip"/> × <paramref name="heightDip"/> (NaN = natural height) and saves it at the scale.</summary>
    public static void Render(FrameworkElement element, double widthDip, double heightDip, double scale, string file)
    {
        VisualTreeHelper.SetRootDpi(element, new DpiScale(scale, scale));
        element.Width = widthDip;
        if (!double.IsNaN(heightDip))
        {
            element.Height = heightDip;
        }

        for (var pass = 0; pass < 3; pass++)
        {
            element.Measure(new Size(widthDip, double.IsNaN(heightDip) ? double.PositiveInfinity : heightDip));
            element.Arrange(new Rect(0, 0, widthDip, double.IsNaN(heightDip) ? element.DesiredSize.Height : heightDip));
            element.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }

        var h = double.IsNaN(heightDip) ? element.ActualHeight : heightDip;
        var bitmap = new RenderTargetBitmap((int)Math.Round(widthDip * scale), (int)Math.Round(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }

    /// <summary>
    /// Device-pixel rectangles [left, top, right, bottom] (inclusive) of the process-name cells shown on screen, cut to the
    /// visible part of a scrolling list. CI compares screens with these areas apart from the rest of the screen, since the
    /// name cell is the one area changed on purpose (icon and identified program name).
    /// </summary>
    internal static List<int[]> NameCells(FrameworkElement root, double scale, out List<string> processes)
    {
        var cells = new List<int[]>();
        processes = [];
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            if (d is UIElement { Visibility: not Visibility.Visible })
            {
                continue;
            }

            if (d is FrameworkElement { Name: "ProcessNameCell" } cell && cell.ActualWidth > 0 && cell.ActualHeight > 0)
            {
                var r = cell.TransformToAncestor(root).TransformBounds(new Rect(0, 0, cell.ActualWidth, cell.ActualHeight));
                for (var a = VisualTreeHelper.GetParent(cell); a is not null && a != root; a = VisualTreeHelper.GetParent(a))
                {
                    if (a is ScrollContentPresenter viewport)
                    {
                        r.Intersect(viewport.TransformToAncestor(root).TransformBounds(new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight)));
                    }
                }

                if (!r.IsEmpty && r.Width > 0 && r.Height > 0)
                {
                    cells.Add([(int)Math.Floor(r.Left * scale), (int)Math.Floor(r.Top * scale), (int)Math.Ceiling(r.Right * scale) - 1, (int)Math.Ceiling(r.Bottom * scale) - 1]);
                    processes.Add((cell.DataContext as ProcessRowViewModel)?.Name ?? "?");
                }

                continue;
            }

            for (var i = VisualTreeHelper.GetChildrenCount(d) - 1; i >= 0; i--)
            {
                stack.Push(VisualTreeHelper.GetChild(d, i));
            }
        }

        return cells;
    }

    public static string Describe(double w, double h) => string.Create(CultureInfo.InvariantCulture, $"{w:0}x{h:0}");
}
