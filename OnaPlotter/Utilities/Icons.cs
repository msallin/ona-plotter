namespace OnaPlotter.Utilities;

/// <summary>
/// Inline-SVG icon library. Each entry is the full <c>&lt;svg&gt;</c>
/// element ready to drop into a Razor component via
/// <c>@((MarkupString)Icons.X)</c>. Icons are stroke-based currentColor
/// glyphs that pick up the parent's CSS colour, so a
/// <c>map-btn</c> renders the icon in the shade of its
/// text.
///
/// <para>Two sizes are exposed: 20×20 (default, map controls + Resources
/// rows) and 14×14 via <see cref="Small"/> (topbar buttons, where a
/// 20-px icon fights the topbar's 32-px-tall row).</para>
/// </summary>
public static class Icons
{
    // Inner-path fragments: just the SVG drawing primitives, no
    // <svg> wrapper. Render() adds the wrapper at the chosen size.
    // Pulled out so the 14-px topbar variants
    // share the same path data as the 20-px map-control variants;
    // a glyph fix lands in one place.
    private const string PathFollow = "<circle cx=\"12\" cy=\"12\" r=\"8\"/><circle cx=\"12\" cy=\"12\" r=\"2\" fill=\"currentColor\"/><path d=\"M12 2v3M12 19v3M2 12h3M19 12h3\"/>";
    private const string PathCompass = "<circle cx=\"12\" cy=\"12\" r=\"9\"/><polygon points=\"12,5 14,13 12,11 10,13\" fill=\"currentColor\" stroke=\"none\"/>";
    private const string PathMoon = "<path d=\"M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z\"/>";
    private const string PathSun = "<circle cx=\"12\" cy=\"12\" r=\"4\"/><path d=\"M12 2v2M12 20v2M4.93 4.93l1.41 1.41M17.66 17.66l1.41 1.41M2 12h2M20 12h2M4.93 19.07l1.41-1.41M17.66 6.34l1.41-1.41\"/>";
    private const string PathAnchor = "<circle cx=\"12\" cy=\"5\" r=\"2\"/><line x1=\"12\" y1=\"7\" x2=\"12\" y2=\"22\"/><line x1=\"8\" y1=\"11\" x2=\"16\" y2=\"11\"/><path d=\"M5 14a7 7 0 0 0 14 0\"/>";
    private const string PathHarbor = "<path d=\"M3 21h18\"/><path d=\"M5 21V11\"/><path d=\"M19 21V11\"/><path d=\"M5 11h14\"/><path d=\"M9 11V5h6v6\"/><path d=\"M12 5V3\"/>";
    private const string PathMob = "<circle cx=\"12\" cy=\"12\" r=\"9\"/><circle cx=\"12\" cy=\"12\" r=\"4\"/><path d=\"M12 3v3M12 18v3M3 12h3M18 12h3\"/>";
    private const string PathFit = "<path d=\"M9 3H5a2 2 0 0 0-2 2v4\"/><path d=\"M15 3h4a2 2 0 0 1 2 2v4\"/><path d=\"M3 15v4a2 2 0 0 0 2 2h4\"/><path d=\"M21 15v4a2 2 0 0 1-2 2h-4\"/>";
    private const string PathCentre = "<circle cx=\"12\" cy=\"12\" r=\"3\" fill=\"currentColor\"/><path d=\"M12 2v4M12 18v4M2 12h4M18 12h4\"/>";
    private const string PathMeasure = "<path d=\"M3 17 L17 3\"/><path d=\"M7 17 L11 13\" stroke-width=\"1.3\"/><path d=\"M13 11 L17 7\" stroke-width=\"1.3\"/><circle cx=\"3\" cy=\"17\" r=\"1.4\" fill=\"currentColor\"/><circle cx=\"17\" cy=\"3\" r=\"1.4\" fill=\"currentColor\"/>";
    private const string PathRoute = "<circle cx=\"5\" cy=\"6\" r=\"2\"/><circle cx=\"19\" cy=\"18\" r=\"2\"/><circle cx=\"12\" cy=\"12\" r=\"1.5\" fill=\"currentColor\"/><path d=\"M7 7 l4 4 M13 13 l4.5 4\" stroke-dasharray=\"3,2\"/>";
    private const string PathFlag = "<path d=\"M4 21V5a2 2 0 0 1 2-2h10l-2 5 2 5H6\"/><line x1=\"4\" y1=\"21\" x2=\"4\" y2=\"13\"/>";
    private const string PathLayers = "<polygon points=\"12,2 22,8.5 12,15 2,8.5\"/><polyline points=\"2,15.5 12,22 22,15.5\"/>";
    private const string PathLegend = "<rect x=\"3\" y=\"4\" width=\"4\" height=\"4\"/><line x1=\"9\" y1=\"6\" x2=\"21\" y2=\"6\"/><rect x=\"3\" y=\"11\" width=\"4\" height=\"4\"/><line x1=\"9\" y1=\"13\" x2=\"21\" y2=\"13\"/><rect x=\"3\" y=\"18\" width=\"4\" height=\"4\"/><line x1=\"9\" y1=\"20\" x2=\"21\" y2=\"20\"/>";
    private const string PathMore = "<circle cx=\"5\" cy=\"12\" r=\"1.8\" fill=\"currentColor\"/><circle cx=\"12\" cy=\"12\" r=\"1.8\" fill=\"currentColor\"/><circle cx=\"19\" cy=\"12\" r=\"1.8\" fill=\"currentColor\"/>";
    private const string PathPlus = "<line x1=\"12\" y1=\"5\" x2=\"12\" y2=\"19\"/><line x1=\"5\" y1=\"12\" x2=\"19\" y2=\"12\"/>";
    private const string PathMinus = "<line x1=\"5\" y1=\"12\" x2=\"19\" y2=\"12\"/>";
    private const string PathMenu = "<line x1=\"4\" y1=\"6\" x2=\"20\" y2=\"6\"/><line x1=\"4\" y1=\"12\" x2=\"20\" y2=\"12\"/><line x1=\"4\" y1=\"18\" x2=\"20\" y2=\"18\"/>";
    // The one mark of what folds: to the right while closed, turned down by CSS.
    private const string PathFold = "<polyline points=\"9,6 15,12 9,18\"/>";
    private const string PathX = "<line x1=\"18\" y1=\"6\" x2=\"6\" y2=\"18\"/><line x1=\"6\" y1=\"6\" x2=\"18\" y2=\"18\"/>";
    private const string PathFullscreenEnter = "<path d=\"M3 8V5a2 2 0 0 1 2-2h3\"/><path d=\"M16 3h3a2 2 0 0 1 2 2v3\"/><path d=\"M21 16v3a2 2 0 0 1-2 2h-3\"/><path d=\"M8 21H5a2 2 0 0 1-2-2v-3\"/>";
    private const string PathFullscreenExit = "<path d=\"M8 3v4a1 1 0 0 1-1 1H3\"/><path d=\"M21 8h-4a1 1 0 0 1-1-1V3\"/><path d=\"M3 16h4a1 1 0 0 1 1 1v4\"/><path d=\"M16 21v-4a1 1 0 0 1 1-1h4\"/>";
    // Help / question-mark inside a circle. Reads as "help" / "what
    // is this?" - used by the Tips / Shortcuts More-menu row so
    // it doesn't share a glyph with the Legend row right above.
    private const string PathHelp = "<circle cx=\"12\" cy=\"12\" r=\"10\"/><path d=\"M9.09 9a3 3 0 0 1 5.83 1c0 2-3 3-3 3\"/><line x1=\"12\" y1=\"17\" x2=\"12.01\" y2=\"17\"/>";
    // Clipboard / note-block. Used as the icon-only form of the
    // alarm-history button on mobile, where "Alarm History 12" /
    // "History" text labels eat too much topbar real estate.
    private const string PathHistory = "<rect x=\"6\" y=\"3\" width=\"12\" height=\"18\" rx=\"2\"/><line x1=\"9\" y1=\"3\" x2=\"15\" y2=\"3\"/><line x1=\"9\" y1=\"9\" x2=\"15\" y2=\"9\"/><line x1=\"9\" y1=\"13\" x2=\"15\" y2=\"13\"/><line x1=\"9\" y1=\"17\" x2=\"13\" y2=\"17\"/>";

