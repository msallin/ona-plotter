namespace OnaPlotter.Services.Js;

/// <summary>
/// The chart renderers the Map page can run on. Persisted as
/// <see cref="SettingKeys.MapEngine"/>; picked per boot by
/// <see cref="MapEngineFactory"/>.
/// <para>When adding a value:
/// 1. Add the stored spelling in <see cref="MapEngine.ToStored"/> and
///    <see cref="MapEngine.TryParse"/>.
/// 2. Add the display name in <see cref="MapEngine.DisplayName"/>.
/// 3. Create its map per page in <see cref="MapEngineFactory"/> and flip
///    <see cref="MapEngine.RunsOn"/> for each page it boots on.</para>
/// </summary>
public enum MapEngineKind
{
    /// <summary>Leaflet 1.9 through <c>leafletInterop.js</c>. The default
    /// and the fallback every other engine reverts to.</summary>
    Leaflet,
    /// <summary>C#-owned engine with a thin WebGL2 renderer.</summary>
    Gl,
    /// <summary>MapLibre GL JS.</summary>
    MapLibre,
}

/// <summary>
/// Stored spelling, display names, availability and the
/// <c>?mapEngine=</c> URL override for <see cref="MapEngineKind"/>.
/// </summary>
public static class MapEngine
{
    /// <summary>Query parameter that picks the engine for one boot
    /// (Playwright legs, bench runs) without persisting it, whatever it
    /// names: a bookmark, a test URL or browser Back to one never changes
    /// the helm's setting.</summary>
    public const string QueryParameter = "mapEngine";

    /// <summary>The error bar's rollback flag:
    /// <c>?mapEngine=leaflet&amp;rollback=1</c> ("Chart: use Leaflet")
    /// persists Leaflet and clears the failed-boot counter
    /// (<see cref="MapEngineBootGuard.BeginAsync"/>), and
    /// <see cref="MapEngineFactory"/> then drops the flag from the address
    /// so Back, a reload or a bookmark of that page cannot roll back a
    /// later choice. It means nothing beside any other engine.</summary>
    public const string RollbackParameter = "rollback";

    /// <summary>The engine every unknown, missing or failed choice
    /// resolves to.</summary>
    public const MapEngineKind Fallback = MapEngineKind.Leaflet;

