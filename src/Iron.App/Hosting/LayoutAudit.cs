using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using Iron.App.Presentation;

namespace Iron.App.Hosting;

public sealed record LayoutIssue(string Kind, string Text, double Need, double Have, string Where);

/// <summary>
/// Checks a laid-out screen the way the UAT asks (글자 잘림 · 겹침 · 가로 스크롤 0건): text wider or taller than its box
/// (ellipsis included), text whose box is cut by the layout, elements past the right or bottom edge, horizontal scrolling,
/// and two texts drawn over each other.
/// </summary>
internal static class LayoutAudit
{
    public static List<LayoutIssue> Check(FrameworkElement root)
    {
        var issues = new List<LayoutIssue>();
        var texts = new List<(TextBlock Block, Rect Ink)>();
        var scale = VisualTreeHelper.GetDpi(root).PixelsPerDip;
        foreach (var element in Walk(root))
        {
            if (!IsShown(element, root))
            {
                continue;
            }

            if (element is ScrollViewer sv && sv.ExtentWidth > sv.ViewportWidth + 0.5 && sv.ViewportWidth > 0)
            {
                issues.Add(new LayoutIssue("hscroll", Name(sv), sv.ExtentWidth, sv.ViewportWidth, PathOf(sv, root)));
            }

            if (element is TextBlock tb && tb.ActualWidth > 0 && tb.ActualHeight > 0)
            {
                var text = TextOf(tb);
                if (string.IsNullOrWhiteSpace(text) || InsideTextBox(tb))
                {
                    continue;
                }

                var box = new Size(Math.Max(0, tb.ActualWidth - tb.Padding.Left - tb.Padding.Right), Math.Max(0, tb.ActualHeight - tb.Padding.Top - tb.Padding.Bottom));
                var ft = Format(tb, text, scale);
                if (tb.TextWrapping == TextWrapping.NoWrap)
                {
                    if (ft.WidthIncludingTrailingWhitespace > box.Width + 0.75)
                    {
                        issues.Add(new LayoutIssue("text-clipped", text, Math.Round(ft.WidthIncludingTrailingWhitespace, 1), Math.Round(box.Width, 1), PathOf(tb, root)));
                    }
                }
                else
                {
                    ft.MaxTextWidth = Math.Max(1, box.Width);
                    if (ft.Height > box.Height + 0.75)
                    {
                        issues.Add(new LayoutIssue("text-clipped-height", text, Math.Round(ft.Height, 1), Math.Round(box.Height, 1), PathOf(tb, root)));
                    }
                }

                if (LayoutInformation.GetLayoutClip(tb) is { } clip && !clip.IsEmpty() && clip.Bounds.Width + 0.75 < Math.Min(ft.WidthIncludingTrailingWhitespace, tb.ActualWidth))
                {
                    issues.Add(new LayoutIssue("text-layout-clip", text, Math.Round(tb.ActualWidth, 1), Math.Round(clip.Bounds.Width, 1), PathOf(tb, root)));
                }

                var origin = tb.TransformToAncestor(root).Transform(new Point(0, 0));
                var inkWidth = Math.Min(tb.TextWrapping == TextWrapping.NoWrap ? ft.WidthIncludingTrailingWhitespace : box.Width, tb.ActualWidth);
                var x = tb.TextAlignment switch
                {
                    TextAlignment.Right => origin.X + tb.ActualWidth - inkWidth,
                    TextAlignment.Center => origin.X + (tb.ActualWidth - inkWidth) / 2,
                    _ => origin.X,
                };
                var ink = new Rect(x, origin.Y, inkWidth, tb.ActualHeight);
                // Rows scrolled out of a list are clipped by its viewport: only the visible part can overlap anything.
                if (Viewport(tb, root) is { } viewport)
                {
                    ink.Intersect(viewport);
                    if (ink.IsEmpty || ink.Height < 1)
                    {
                        continue;
                    }
                }

                texts.Add((tb, ink));
            }

            if (element is FrameworkElement fe && fe != root && fe.ActualWidth > 0 && !InsideScrollContent(fe, root) && !InsidePopupOrTooltip(fe))
            {
                var bounds = fe.TransformToAncestor(root).TransformBounds(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
                if (bounds.Right > root.ActualWidth + 0.75 || bounds.Bottom > root.ActualHeight + 0.75)
                {
                    issues.Add(new LayoutIssue("outside-window", Name(fe), Math.Round(bounds.Right, 1), Math.Round(root.ActualWidth, 1), PathOf(fe, root)));
                }
            }
        }

        for (var i = 0; i < texts.Count; i++)
        {
            for (var j = i + 1; j < texts.Count; j++)
            {
                var a = texts[i].Ink;
                var b = texts[j].Ink;
                var overlap = Rect.Intersect(a, b);
                if (!overlap.IsEmpty && overlap.Width > 1.5 && overlap.Height > 3)
                {
                    issues.Add(new LayoutIssue("text-overlap", TextOf(texts[i].Block) + " ⟂ " + TextOf(texts[j].Block), Math.Round(overlap.Width, 1),
                        Math.Round(overlap.Height, 1), PathOf(texts[i].Block, root)));
                }
            }
        }

        CheckGpuCards(root, issues);
        CheckOverviewRows(root, issues);
        return issues;
    }

    /// <summary>
    /// GPU cards (Border#GpuCard) sharing a row must be the same size: an uneven grid ("gpu-card-uneven") means a template or the
    /// column count went wrong (UI_SPEC §3.2).
    /// </summary>
    private static void CheckGpuCards(FrameworkElement root, List<LayoutIssue> issues)
    {
        var cards = Walk(root).OfType<Border>().Where(b => b.Name == "GpuCard" && b.ActualWidth > 0 && IsShown(b, root))
            .Select(b => b.TransformToAncestor(root).TransformBounds(new Rect(0, 0, b.ActualWidth, b.ActualHeight)))
            .ToList();
        foreach (var row in cards.GroupBy(r => Math.Round(r.Top)))
        {
            var list = row.ToList();
            var w = list.Max(r => r.Width) - list.Min(r => r.Width);
            var h = list.Max(r => r.Height) - list.Min(r => r.Height);
            if (w > 1 || h > 1)
            {
                issues.Add(new LayoutIssue("gpu-card-uneven", $"{list.Count} cards at y={row.Key}", Math.Round(Math.Max(w, h), 1), 1, "GpuGrid"));
            }
        }
    }

    /// <summary>The overview's process list shows whole rows only ("process-row-partial": a row cut by the panel's bottom).</summary>
    private static void CheckOverviewRows(FrameworkElement root, List<LayoutIssue> issues)
    {
        foreach (var list in Walk(root).OfType<ListBox>().Where(l => l.Name == "OverviewList" && l.ActualHeight > 0 && IsShown(l, root)))
        {
            var bounds = list.TransformToAncestor(root).TransformBounds(new Rect(list.RenderSize));
            var headers = (list.FindName("Head") as Grid)?.Children.OfType<Button>()
                .Where(b => b.Tag is ProcessField.Pid or ProcessField.Load)
                .ToDictionary(b => (ProcessField)b.Tag, b => b.TransformToAncestor(root).TransformBounds(new Rect(b.RenderSize)));
            foreach (var item in Walk(list).OfType<ListBoxItem>().Where(i => i.ActualHeight > 0))
            {
                // A recycling panel may keep entire containers before and after the scroll viewport.
                var view = Rect.Intersect(bounds, Viewport(item, root) ?? bounds);
                var row = item.TransformToAncestor(root).TransformBounds(new Rect(item.RenderSize));
                if (ProcessViewport.IsPartial(row.Top, row.Bottom, view.Top, view.Bottom))
                {
                    issues.Add(new LayoutIssue("process-row-partial", (item.DataContext as ProcessRowViewModel)?.Name ?? "?",
                        Math.Round(row.Height, 1), Math.Round(Rect.Intersect(view, row).Height, 1), PathOf(item, root)));
                }
                if (Rect.Intersect(view, row).Height <= .75 || item.DataContext is not ProcessRowViewModel)
                {
                    continue;
                }

                // A recycled row can be wider than its scroll presenter after a resize. Inspect
                // column boundaries before clipping, including cells outside the visible area.
                var cells = Walk(item).OfType<TextBlock>().Where(t => t.Name is "PidCell" or "LoadCell").ToList();
                if (headers?.Count != 2 || cells.Count != 2)
                {
                    issues.Add(new LayoutIssue("process-columns-missing", "PID / %", 2, cells.Count, PathOf(item, root)));
                    continue;
                }
                foreach (var cell in cells)
                {
                    var column = headers[cell.Name == "PidCell" ? ProcessField.Pid : ProcessField.Load];
                    var box = cell.TransformToAncestor(root).TransformBounds(new Rect(cell.RenderSize));
                    if (ProcessViewport.IsMisaligned(column.Right, box.Right, view.Right))
                    {
                        issues.Add(new LayoutIssue("process-column-offset", cell.Name, Math.Round(column.Right, 2),
                            Math.Round(box.Right, 2), $"row {row.Width:0.##} / viewport {view.Width:0.##}"));
                    }
                }
            }
        }
    }

    /// <summary>The visible area (root coordinates) of the scroll viewer the element is inside, if any.</summary>
    private static Rect? Viewport(DependencyObject element, FrameworkElement root)
    {
        for (var e = VisualTreeHelper.GetParent(element); e is not null && e != root; e = VisualTreeHelper.GetParent(e))
        {
            if (e is ScrollContentPresenter presenter)
            {
                return presenter.TransformToAncestor(root).TransformBounds(new Rect(0, 0, presenter.ActualWidth, presenter.ActualHeight));
            }
        }

        return null;
    }

    private static FormattedText Format(TextBlock tb, string text, double scale)
        => new(text, CultureInfo.CurrentUICulture, tb.FlowDirection,
            new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch), tb.FontSize, Brushes.Black, null,
            TextOptions.GetTextFormattingMode(tb), scale);

