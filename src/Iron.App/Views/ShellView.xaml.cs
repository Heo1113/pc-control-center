using System.ComponentModel;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Iron.Stage2;
using System.Windows;
using System.Windows.Controls;
using Iron.App.Presentation;

namespace Iron.App.Views;

/// <summary>
/// Window content. Follows its own size: below 1200 DIP (the 4K 175 % half-width window is 1097 DIP) it switches the layout, and
/// a full-width window shorter than 820 DIP uses the compact type metrics (UI_SPEC §3.1); nothing depends on the screen size.
/// The width is passed to the view model, which arranges the GPU cards from it.
/// </summary>
public partial class ShellView : UserControl
{
    private ResourceDictionary? _metrics;
    private ResourceDictionary? _tight;
    private LayoutMode? _mode;
    private LayoutMode? _metricsMode;
    private bool _isTight;

    public ShellView()
    {
        InitializeComponent();
        Instruments.RamRequested += () =>
        {
            if (DataContext is not ShellViewModel vm) return;
            vm.IsTrend = true;
            Timeline.ShowTemperatures();
        };
        ApplyLayout(LayoutMode.Full);
        SizeChanged += (_, e) => ApplyLayout(LayoutRules.For(e.NewSize.Width), width: e.NewSize.Width, height: e.NewSize.Height);
        DataContextChanged += (_, args) =>
        {
            if (args.OldValue is ShellViewModel old)
            {
                old.PropertyChanged -= OnVmChanged;
                old.SelectionRequested -= Reveal;
            }
            if (args.NewValue is ShellViewModel vm)
            {
                vm.PropertyChanged += OnVmChanged;
                vm.SelectionRequested += Reveal;
                var width = ActualWidth > 0 ? ActualWidth : 1280;
                ApplyLayout(LayoutRules.For(width), force: true, width: width, height: ActualHeight);
                ShowPage(vm);
            }
        };
        TrayButton.Click += (_, _) => TrayRequested?.Invoke(this, EventArgs.Empty);
        LayoutButton.Click += (_, _) => LayoutToggleRequested?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? TrayRequested;
    public event EventHandler? LayoutToggleRequested;
    public event EventHandler? PopupRequested;

    private void Reveal() => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ProcessPane.RevealSelection());
    private Brush ColorFor(string key) => (Brush)FindResource(key);

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ShellViewModel vm) return;
        switch (e.PropertyName)
        {
            case nameof(vm.Tab):
            case nameof(vm.IsTrend):
                ShowPage(vm);
                break;
            case nameof(vm.SignalState):
            case nameof(vm.NvmlState):
            case nameof(vm.WddmState):
            case nameof(vm.Status):
                Signal(vm);
                break;
        }
    }

    private void Signal(ShellViewModel vm)
    {
        Brush Dot(SourceState state) => ColorFor(state switch
        {
            SourceState.Live => "g1",
            SourceState.Stale or SourceState.Offline or SourceState.Partial => "marker",
            _ => "muted",
        });
        NvmlDot.Fill = Dot(vm.NvmlState);
        WddmDot.Fill = Dot(vm.WddmState);
        StateButton.Foreground = ColorFor(vm.Status == StatusKind.Alert ? "danger" : vm.SignalState switch
        {
            SourceState.Live => "ok",
            SourceState.Stale or SourceState.Partial or SourceState.Offline => "lag",
            _ => "quiet",
        });
    }

    private void ShowPage(ShellViewModel vm)
    {
        var trend = vm.IsTrend;
        var work = trend || vm.IsOverview || vm.IsProcesses;
        Monitor.Visibility = work ? Visibility.Visible : Visibility.Collapsed;
        Auxiliary.Visibility = work ? Visibility.Collapsed : Visibility.Visible;
        Auxiliary.Content = (trend ? IronTab.Overview : vm.Tab) switch
        {
            IronTab.Settings => Auxiliary.Content as SettingsView ?? new SettingsView(),
            IronTab.Power => Auxiliary.Content as PowerView ?? new PowerView(),
            IronTab.Devices => Auxiliary.Content as DevicesView ?? new DevicesView(),
            _ => null,
        };
        Timeline.Visibility = trend ? Visibility.Visible : Visibility.Collapsed;
        ProcessPane.Visibility = trend ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(Instruments, trend ? 2 : 0);
        var fill = new GridLength(1, GridUnitType.Star);
        First.Height = trend ? fill : GridLength.Auto;
        Last.Height = trend ? GridLength.Auto : fill;
        var active = trend ? TrendButton : vm.Tab switch
        {
            IronTab.Overview => OverviewButton,
            IronTab.Processes => ProcessesButton,
            IronTab.Power => PowerButton,
            IronTab.Devices => DevicesButton,
            _ => SettingsButton,
        };
        foreach (var b in new[] { OverviewButton, ProcessesButton, TrendButton, SettingsButton, PowerButton, DevicesButton })
        {
            b.Background = b == active ? ColorFor("accent") : Brushes.Transparent;
            b.Foreground = ColorFor(b == active ? "fg" : "ink");
        }
        UpdateKeys(vm);
        Signal(vm);
    }

    private void UpdateKeys(ShellViewModel vm)
    {
        Keys.Text = vm.IsTrend ? "← →  시점     End  현재     G  복귀     T  트레이"
            : vm.IsOverview || vm.IsProcesses
                ? vm.LayoutWidth < 930 ? "/ 검색   [ ] GPU   ↵ 상세   G 추세   T 트레이"
                    : "/  검색      [ ]  GPU      ↑↓  이동      ↵  상세      G  추세      T  트레이      Ctrl+0  기본 크기"
                : "Esc  계측      G  추세      T  트레이";
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ShellViewModel vm || sender is not Button { Tag: string command }) return;
        if (command == "trend") vm.IsTrend = true;
        else vm.SelectTab(command);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (DataContext is not ShellViewModel vm || e.IsRepeat && e.Key is Key.G or Key.T) return;
        bool typing = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase;
        bool plain = Keyboard.Modifiers == ModifierKeys.None;
        if ((plain && e.Key == Key.OemQuestion && !typing) ||
            (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F))
        {
            vm.IsTrend = false;
            if (!vm.IsOverview && !vm.IsProcesses) vm.Tab = IronTab.Processes;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => ProcessPane.FocusSearch());
        }
        else if (plain && !typing && e.Key == Key.T) PopupRequested?.Invoke(this, EventArgs.Empty);
        else if (plain && !typing && e.Key == Key.G) vm.IsTrend = !vm.IsTrend;
        else if (plain && vm.IsTrend)
        {
            if (e.Key == Key.Escape) vm.IsTrend = false;
            else if (!Timeline.MoveKey(e.Key)) return;
        }
        else if (vm.IsOverview || vm.IsProcesses)
        {
            if (!ProcessPane.HandleKey(e)) return;
        }
        else if (plain && e.Key == Key.Escape) vm.Tab = IronTab.Overview;
        else return;
        e.Handled = true;
    }

    private void ResizeBar(double w, double h)
    {
        var tight = h is > 0 and < 625;
        var compact = w < 970;
        double inset = LayoutRules.WindowInset(w);
        // Keep room for the process list when the window is wide but not full height.
        double gap = tight ? 5 : Math.Clamp(Math.Round(Math.Min(w * .007, h * .008)), 6, 14);
        Header.Height = tight ? 39 : compact ? 46 : Math.Min(Math.Clamp(Math.Round(w * .045), 54, 70), Math.Max(46, Math.Round(h * .062)));
        var padY = tight ? 4 : compact ? 5 : Header.Height < 54 ? 6 : 8;
        Bar.Margin = new Thickness(inset, padY, inset, padY);
        Logo.Width = compact ? 88 : Math.Clamp(w * .103, 110, 158);
        Logo.Height = Logo.Width / 4.5;
        Signature.Visibility = w >= 1030 ? Visibility.Visible : Visibility.Collapsed;
        Signature.FontSize = Math.Clamp(w * .010, 11, 15);
        LayoutButton.Visibility = w < 800 ? Visibility.Collapsed : Visibility.Visible;
        StateLabel.MaxWidth = compact ? 103 : 160;
        Bar.SetValue(TextElement.FontSizeProperty, compact ? 12.0 : Math.Clamp(w * .011, 13, 17));
        OverviewButton.Margin = new Thickness(compact ? 14 : 24, 0, 2, 0);
        foreach (var b in new[] { OverviewButton, ProcessesButton, TrendButton })
        {
            var pad = compact ? 11 : Math.Clamp(w * .018, 16, 36);
            b.Padding = new Thickness(pad, 0, pad, 0);
        }
        ContentArea.Margin = new Thickness(inset, gap, inset, gap);
        Space.Height = new GridLength(gap);
        Footer.Height = tight ? 22 : compact ? 27 : Math.Min(Math.Clamp(w * .026, 31, 41), Math.Max(26, Math.Round(h * .034)));
        Footer.Margin = new Thickness(inset, 0, inset, 0);
        Footer.SetValue(TextElement.FontSizeProperty, Math.Clamp(w * .0095, 11, 14));
    }

    public LayoutMode Mode => _mode ?? LayoutMode.Full;

    /// <param name="mode">The layout (from the width).</param>
    /// <param name="force">Reload the metric dictionaries even when nothing changed.</param>
    /// <param name="width">The content width in DIP (default: the current width).</param>
    /// <param name="height">The content height in DIP (0 or null = unknown: no short-height metrics).</param>
    public void ApplyLayout(LayoutMode mode, bool force = false, double? width = null, double? height = null)
    {
        var w = width ?? (ActualWidth > 0 ? ActualWidth : 2000);
        ResizeBar(w, height ?? ActualHeight);
        var metricsMode = LayoutRules.MetricsFor(mode, height ?? ActualHeight);
        var tight = LayoutRules.Tight(mode, w);
        if (DataContext is ShellViewModel vm)
        {
            vm.Layout = mode;
            vm.LayoutWidth = w;
            vm.ClientHeight = height ?? ActualHeight;
            UpdateKeys(vm);
        }

        if (_mode == mode && _metricsMode == metricsMode && tight == _isTight && !force)
        {
            return;
        }

        _mode = mode;
        _metricsMode = metricsMode;
        _isTight = tight;
        var source = metricsMode switch
        {
            LayoutMode.Full => "Theme/Metrics.Full.xaml",
            LayoutMode.Compact => "Theme/Metrics.Compact.xaml",
            _ => "Theme/Metrics.Narrow.xaml",
        };
        var metrics = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Iron.App;component/{source}", UriKind.Absolute) };
        if (_metrics is not null)
        {
            Resources.MergedDictionaries.Remove(_metrics);
        }

        if (_tight is not null)
        {
            Resources.MergedDictionaries.Remove(_tight);
            _tight = null;
        }

        Resources.MergedDictionaries.Add(metrics);
        _metrics = metrics;
        if (tight)
        {
            // the narrowed number columns go over the mode metrics
            var file = metricsMode == LayoutMode.Full ? "Theme/Metrics.Tight.Full.xaml" : "Theme/Metrics.Tight.Compact.xaml";
            _tight = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Iron.App;component/{file}", UriKind.Absolute) };
            Resources.MergedDictionaries.Add(_tight);
        }
    }
}