    public static string ToStored(MapEngineKind kind) => kind switch
    {
        MapEngineKind.Leaflet => "leaflet",
        MapEngineKind.Gl => "gl",
        MapEngineKind.MapLibre => "maplibre",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>Case-insensitive; surrounding whitespace ignored.
    /// "Leaflet " parses, "leaflet2" does not.</summary>
    public static bool TryParse(string? text, out MapEngineKind kind)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "leaflet": kind = MapEngineKind.Leaflet; return true;
            case "gl": kind = MapEngineKind.Gl; return true;
            case "maplibre": kind = MapEngineKind.MapLibre; return true;
            default: kind = Fallback; return false;
        }
    }

    /// <summary>Stored text to a kind; unknown or missing text reads as
    /// <see cref="Fallback"/> so a value written by a newer build never
    /// strands the chart.</summary>
    public static MapEngineKind Parse(string? text) => TryParse(text, out var kind) ? kind : Fallback;

    public static string DisplayName(MapEngineKind kind) => kind switch
    {
        MapEngineKind.Leaflet => "Leaflet",
        MapEngineKind.Gl => "WebGL (Ona engine)",
        MapEngineKind.MapLibre => "MapLibre GL",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>True for engines this build can boot on at least one
    /// page from the setting. The others stay listed (disabled) in
    /// Settings and reachable through the URL override, where
    /// <see cref="MapEngineFactory"/> falls back to Leaflet.</summary>
    public static bool IsAvailable(MapEngineKind kind) =>
        RunsOn(kind, MapEnginePage.Chart) || RunsOn(kind, MapEnginePage.History);

    /// <summary>Whether this build runs <paramref name="kind"/> on
    /// <paramref name="page"/>, chosen in Settings or, with
    /// <paramref name="byOverride"/>, by a one-boot <c>?mapEngine=</c>. A
    /// page an engine does not run on draws with Leaflet without counting
    /// a failed boot, so choosing the GL engine for the History page never
    /// reverts the setting from the chart page.
    /// <para>Engine A draws the chart only for an override: its chart
    /// layers are still being built, so a saved GL choice boots Leaflet on
    /// <c>/map</c> and GL on <c>/history</c>, and the picker says
    /// "History only".</para>
    /// <para>When an engine reaches a page: flip it here and create its
    /// map for that page in <see cref="MapEngineFactory"/>.</para></summary>
    public static bool RunsOn(MapEngineKind kind, MapEnginePage page, bool byOverride = false) => kind switch
    {
        MapEngineKind.Leaflet => true,
        MapEngineKind.Gl => page == MapEnginePage.History || byOverride,
        MapEngineKind.MapLibre => false,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>The <c>?mapEngine=</c> override in <paramref name="uri"/>,
    /// or null when the parameter is absent or names no engine (the
    /// persisted choice applies). <see cref="MapEngineOverride.Rollback"/>
    /// is set only for Leaflet with <c>rollback=1</c>.
    /// <code>
    /// "https://boat.local/map?mapEngine=leaflet"              -> (Leaflet, no rollback)
    /// "https://boat.local/map?mapEngine=leaflet&amp;rollback=1"   -> (Leaflet, rollback)
    /// "https://boat.local/map?mapEngine=gl&amp;rollback=1"        -> (Gl, no rollback)
    /// "https://boat.local/map?focus=route:1&amp;mapEngine=GL"     -> (Gl, no rollback)
    /// "https://boat.local/map?mapEngine=webgpu"               -> null
    /// </code></summary>
    public static MapEngineOverride? FromQuery(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return null;
        var query = System.Web.HttpUtility.ParseQueryString(parsed.Query);
        if (!TryParse(query[QueryParameter], out var kind)) return null;
        return new MapEngineOverride(kind, Rollback: kind == Fallback && query[RollbackParameter] == "1");
    }

    /// <summary>Query flag that lets Engine A start on a software WebGL
    /// context (<c>?glSoftware=1</c>): CI's SwiftShader. Without it a
    /// context with a major performance caveat is refused and the map
    /// falls back to Leaflet, which composites faster than software GL.</summary>
    public const string SoftwareGlParameter = "glSoftware";

    /// <summary>Whether <paramref name="uri"/> carries <c>glSoftware=1</c>.
    /// <para>Example: "https://boat.local/history?mapEngine=gl&amp;glSoftware=1" -> true.</para></summary>
    public static bool AllowsSoftwareGl(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return false;
        return System.Web.HttpUtility.ParseQueryString(parsed.Query)[SoftwareGlParameter] == "1";
    }

    /// <summary>Where the chart page reloads after its GL engine failed: the
    /// same address without the engine override when the boot was one (the
    /// next boot reads the setting, and a saved GL choice boots Leaflet on
    /// the chart), else with the rollback link, which persists Leaflet.
    /// Neither asks for GL, so the fallback never loops.
    /// <code>
    /// ("https://boat.local/map?mapEngine=gl&amp;focus=1", true)  -> "https://boat.local/map?focus=1"
    /// ("https://boat.local/map", false)                       -> "https://boat.local/map?mapEngine=leaflet&amp;rollback=1"
    /// </code></summary>
    public static string LeafletFallbackUri(string uri, bool fromOverride)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return uri;
        var query = System.Web.HttpUtility.ParseQueryString(parsed.Query);
        if (fromOverride)
        {
            query.Remove(QueryParameter);
            query.Remove(SoftwareGlParameter);
        }
        else
        {
            query[QueryParameter] = ToStored(Fallback);
            query[RollbackParameter] = "1";
        }
        return new UriBuilder(parsed) { Query = query.ToString() }.Uri.AbsoluteUri;
    }

    /// <summary><paramref name="uri"/> without the <see cref="RollbackParameter"/>
    /// flag, every other parameter kept; the same string when it has none.
    /// <para>Example: "https://boat.local/map?mapEngine=leaflet&amp;rollback=1"
    /// -> "https://boat.local/map?mapEngine=leaflet".</para></summary>
    public static string WithoutRollback(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return uri;
        var query = System.Web.HttpUtility.ParseQueryString(parsed.Query);
        if (query[RollbackParameter] is null) return uri;
        query.Remove(RollbackParameter);
        return new UriBuilder(parsed) { Query = query.ToString() }.Uri.AbsoluteUri;
    }
}

/// <summary>The pages with a map, each started through
/// <see cref="MapEngineFactory"/>.</summary>
public enum MapEnginePage
{
    /// <summary>The chart (<c>/map</c>).</summary>
    Chart,
    /// <summary>The track history (<c>/history</c>).</summary>
    History,
}

/// <summary>A <c>?mapEngine=</c> boot override. <paramref name="Rollback"/>
/// marks the error bar's "Chart: use Leaflet" link, the one override that
/// persists (see <see cref="MapEngine.RollbackParameter"/>).</summary>
public readonly record struct MapEngineOverride(MapEngineKind Kind, bool Rollback = false);
