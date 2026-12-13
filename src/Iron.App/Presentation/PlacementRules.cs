namespace Iron.App.Presentation;

/// <summary>Where the window is: maximized, or its frame in physical pixels (a minimized window is never compared).</summary>
public readonly record struct WindowPlacement(bool Maximized, int Left, int Top, int Width, int Height);

/// <summary>
/// Restoring from the tray keeps the user's placement (real PC check, 2026-12-13: a window resized by hand came back
/// maximized). The app places the window only for its own layouts (전체 / ◧ 절반); once the window differs from what the app
/// set — dragged, resized, Windows Snap, the maximize button — the placement is the user's and is left as it is.
/// </summary>
public static class PlacementRules
{
    /// <summary>True when the window is no longer where the app last put it.</summary>
    public static bool IsUserPlaced(WindowPlacement? applied, WindowPlacement now)
    {
        if (applied is not { } a)
        {
            return false;
        }

        if (a.Maximized != now.Maximized)
        {
            return true;
        }

        return !now.Maximized && (a.Left != now.Left || a.Top != now.Top || a.Width != now.Width || a.Height != now.Height);
    }

    /// <summary>
    /// Showing the window from the tray (or after a display, DPI or taskbar change): the app's layout is applied again only
    /// when the app never placed the window yet, or the window is still where the app put it.
    /// </summary>
    public static bool ReapplyLayout(WindowPlacement? applied, bool userPlaced) => applied is null || !userPlaced;
}