    public static string TextOf(TextBlock tb)
    {
        if (tb.Inlines.Count == 0)
        {
            return tb.Text ?? "";
        }

        var sb = new StringBuilder();
        foreach (var inline in tb.Inlines)
        {
            sb.Append(inline is Run run ? run.Text : new TextRange(inline.ContentStart, inline.ContentEnd).Text);
        }

        return sb.ToString();
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; i--)
            {
                stack.Push(VisualTreeHelper.GetChild(current, i));
            }
        }
    }

    /// <summary>Visible all the way up to the root (IsVisible needs a window; offscreen renders have none).</summary>
    private static bool IsShown(DependencyObject element, DependencyObject root)
    {
        for (var e = element; e is not null; e = VisualTreeHelper.GetParent(e))
        {
            if (e is UIElement u && (u.Visibility != Visibility.Visible || u.Opacity == 0))
            {
                return false;
            }

            if (e is FrameworkElement fe && e != element && (fe.ActualWidth <= 0 || fe.ActualHeight <= 0) && e is not Canvas)
            {
                return false;
            }

            if (e is FrameworkElement slot && LayoutInformation.GetLayoutClip(slot) is { } clip && (clip.IsEmpty() || clip.Bounds.Width < 0.5 || clip.Bounds.Height < 0.5))
            {
                return false;
            }

            if (e == root)
            {
                return true;
            }
        }

        return true;
    }

    private static bool InsideTextBox(DependencyObject element)
    {
        for (var e = VisualTreeHelper.GetParent(element); e is not null; e = VisualTreeHelper.GetParent(e))
        {
            if (e is TextBoxBase or ComboBox)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Content of a vertical scroll viewer may extend below the window (it scrolls); only its width is checked.</summary>
    private static bool InsideScrollContent(DependencyObject element, DependencyObject root)
    {
        for (var e = VisualTreeHelper.GetParent(element); e is not null && e != root; e = VisualTreeHelper.GetParent(e))
        {
            if (e is ScrollContentPresenter)
            {
                return true;
            }
        }

        return false;
    }

    private static bool InsidePopupOrTooltip(DependencyObject element)
    {
        for (var e = element; e is not null; e = VisualTreeHelper.GetParent(e))
        {
            if (e is Popup or ToolTip)
            {
                return true;
            }
        }

        return false;
    }

    private static string Name(FrameworkElement fe) => string.IsNullOrEmpty(fe.Name) ? fe.GetType().Name : $"{fe.GetType().Name}#{fe.Name}";

    private static string PathOf(DependencyObject element, DependencyObject root)
    {
        var parts = new List<string>();
        for (var e = element; e is not null && e != root && parts.Count < 7; e = VisualTreeHelper.GetParent(e))
        {
            if (e is FrameworkElement fe && (fe is UserControl or Border or ItemsControl || !string.IsNullOrEmpty(fe.Name)))
            {
                parts.Add(Name(fe));
            }
        }

        parts.Reverse();
        return string.Join(" > ", parts);
    }
}

/// <summary>Counts WPF binding errors (a binding path that does not exist, a converter that fails) while a check runs.</summary>
internal sealed class BindingErrorListener : TraceListener
{
    private readonly List<string> _messages = [];
    private readonly StringBuilder _line = new();

    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (_messages)
            {
                return [.. _messages];
            }
        }
    }

    public static BindingErrorListener Attach()
    {
        var listener = new BindingErrorListener();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        PresentationTraceSources.ResourceDictionarySource.Listeners.Add(listener);
        PresentationTraceSources.ResourceDictionarySource.Switch.Level = SourceLevels.Warning;
        return listener;
    }

    public override void Write(string? message) => _line.Append(message);

    public override void WriteLine(string? message)
    {
        _line.Append(message);
        lock (_messages)
        {
            _messages.Add(_line.ToString());
        }

        _line.Clear();
    }
}
