using OnaPlotter.Utilities;

namespace OnaPlotter.Services.State;

/// <summary>The two views of the History page: the track with its playback, or
/// the list of its trips.</summary>
public enum HistoryView { Map, Table }

/// <summary>
/// What the helm chose on the History page, kept from one visit to the next
/// until the app is loaded again. The track is not: each visit loads it anew,
/// so that no old trips are shown.
/// </summary>
public sealed class HistoryPageState
{
    public HistoryPageState(TimeProvider time)
    {
        var now = time.GetLocalNow().DateTime;
        Window = new HistoryWindow(HistoryWindow.PresetOf("1d"), IsCustom: false, now.AddHours(-6), now);
    }

    public HistoryWindow Window { get; set; }

    /// <summary>One of <see cref="TrackChoices.Resolutions"/>. 5 m gives a day
    /// 288 points and a week about 2 000, quick over a satellite link and
    /// smooth in playback.</summary>
    public string Resolution { get; set; } = "5m";

    public HistoryView View { get; set; } = HistoryView.Map;
}
