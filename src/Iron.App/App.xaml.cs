using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Iron.App.Hosting;
using Iron.App.Presentation;

namespace Iron.App;

/// <summary>
/// IRON: the window, tray icon and tray popup over the real readers (default) or the mock values (developer mode). One
/// instance per user session (a second start brings the first window forward). Case output is opt-in and restricted to real PawnIO sessions. The
/// only file written is settings.json (%LOCALAPPDATA%\IRON, or --settings-dir).
/// </summary>
public partial class App : Application
{
    private const string InstanceName = @"Local\IRON.Iron.App.Stage1";

    private Mutex? _instance;
    private EventWaitHandle? _showSignal;
    private RegisteredWaitHandle? _showWait;
    private TrayIcon? _tray;
    private FluxOutput? _flux;
    private TrayPopup? _popup;
    private MainWindow? _window;
    private DispatcherTimer? _timer;
    private Iron.Stage2.Stage2Collector? _collector;
    private PawnCpuReader? _cpu;
    private SettingsAutoSave? _settingsSave;

    public App()
    {
        // only settings.json is written in normal runs; the CI modes (--render-screens / --smoke-test DIR) leave crash.txt in their folder.
        DispatcherUnhandledException += (_, e) =>
        {
            Report(e.Exception);
            e.Handled = true;
            Shutdown(5);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
    }

    private static void Report(Exception? ex)
    {
        var text = $"{DateTimeOffset.Now:O}{Environment.NewLine}{ex}";
        var args = Environment.GetCommandLineArgs();
        var at = Array.FindIndex(args, a => a is "--render-screens" or "--smoke-test" or "--probe-real");
        if (at >= 0 && at + 1 < args.Length)
        {
            try
            {
                System.IO.Directory.CreateDirectory(args[at + 1]);
                System.IO.File.WriteAllText(System.IO.Path.Combine(args[at + 1], "crash.txt"), text);
            }
            catch (Exception io) when (io is System.IO.IOException or UnauthorizedAccessException)
            {
            }

            return;
        }

        MessageBox.Show("IRON을 계속 실행할 수 없는 오류가 발생했습니다." + Environment.NewLine + Environment.NewLine + ex?.GetType().Name + ": " + ex?.Message,
            "IRON", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var options = AppOptions.Parse(e.Args);
        if (options.Errors.Count > 0)
        {
            // runs without a window (probe, screen render, smoke test: CI and the kit) get no dialog to wait on: the errors go
            // to options-error.txt in their output folder, exit code 2 (re-audit IRON-05: CI checks the refusal this way)
            if ((options.ProbeRealTo ?? options.SmokeTestTo ?? options.RenderScreensTo) is { } unattended)
            {
                try
                {
                    System.IO.Directory.CreateDirectory(unattended);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(unattended, "options-error.txt"), string.Join(Environment.NewLine, options.Errors) + Environment.NewLine);
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                }

                Shutdown(2);
                return;
            }

            MessageBox.Show(string.Join(Environment.NewLine, options.Errors) + Environment.NewLine + Environment.NewLine + AppOptions.Usage,
                "IRON — 옵션 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(2);
            return;
        }

        if (options.RenderScreensTo is not null)
        {
            try
            {
                Shutdown(ScreenRenderer.Run(options));
            }
            catch (Exception ex)
            {
                Report(ex);
                Shutdown(5);
            }

            return;
        }

        if (options.ProbeRealTo is not null)
        {
            try
            {
                Shutdown(RealProbe.Run(options));
            }
            catch (Exception ex)
            {
                Report(ex);
                Shutdown(5);
            }

            return;
        }

        if (options.SmokeTestTo is null && !TakeInstance())
        {
            Shutdown(0);
            return;
        }

        var scheduler = new DispatcherScheduler(Dispatcher);
        var mock = new MockTelemetryProvider(jitter: !options.NoJitter);
        mock.State.GpuCount = options.MockGpus ?? mock.State.GpuCount;
        mock.State.Apply(options.Preset);
        ITelemetrySource? real = null;
        IProcessIdentityProvider? identities = null;
        if (options.RealData)
        {
            // Stage 2: the real readers on their own threads; the UI timer only takes their newest values
            var collector = _collector = new Iron.Stage2.Stage2Collector(RealProbe.OptionsOf(options));
            collector.Start();
            var ram = options.RamDimms > 0 ? new PawnDimmReader(options.RamDimms, () => collector.IsBackground) : null;
            var cpu = _cpu = options.CpuPawnIo ? new PawnCpuReader(() => collector.Intervals.Hardware, ram) : null;
            real = new RealTelemetrySource(now =>
            {
                var frame = collector.Latest(now);
                return cpu is null ? frame : cpu.Apply(frame);
            }) { ReadDimms = ram is null ? null : ram.Latest };
            identities = new RealProcessIdentityProvider(pid => collector.Resolver is { } r && r.TryGetByPid(pid, out var info) ? info : null);
        }

        var vm = new ShellViewModel(mock, scheduler, real, identities);
        IronSettingsStore? store = null;
        if (options.SmokeTestTo is null)
        {
            // the settings file: %LOCALAPPDATA%\IRON\settings.json (or --settings-dir); the smoke test runs on defaults and writes none
            store = new IronSettingsStore(options.SettingsDir ?? IronSettingsStore.DefaultDirectory);
            var loaded = store.Load();
            var notes = loaded.Notes.Concat(vm.ApplySettings(loaded.Settings)).ToList();
            vm.SettingsPathText = store.Path;
            vm.SettingsNote = notes.Count > 0 ? string.Join(Environment.NewLine, notes) : null;
        }

        // this run's choices win over the saved ones and are not saved (--external-devices, --tab power|devices, --tab, --layout)
        if (options.ExternalDevicesOverride is bool external)
        {
            vm.OverrideExternalDevices(external);
        }

        if (options.TabGiven)
        {
            vm.Tab = options.Tab;
        }

        if (store is not null)
        {
            _settingsSave = new SettingsAutoSave(vm, store, scheduler);
        }

        if (options.UsbReleased && !options.RealData) // Parse refuses it with real data; the view model refuses it too (IRON-05)
        {
            vm.WireView.SetPortImmediately(PortState.Released);
        }

        // the collector follows the window: slower periods in the background, the USB scan only with the external devices shown
        vm.BackgroundChanged += background => _collector?.SetBackground(background);
        if (!options.CpuPawnIo)
        {
            vm.ExternalDevicesChanged += on => _collector?.SetDetectExternalDevices(on);
            _collector?.SetDetectExternalDevices(vm.ShowExternalDevices);
        }

        if (options.RealData && options.CpuPawnIo && options.SmokeTestTo is null)
        {
            vm.FluxAvailable = true;
            void UpdateFlux()
            {
                if (_flux is null && !vm.FluxEnabled) return;
                _flux ??= new FluxOutput((state, message) =>
                {
                    if (!Dispatcher.HasShutdownStarted)
                        Dispatcher.InvokeAsync(() =>
                        {
                            if (vm.FluxEnabled) vm.ReportFlux(state, message);
                            else vm.ReportFlux(FluxState.NotSupported, "꺼짐");
                        });
                });
                _flux.Update(vm.FluxEnabled, FluxSample.From(vm.Latest, vm.NvmlState));
            }
            vm.FluxChanged += UpdateFlux;
            vm.FrameUpdated += UpdateFlux;
            vm.ReportFlux(FluxState.Checking, vm.FluxEnabled ? "온도 확인 중" : "꺼짐");
        }
        vm.Tick();

        var layout = options.LayoutGiven ? options.Layout : vm.PreferredLayout;
        _window = new MainWindow(vm, layout);
        MainWindow = _window;
        _window.DevicesOrPowerChanged += reason => _collector?.InvalidateDiskList(reason); // only marks the list; never reads it here
        _popup = new TrayPopup(vm, ShowMain);
        _window.PopupRequested += () => _popup.Toggle();
        _tray = new TrayIcon(vm, _window, () => _popup.Toggle(), () => ExitApp(0));
        _window.HiddenToTray += (_, _) => _tray?.ShowHintOnce();

        _timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = vm.EffectiveInterval };
        _timer.Tick += (_, _) => vm.Tick();
        vm.IntervalChanged += interval => _timer.Interval = interval;
        _timer.Start();
        if (options.SoakLog is { } soakLog)
        {
            // long-run check (12 h on the user's PC): one line a minute; a write error never stops IRON
            var soak = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMinutes(1) };
            void Write()
            {
                try
                {
                    RealProbe.AppendSoakLine(soakLog, vm.SourceDescription);
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                }
            }

            soak.Tick += (_, _) => Write();
            Write();
            soak.Start();
        }

        if (!options.StartInTray || options.SmokeTestTo is not null)
        {
            _window.Show();
        }
        else
        {
            vm.IsWindowVisible = false;
        }

        if (options.SmokeTestTo is { } dir)
        {
            new SmokeRunner(_window, vm, _popup, dir, ExitApp).Start();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _timer?.Stop();
        _flux?.Dispose();
        _settingsSave?.Flush(); // the last change, without waiting for the one-second delay
        _settingsSave?.Dispose();
        _cpu?.Dispose();
        _collector?.Dispose();
        if (_collector?.ShutdownReport is { } report && report != "정상 종료")
        {
            System.Diagnostics.Trace.WriteLine("IRON: " + report); // a reader thread that did not end in time (IRON-08)
        }
        _tray?.Dispose();
        _showWait?.Unregister(null);
        _showSignal?.Dispose();
        if (_instance is not null)
        {
            _instance.ReleaseMutex();
            _instance.Dispose();
        }

        base.OnExit(e);
    }

    private void ShowMain() => _window?.ShowFromTray();

    private void ExitApp(int code)
    {
        _popup?.Close();
        _window?.CloseForExit();
        Shutdown(code);
    }

    /// <summary>First instance: keeps a mutex and waits for "show" signals. Later instances signal and quit.</summary>
    private bool TakeInstance()
    {
        _instance = new Mutex(initiallyOwned: true, InstanceName, out var created);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".Show");
        if (!created)
        {
            _showSignal.Set();
            _instance.Dispose();
            _instance = null;
            return false;
        }

        _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => Dispatcher.BeginInvoke(ShowMain), null, Timeout.Infinite, executeOnlyOnce: false);
        return true;
    }
}
