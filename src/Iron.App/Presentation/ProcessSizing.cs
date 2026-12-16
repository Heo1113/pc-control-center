namespace Iron.App.Presentation;

/// <summary>Size the current process matrix from its actual content area, excluding the window frame.</summary>
internal static class ProcessSizing
{
    // Leave enough room for names, PID, GPU IDs, two allocation pairs and a scrollbar.
    public static double InspectorWidth(double contentWidth, double gap)
    {
        var preferred = Math.Clamp(contentWidth * .275, 272, 470);
        var available = contentWidth - 672 - 2 - gap;
        return available < 272 ? 0 : Math.Min(preferred, available);
    }

    /// <summary>Item scrolling needs equal whole-pixel rows. Share spare pixels across the visible rows.</summary>
    public static (double Row, double List) FitRows(double viewport, double scale, double target)
    {
        var pixels = Math.Max(0, (int)Math.Round(viewport * scale));
        var minimum = (int)Math.Ceiling((target - 1) * scale);
        var desired = (int)Math.Round(pixels / (target * scale));
        var count = Math.Max(1, Math.Min(desired, pixels / minimum));
        var row = Math.Clamp(pixels / count, minimum, (int)Math.Round((target + 3) * scale));
        return (row / scale, Math.Min(pixels, row * count) / scale);
    }
}