    // Magnifier. Phone-width icon-only form of the topbar place
    // search; tapping it expands the search input in place.
    private const string PathSearch = "<circle cx=\"11\" cy=\"11\" r=\"7\"/><line x1=\"16.5\" y1=\"16.5\" x2=\"21\" y2=\"21\"/>";

    // Warning triangle with exclamation. Swapped onto the alarm-log
    // button when active alarms are firing (clipboard switches to
    // history-only state). Triangle stops at top y=3 so it visually
    // balances the History rect's same y=3 baseline; exclamation
    // sized to read at 14 px without losing the dot.
    private const string PathWarning = "<path d=\"M12 3 L22 20 L2 20 Z\"/><line x1=\"12\" y1=\"10\" x2=\"12\" y2=\"15\"/><circle cx=\"12\" cy=\"17.5\" r=\"0.7\" fill=\"currentColor\" stroke=\"none\"/>";

    // A clipboard, for the dialog's Paste.
    private const string PathPaste = "<path d=\"M9 5H7a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V7a2 2 0 0 0-2-2h-2\"/><rect x=\"9\" y=\"3\" width=\"6\" height=\"4\" rx=\"1\"/>";

    // The sidebar's, from Lucide (lucide.dev, MIT), inline so that they show
    // offline and take the colour of their link.
    private const string PathNavDashboard = "<path d=\"m12 14 4-4\"/><path d=\"M3.34 19a10 10 0 1 1 17.32 0\"/>";
    private const string PathNavChart = "<path d=\"M14.106 5.553a2 2 0 0 0 1.788 0l3.659-1.83A1 1 0 0 1 21 4.619v12.764a1 1 0 0 1-.553.894l-4.553 2.277a2 2 0 0 1-1.788 0l-4.212-2.106a2 2 0 0 0-1.788 0l-3.659 1.83A1 1 0 0 1 3 19.381V6.618a1 1 0 0 1 .553-.894l4.553-2.277a2 2 0 0 1 1.788 0z\"/><path d=\"M15 5.764v15\"/><path d=\"M9 3.236v15\"/>";
    private const string PathNavSailSteer = "<circle cx=\"12\" cy=\"12\" r=\"8\"/><path d=\"M12 2v7.5\"/><path d=\"m19 5-5.23 5.23\"/><path d=\"M22 12h-7.5\"/><path d=\"m19 19-5.23-5.23\"/><path d=\"M12 14.5V22\"/><path d=\"M10.23 13.77 5 19\"/><path d=\"M9.5 12H2\"/><path d=\"M10.23 10.23 5 5\"/><circle cx=\"12\" cy=\"12\" r=\"2.5\"/>";
    private const string PathNavWind = "<path d=\"M12.8 19.6A2 2 0 1 0 14 16H2\"/><path d=\"M17.5 8a2.5 2.5 0 1 1 2 4H2\"/><path d=\"M9.8 4.4A2 2 0 1 1 11 8H2\"/>";
    private const string PathNavHistory = "<path d=\"M12 6v6l2 1\"/><path d=\"M12.337 21.994a10 10 0 1 1 9.588-8.767\"/><path d=\"m14 18 4 4 4-4\"/><path d=\"M18 14v8\"/>";
    private const string PathNavStats = "<path d=\"M3 3v16a2 2 0 0 0 2 2h16\"/><path d=\"M7 16h2\"/><path d=\"M7 11h6\"/><path d=\"M7 6h10\"/>";
    private const string PathNavResources = "<rect width=\"20\" height=\"5\" x=\"2\" y=\"3\" rx=\"1\"/><path d=\"M4 8v11a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8\"/><path d=\"M10 12h4\"/>";
    private const string PathNavSettings = "<path d=\"M10 5H3\"/><path d=\"M12 19H3\"/><path d=\"M14 3v4\"/><path d=\"M16 17v4\"/><path d=\"M21 12h-9\"/><path d=\"M21 19h-5\"/><path d=\"M21 5h-7\"/><path d=\"M8 10v4\"/><path d=\"M8 12H3\"/>";
    private const string PathNavExpandMenu = "<path d=\"m6 17 5-5-5-5\"/><path d=\"m13 17 5-5-5-5\"/>";
    private const string PathNavCollapseMenu = "<path d=\"m11 17-5-5 5-5\"/><path d=\"m18 17-5-5 5-5\"/>";

