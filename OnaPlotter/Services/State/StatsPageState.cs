using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.State;

/// <summary>
/// The Stats page from one visit to the next, until the app is loaded again:
/// what the helm chose and the totals of the last compute, so that a look at
/// the chart costs neither.
/// </summary>
public sealed class StatsPageState
{
    public StatsPageState(TimeProvider time)
    {
        var now = time.GetLocalNow().DateTime;
        Window = new HistoryWindow(HistoryWindow.PresetOf("7d"), IsCustom: false, now.Date.AddDays(-7), now);
    }

    public HistoryWindow Window { get; set; }

    /// <summary>One of <see cref="TrackChoices.Resolutions"/>.</summary>
    public string Resolution { get; set; } = "5m";

    /// <summary>The server has answered a compute: without
    /// <see cref="Totals"/>, the window was empty.</summary>
    public bool Answered { get; set; }

    /// <summary>Whether the daily-breakdown table was expanded the
    /// last time the helm looked. Liveaboards/voyagers leave it
    /// open; daysailors close it; we round-trip the choice.</summary>
    public bool ShowDaily { get; set; }

    /// <summary>Why the last compute got no track from the server; null
    /// when it answered.</summary>
    public ApiResult? Failure { get; set; }

    /// <summary>The last computed totals, or null if no compute has
    /// run yet. Cached as the actual record, not just the inputs -
    /// the helm sees the SAME numbers they saw, even if the
    /// underlying server data has shifted while they were on
    /// /map.</summary>
    public StatsTotals? Totals { get; set; }

    /// <summary>The resolution <see cref="Totals"/> were computed at.</summary>
    public string TotalsResolution { get; set; } = "";

    /// <summary>The daily rows that paired with <see cref="Totals"/>.</summary>
    public IReadOnlyList<DailyStats> Daily { get; set; } = [];
}
