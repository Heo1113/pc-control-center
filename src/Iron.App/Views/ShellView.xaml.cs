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
        ApplyLayout(LayoutMode.Full);
        SizeChanged += (_, e) => ApplyLayout(LayoutRules.For(e.NewSize.Width), width: e.NewSize.Width, height: e.NewSize.Height);
        DataContextChanged += (_, _) =>
        {
            var width = ActualWidth > 0 ? ActualWidth : 2000;
            ApplyLayout(LayoutRules.For(width), force: true, width: width, height: ActualHeight);
        };
        TrayButton.Click += (_, _) => TrayRequested?.Invoke(this, EventArgs.Empty);
        LayoutButton.Click += (_, _) => LayoutToggleRequested?.Invoke(this, EventArgs.Empty);
        CloseButton.Click += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? TrayRequested;
    public event EventHandler? LayoutToggleRequested;
    public event EventHandler? CloseRequested;

    /// <summary>The title bar element (the window uses it to find what is draggable).</summary>
    public FrameworkElement TitleBarElement => TitleBar;

    public LayoutMode Mode => _mode ?? LayoutMode.Full;

    /// <param name="mode">The layout (from the width).</param>
    /// <param name="force">Reload the metric dictionaries even when nothing changed.</param>
    /// <param name="width">The content width in DIP (default: the current width).</param>
    /// <param name="height">The content height in DIP (0 or null = unknown: no short-height metrics).</param>
    public void ApplyLayout(LayoutMode mode, bool force = false, double? width = null, double? height = null)
    {
        var w = width ?? (ActualWidth > 0 ? ActualWidth : 2000);
        var metricsMode = LayoutRules.MetricsFor(mode, height ?? ActualHeight);
        var tight = LayoutRules.Tight(mode, w);
        if (DataContext is ShellViewModel vm)
        {
            vm.Layout = mode;
            vm.LayoutWidth = w;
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