    /// <summary>The <c>&lt;svg&gt;</c> around an inner path. The result is
    /// rendered as markup, so <paramref name="innerPath"/> must be a literal of
    /// this file, never text from the server.</summary>
    private static string Render(string innerPath, int size) =>
        $"<svg width=\"{size}\" height=\"{size}\" viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\" aria-hidden=\"true\">{innerPath}</svg>";

    // Icons at 20 px. Paste is 16 px, for the dialog's button; Fold 14 px,
    // beside small text.
    public static readonly string Fold = Render(PathFold, 14);
    public static readonly string Paste = Render(PathPaste, 16);
    public static readonly string Follow = Render(PathFollow, 20);
    public static readonly string Compass = Render(PathCompass, 20);
    public static readonly string Moon = Render(PathMoon, 20);
    public static readonly string Anchor = Render(PathAnchor, 20);
    public static readonly string Harbor = Render(PathHarbor, 20);
    public static readonly string Mob = Render(PathMob, 20);
    public static readonly string Fit = Render(PathFit, 20);
    public static readonly string Centre = Render(PathCentre, 20);
    public static readonly string Measure = Render(PathMeasure, 20);
    public static readonly string Route = Render(PathRoute, 20);
    public static readonly string Flag = Render(PathFlag, 20);
    public static readonly string Layers = Render(PathLayers, 20);
    public static readonly string Legend = Render(PathLegend, 20);
    public static readonly string More = Render(PathMore, 20);
    public static readonly string Plus = Render(PathPlus, 20);
    public static readonly string X = Render(PathX, 20);
    public static readonly string Help = Render(PathHelp, 20);

