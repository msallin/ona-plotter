namespace OnaPlotter.Services.Map;

/// <summary>What a <see cref="ForecastOverlay"/> forecasts.</summary>
public enum ForecastKind
{
    Wind,
}

/// <summary>What the helm should know about a forecast on the chart.</summary>
public enum ForecastState
{
    /// <summary>Switched off.</summary>
    Off,
    /// <summary>All of the view is on the chart, and recent.</summary>
    Ready,
    /// <summary>Some of the view is still on its way.</summary>
    Loading,
    /// <summary>On the chart, but old or without a way to a newer
    /// one.</summary>
    Stale,
    /// <summary>On the chart and recent, but for some places that could not
    /// be had.</summary>
    Incomplete,
    /// <summary>Nothing on the chart, and it could not be had.</summary>
    NotLoaded,
    /// <summary>Loaded, but it says nothing for the time shown.</summary>
    NoForecast,
    /// <summary>The server has no plugin that forecasts this.</summary>
    NoProvider,
    /// <summary>The server wants a login first.</summary>
    LoginNeeded,
}

/// <summary>The state of a forecast on the chart.</summary>
/// <param name="State">The state.</param>
/// <param name="FetchedUtc">When the oldest of what the chart shows was
/// fetched; null when it shows nothing.</param>
public readonly record struct ForecastStatus(ForecastState State, DateTime? FetchedUtc = null);
