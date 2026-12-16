using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Iron.App.Presentation;

namespace Iron.App.Views;

public partial class ProcessesView : UserControl
{
    private ProcessListViewModel? Model => (DataContext as ShellViewModel)?.Processes;
    private double _row = 32;
    private double _reserved = -1;
    private double _viewportWidth;
    private bool _pending;
    private readonly List<(Button Button, string Text, ProcessField Field, int Index)> _buttons = [];

    public ProcessesView()
    {
        InitializeComponent();
        DataContextChanged += (_, args) =>
        {
            if (args.OldValue is ShellViewModel old)
            {
                PropertyChangedEventManager.RemoveHandler(old.Processes, ModelChanged, "");
            }
            if (args.NewValue is ShellViewModel current)
            {
                PropertyChangedEventManager.AddHandler(current.Processes, ModelChanged, "");
            }
            ArrangeMatrix();
        };
        SizeChanged += (_, _) => ArrangeMatrix();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                ArrangeMatrix();
                ScrollSelection();
            }
        };
        Viewport.SizeChanged += (_, _) => FitRows();
        OverviewList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScroll));
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ProcessListViewModel.DetailOpen):
            case nameof(ProcessListViewModel.Columns):
            case nameof(ProcessListViewModel.ShowGpuFilters):
            case nameof(ProcessListViewModel.Filter):
            case nameof(ProcessListViewModel.ShowSoftwareAdapter):
                ArrangeMatrix();
                break;
            case nameof(ProcessListViewModel.Selected):
                if (Search.IsKeyboardFocusWithin)
                {
                    ScrollSelection();
                }
                break;
            case nameof(ProcessListViewModel.Sort):
                MarkSort();
                break;
        }
    }

    public void FocusSearch()
    {
        Search.Focus();
        Search.SelectAll();
    }

    private void ScrollSelection()
    {
        if (Model?.Selected is { } row && OverviewList.Items.Contains(row))
        {
            OverviewList.ScrollIntoView(row);
        }
    }

    public void RevealSelection()
    {
        if (_pending)
        {
            return;
        }

        _pending = true;
        Dispatcher.InvokeAsync(() =>
        {
            _pending = false;
            if (!IsVisible)
            {
                return;
            }
            ScrollSelection();
            if (Model?.Selected is { } row && OverviewList.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item)
            {
                item.Focus();
            }
        }, DispatcherPriority.Loaded);
    }

    public bool HandleKey(KeyEventArgs e)
    {
        if (Model is not { } model || e.Handled)
        {
            return false;
        }

        var key = e.Key;
        var editing = Keyboard.FocusedElement is TextBoxBase;
        if ((key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            || (!editing && (key is Key.OemQuestion or Key.Divide) && Keyboard.Modifiers == ModifierKeys.None))
        {
            FocusSearch();
            return true;
        }
        if (Keyboard.Modifiers != ModifierKeys.None || key is Key.ImeProcessed or Key.DeadCharProcessed)
        {
            return false;
        }
        if (key == Key.Escape)
        {
            if (model.Search.Length > 0)
            {
                model.Search = "";
            }
            else if (model.Filter != ProcessListViewModel.All)
            {
                model.Filter = ProcessListViewModel.All;
            }
            else if (!Search.IsKeyboardFocusWithin)
            {
                return false;
            }
            RevealSelection();
            return true;
        }

        if (editing)
        {
            if (Search.IsKeyboardFocusWithin && key == Key.Enter)
            {
                model.DetailOpen = true;
                RevealSelection();
                return true;
            }

            // Preserve the user's IME composition and normal text-editing shortcuts.
            if (!Search.IsKeyboardFocusWithin || key is not (Key.Up or Key.Down))
            {
                return false;
            }
        }

        if (key is Key.OemOpenBrackets or Key.OemCloseBrackets or Key.D0 or Key.NumPad0)
        {
            if (!model.ShowGpuFilters)
            {
                return false;
            }

            var filters = model.Filters.ToList();
            var current = Math.Max(0, filters.IndexOf(model.Filter));
            var delta = key == Key.OemOpenBrackets ? -1 : 1;
            model.Filter = key is Key.D0 or Key.NumPad0 ? filters[0] : filters[(current + delta + filters.Count) % filters.Count];
            RevealSelection();
            return true;
        }

        if (key == Key.Enter && OverviewList.IsKeyboardFocusWithin)
        {
            model.DetailOpen = !model.DetailOpen;
            return true;
        }
        if (key is not (Key.Home or Key.End or Key.Up or Key.Down) || model.Rows.Count == 0)
        {
            return false;
        }

        var oldIndex = model.Selected is { } old ? model.Rows.IndexOf(old) : -1;
        var next = key switch
        {
            Key.Home => 0,
            Key.End => model.Rows.Count - 1,
            Key.Up => oldIndex - 1,
            _ => oldIndex + 1,
        };
        model.Selected = model.Rows[Math.Clamp(next, 0, model.Rows.Count - 1)];
        RevealSelection();
        return true;
    }

    private void ResetFilter(object sender, RoutedEventArgs e)
    {
        if (Model is { } model)
        {
            model.Filter = ProcessListViewModel.All;
            ScrollSelection();
        }
    }

    private void FilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GpuFilterSlot slot })
        {
            slot.IsSelected = true;
            ScrollSelection();
        }
    }

    private void AllocationClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProcessAllocation { Device: { } gpu } } && Model is { } model)
        {
            model.TryJump(gpu, model.Selected?.Instance);
            RevealSelection();
        }
    }

    private void ClearSearch(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        FocusSearch();
    }

    private void DetailClick(object sender, RoutedEventArgs e)
    {
        if (Model is { } model)
        {
            model.DetailOpen = !model.DetailOpen;
        }
    }

    private void RowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Model is { } model && e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(OverviewList, source) is ListBoxItem)
        {
            model.DetailOpen = true;
        }
    }

    private void MaximumClick(object sender, RoutedEventArgs e)
    {
        Model?.SortBy(ProcessField.Dedicated);
        ScrollSelection();
    }

    private void OnScroll(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer scroller && scroller.ViewportWidth > 0)
        {
            // Item scrolling is vertical. Horizontal viewport units are DIP, excluding
            // the scrollbar. Share this width with recycled rows even if the reserved
            // space did not change when crossing a responsive breakpoint.
            if (Math.Abs(_viewportWidth - scroller.ViewportWidth) > .01)
            {
                _viewportWidth = scroller.ViewportWidth;
                Resources["Process.ViewportWidth"] = _viewportWidth;
            }
            var reserved = Math.Max(0, scroller.ActualWidth - scroller.ViewportWidth);
            if (Math.Abs(_reserved - reserved) > .5)
            {
                _reserved = reserved;
                Head.Margin = new Thickness(8, 0, reserved, 0);
            }
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        // The logical size can stay exactly the same across displays.
        if (IsLoaded) ArrangeMatrix();
    }

    private void FitRows()
    {
        if (Viewport.ActualHeight <= 0)
        {
            return;
        }
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        var (row, list) = ProcessSizing.FitRows(Viewport.ActualHeight, scale, _row);
        if (Resources["Process.Row"] is not double current || current != row)
        {
            Resources["Process.Row"] = row;
        }
        OverviewList.Height = list;
    }

    private static Visibility Show(bool display) => display ? Visibility.Visible : Visibility.Collapsed;

    private void ArrangeMatrix()
    {
        if (DataContext is not ShellViewModel shell || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var model = shell.Processes;
        var width = shell.LayoutWidth > 0 ? shell.LayoutWidth : ActualWidth + 24;
        var tiny = ActualHeight < 242;
        var gap = Math.Clamp(Math.Round(ActualWidth * .0085), 7, 14);
        var inspectorWidth = ProcessSizing.InspectorWidth(ActualWidth, gap);
        var side = inspectorWidth > 0;
        var detail = model.DetailOpen && side ? inspectorWidth + gap : 0;
        var body = Math.Clamp(Math.Round(width * .0112), 13, 17);
        var meta = Math.Clamp(Math.Round(width * .0098), 12, 15);
        var sheet = Math.Max(460, ActualWidth - detail - 2);
        var compact = sheet < 750;
        var scale = VisualTreeHelper.GetDpi(this);
        double Round(double w) => Math.Round(w * scale.DpiScaleX) / scale.DpiScaleX;
        _row = tiny ? 28 : Math.Clamp(Math.Round(shell.ClientHeight * .041), 32, 42);
        var keyHeight = tiny ? 26 : Math.Round(body * 2.12);
        var toolHeight = tiny ? 34 : Math.Clamp(Math.Round(shell.ClientHeight * .051), 40, 64);
        var headHeight = tiny ? 26 : Math.Clamp(Math.Round(shell.ClientHeight * .037), 29, 42);
        Resources["Process.Body"] = body;
        Resources["Process.Meta"] = meta;
        Resources["Process.KeyHeight"] = keyHeight;
        FontSize = body;
        Tools.Height = toolHeight;
        Head.Height = headHeight;
        SectionTitle.FontSize = Math.Clamp(Math.Round(width * .0142), 15, 24);
        SearchBox.Height = Math.Min(toolHeight - 7, Math.Clamp(toolHeight * .7, 29, 40));
        SearchBox.Width = Math.Clamp(sheet * .265, 143, 300);
        SourceLabel.FontSize = compact ? 11 : meta;
        var keyCount = model.ShowGpuFilters ? model.GpuFilters.Count : 0;
        var space = sheet - SearchBox.Width - (1 + keyCount) * (keyHeight + 5) - 10.5 * body - 96;
        Maximum.Visibility = Show(model.Columns.Length > 1 && space > 13 * meta);
        Maximum.FontSize = meta;
        SourceLabel.Visibility = Show(space > 6 * meta);

        DetailColumn.Width = new GridLength(detail);
        Inspector.Visibility = Show(model.DetailOpen);
        Grid.SetColumn(Inspector, side ? 1 : 0);
        Grid.SetRow(Inspector, side ? 0 : 1);
        Inspector.Margin = side ? new Thickness(gap, 0, 0, 0) : new Thickness(0, gap, 0, 0);
        var margin = !side ? (tiny ? 4 : 7) : Math.Clamp(Math.Min(ActualHeight * .035, inspectorWidth * .045), 9, 24);
        Inspector.Padding = new Thickness(side ? margin : 13, margin, side ? margin : 13, margin);
        IdentityColumn.Width = new GridLength(side ? 1 : 36, GridUnitType.Star);
        AllocColumn.Width = new GridLength(side ? 0 : 64, GridUnitType.Star);
        IdentityRow.Height = side ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        MemoryRow.Height = side ? GridLength.Auto : new GridLength(0);
        ChartRow.Height = new GridLength(side ? 1 : 0, GridUnitType.Star);
        Grid.SetColumn(Allocations, side ? 0 : 1);
        Grid.SetRow(Allocations, side ? 1 : 0);
        DetailName.FontSize = side ? Math.Clamp(width * .0155, 17, 27) : 15;
        Identification.Margin = side ? new Thickness(0, 0, 0, margin) : new Thickness(0, 0, 12, 0);
        var rowH = side ? Math.Clamp(ActualHeight * .08, 24, 45) : tiny ? 20 : 22;
        var rowHead = side ? Math.Min(32, rowH * .8) : tiny ? 18 : 20;
        var needed = rowH * Math.Clamp(shell.GpuCount, 2, 4);
        var available = ActualHeight - toolHeight - headHeight - _row - margin * 2 - rowHead - gap - 6;
        var allocHeight = side ? Math.Max(rowH, ActualHeight - margin * 3 - 61 - rowHead)
            : Math.Min(needed, Math.Max(rowH, available));
        Resources["Process.Alloc"] = rowH;
        Resources["Process.AllocHeader"] = rowHead;
        AllocationScroll.MaxHeight = allocHeight;
        DetailRow.Height = new GridLength(!side && model.DetailOpen ? allocHeight + rowHead + margin * 2 + 2 + gap : 0);
        Graph.Visibility = Show(side && ActualHeight >= 255);
        Legend.Visibility = Show(side && ActualHeight >= 335);
        var n = model.Columns.Length;
        var showIds = n > 1 || shell.GpuCount >= 2 || model.ShowSoftwareAdapter || model.Selected?.GpuSeriesIndex < 0;
        var showShared = n == 1 || (n == 2 && sheet >= 670)
            || sheet >= Math.Max(360 + n * 184, body * (29 + n * 13.4));
        var showEngine = sheet >= Math.Max(480 + n * (showShared ? 190 : 120), body * (n > 1 ? 40 + n * (showShared ? 13.4 : 8.4) : 51));
        var pid = Round(body * 4.85);
        var ids = showIds ? Round(body * (n > 2 || shell.GpuCount > 2 ? 6.4 : 4.5)) : 0;
        var shared = showShared ? Round(body * (sheet < 728 ? 4.3 : 4.95)) : 0;
        var pct = Round(body * 5);
        var engine = showEngine ? Round(body * (sheet < 728 ? 7.3 : 8.7)) : 0;
        var remainder = sheet - pid - ids - n * shared - pct - engine - SystemParameters.VerticalScrollBarWidth - 8;
        var ded = Round(Math.Max(74, Math.Min((remainder - 202) / n, remainder / (n + 1.55))));
        Resources["Process.Pid"] = pid;
        Resources["Process.Ids"] = ids;
        Resources["Process.Ded"] = ded;
        Resources["Process.Shared"] = shared;
        Resources["Process.Pct"] = pct;
        Resources["Process.Engine"] = engine;

        Head.Children.Clear();
        Head.ColumnDefinitions.Clear();
        _buttons.Clear();
        AddHeader("프로세스", 0, ProcessField.Name, left: true);
        AddHeader("PID", pid, ProcessField.Pid);
        if (showIds)
        {
            AddHeader("GPU", ids, ProcessField.Gpu, center: true);
        }

        foreach (var index in model.Columns)
        {
            var label = index < 0 ? "전용 GB" : index < 4 && ded < 94 ? $"G{index} 전용" : $"{ProcessListViewModel.ColumnLabel(index)} 전용";
            AddHeader(label, ded, ProcessField.Dedicated, index);
            if (showShared)
            {
                AddHeader(index < 0 ? "공유 GB" : "공유", shared, ProcessField.Shared, index);
            }
        }

        AddHeader(n > 1 ? "최대 %" : "GPU %", pct, ProcessField.Load);
        if (showEngine)
        {
            AddHeader("엔진", engine, ProcessField.Engine, left: true);
        }
        MarkSort();
        FitRows();
    }

    private void AddHeader(string label, double width, ProcessField field, int index = -1, bool left = false, bool center = false)
    {
        var button = new Button
        {
            Style = (Style)FindResource("LedgerButton"),
            Tag = field,
            HorizontalContentAlignment = left ? HorizontalAlignment.Left : center ? HorizontalAlignment.Center : HorizontalAlignment.Right,
            BorderThickness = new Thickness(field == ProcessField.Dedicated ? 1 : 0, 0, 0, 0),
            Padding = new Thickness(3, 0, center ? 3 : 8, 0),
            ToolTip = (index >= 0 ? ProcessListViewModel.ColumnLabel(index) + " · " : "") + label + " 정렬"
                + (index >= 4 ? "\nW는 WDDM에서만 확인된 어댑터, SW는 소프트웨어 어댑터입니다." : ""),
            FontSize = width is > 0 and < 96 ? 12 : (double)Resources["Process.Meta"],
        };
        button.Click += (_, _) =>
        {
            Model?.SortBy(field, index);
            ScrollSelection();
        };
        Grid.SetColumn(button, Head.ColumnDefinitions.Count);
        Head.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
        Head.Children.Add(button);
        _buttons.Add((button, label, field, index));
    }

    private void MarkSort()
    {
        if (Model is not { } model)
        {
            return;
        }

        var order = model.Sort;
        foreach (var item in _buttons)
        {
            var current = order.Field == item.Field && order.Gpu == item.Index;
            item.Button.Foreground = (Brush)FindResource(current ? "marker" : "fg");
            item.Button.Content = item.Text + (current ? order.Ascending ? " ↑" : " ↓" : "");
        }

        var max = order.Field == ProcessField.Dedicated && order.Gpu < 0;
        Maximum.Foreground = (Brush)FindResource(max ? "marker" : "muted");
        Maximum.Content = "최대 전용" + (max ? order.Ascending ? " ↑" : " ↓" : "");
    }
}