    /// <summary>The sidebar's icons. NavMenu's stylesheet sizes them.</summary>
    public static class Nav
    {
        public static readonly string Dashboard = Render(PathNavDashboard, 20);
        public static readonly string Chart = Render(PathNavChart, 20);
        public static readonly string SailSteer = Render(PathNavSailSteer, 20);
        public static readonly string Wind = Render(PathNavWind, 20);
        public static readonly string History = Render(PathNavHistory, 20);
        public static readonly string Stats = Render(PathNavStats, 20);
        public static readonly string Resources = Render(PathNavResources, 20);
        public static readonly string Settings = Render(PathNavSettings, 20);
        public static readonly string ExpandMenu = Render(PathNavExpandMenu, 20);
        public static readonly string CollapseMenu = Render(PathNavCollapseMenu, 20);
    }

    /// <summary>
    /// 14-px variants for the topbar row, where the surrounding chrome
    /// is shorter than the map-control bar's 36-px buttons. Lets the
    /// helm read the topbar at a glance without the icons crowding
    /// the row's vertical breathing room.
    /// </summary>
    public static class Small
    {
        public static readonly string Plus = Render(PathPlus, 14);
        public static readonly string Minus = Render(PathMinus, 14);
        public static readonly string Moon = Render(PathMoon, 14);
        public static readonly string Sun = Render(PathSun, 14);
        public static readonly string FullscreenEnter = Render(PathFullscreenEnter, 14);
        public static readonly string FullscreenExit = Render(PathFullscreenExit, 14);
        public static readonly string History = Render(PathHistory, 14);
        public static readonly string Warning = Render(PathWarning, 14);
        public static readonly string Search = Render(PathSearch, 14);
        public static readonly string Menu = Render(PathMenu, 14);
    }
}
