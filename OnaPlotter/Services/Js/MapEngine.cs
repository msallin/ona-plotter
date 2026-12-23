namespace OnaPlotter.Services.Js;

/// <summary>
/// The renderers of the chart and the History map. Persisted as
/// <see cref="SettingKeys.MapEngine"/>; picked per boot by
/// <see cref="MapEngineFactory"/>.
/// <para>When adding a value:
/// 1. Add the stored spelling in <see cref="MapEngine.ToStored"/> and
///    <see cref="MapEngine.TryParse"/>.
/// 2. Add the display name in <see cref="MapEngine.DisplayName"/>.
/// 3. Create its map for both pages in <see cref="MapEngineFactory"/>.</para>
/// </summary>
public enum MapEngineKind
{
    /// <summary>Leaflet 1.9 through <c>leafletInterop.js</c>. The default
    /// and the fallback every other engine reverts to.</summary>
    Leaflet,
    /// <summary>C#-owned engine with a thin WebGL2 renderer.</summary>
    Gl,
}

/// <summary>
/// Stored spelling, display names and the <c>?mapEngine=</c> URL
/// override for <see cref="MapEngineKind"/>.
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

    /// <summary>Query flag beside a Leaflet override (<c>&amp;engineFailed=1</c>)
    /// that tells the start after a failed engine's reload from the helm's
    /// own choice: the app says why the standard engine is on.</summary>
    public const string EngineFailedParameter = "engineFailed";

    /// <summary>The engine every unknown, missing or failed choice
    /// resolves to.</summary>
    public const MapEngineKind Fallback = MapEngineKind.Leaflet;

    public static string ToStored(MapEngineKind kind) => kind switch
    {
        MapEngineKind.Leaflet => "leaflet",
        MapEngineKind.Gl => "gl",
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
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>The <c>?mapEngine=</c> override in <paramref name="uri"/>,
    /// or null when the parameter is absent or names no engine (the
    /// persisted choice applies). <see cref="MapEngineOverride.Rollback"/>
    /// and <see cref="MapEngineOverride.AfterFailure"/> are set only for
    /// Leaflet, with <c>rollback=1</c> and <c>engineFailed=1</c>.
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
        return new MapEngineOverride(kind,
            Rollback: kind == Fallback && query[RollbackParameter] == "1",
            AfterFailure: kind == Fallback && query[EngineFailedParameter] == "1");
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

    /// <summary>Where the page reloads after its GL engine failed: the
    /// same address asking for Leaflet, with the flag that has the next start
    /// say so. After an override boot that is an
    /// override too and the setting stays; after a boot of the saved choice
    /// it is the rollback link, which persists Leaflet. The address always
    /// names Leaflet, whatever is saved, so the fallback never loops.
    /// <code>
    /// ("https://boat.local/map?focus=1&amp;mapEngine=gl", true)  -> "https://boat.local/map?focus=1&amp;mapEngine=leaflet&amp;engineFailed=1"
    /// ("https://boat.local/map", false)                       -> "https://boat.local/map?mapEngine=leaflet&amp;rollback=1&amp;engineFailed=1"
    /// </code></summary>
    public static string LeafletFallbackUri(string uri, bool fromOverride)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return uri;
        var query = System.Web.HttpUtility.ParseQueryString(parsed.Query);
        query[QueryParameter] = ToStored(Fallback);
        query.Remove(SoftwareGlParameter);
        if (fromOverride) query.Remove(RollbackParameter);
        else query[RollbackParameter] = "1";
        query[EngineFailedParameter] = "1";
        return new UriBuilder(parsed) { Query = query.ToString() }.Uri.AbsoluteUri;
    }

    /// <summary><paramref name="uri"/> without the flags for one start
    /// (<see cref="RollbackParameter"/>, <see cref="EngineFailedParameter"/>),
    /// every other parameter kept; the same string when it has neither.
    /// <para>Example: "https://boat.local/map?mapEngine=leaflet&amp;rollback=1"
    /// -> "https://boat.local/map?mapEngine=leaflet".</para></summary>
    public static string WithoutOneStartFlags(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return uri;
        var query = System.Web.HttpUtility.ParseQueryString(parsed.Query);
        if (query[RollbackParameter] is null && query[EngineFailedParameter] is null) return uri;
        query.Remove(RollbackParameter);
        query.Remove(EngineFailedParameter);
        return new UriBuilder(parsed) { Query = query.ToString() }.Uri.AbsoluteUri;
    }
}

/// <summary>A <c>?mapEngine=</c> boot override. <paramref name="Rollback"/>
/// marks the one that persists: the error bar's "Chart: use Leaflet" link and
/// the reload after a failed saved choice (see
/// <see cref="MapEngine.RollbackParameter"/>). <paramref name="AfterFailure"/>
/// marks every reload after a failed engine
/// (<see cref="MapEngine.EngineFailedParameter"/>).</summary>
public readonly record struct MapEngineOverride(MapEngineKind Kind, bool Rollback = false, bool AfterFailure = false);
