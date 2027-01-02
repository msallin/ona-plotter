using System.Globalization;

namespace OnaPlotter.Utilities;

/// <summary>
/// Places the chart's long-press / right-click menu so every item stays
/// reachable on any screen. A press in the upper half opens the menu
/// downward from the finger; a press in the lower half opens it upward,
/// so it never runs under the control bar or off the bottom of a
/// landscape phone. The room left in that direction is handed to CSS
/// as <c>--ctx-room</c>, which caps the menu height (it scrolls past
/// that).
/// </summary>
public static class ContextMenuPlacement
{
    /// <summary>
    /// Inline style for <c>.map-context-menu</c>. Coordinates are layout
    /// pixels inside the map container.
    /// <para>Example: (120, 100, 800) ->
    /// <c>left:min(120px, 100cqi - var(--ctx-width, 0px));top:100px;--ctx-room:calc(100cqb - 100px - var(--panel-bottom) - 8px)</c>;
    /// (120, 600, 800) ->
    /// <c>left:...;bottom:200px;--ctx-room:calc(600px - var(--hud-edge))</c>.
    /// <c>--ctx-width</c> is the width context-menu.css keeps for the menu on a short
    /// map.</para>
    /// </summary>
    public static string Style(double x, double y, double mapHeight)
    {
        string left = $"left:min({Px(x)}, 100cqi - var(--ctx-width, 0px))";
        bool openUpward = mapHeight > 0 && y > mapHeight / 2;
        return openUpward
            ? $"{left};bottom:{Px(mapHeight - y)};--ctx-room:calc({Px(y)} - var(--hud-edge))"
            : $"{left};top:{Px(y)};--ctx-room:calc(100cqb - {Px(y)} - var(--panel-bottom) - 8px)";
    }

    private static string Px(double v) =>
        Math.Max(0, Math.Round(v, 1)).ToString(CultureInfo.InvariantCulture) + "px";
}
