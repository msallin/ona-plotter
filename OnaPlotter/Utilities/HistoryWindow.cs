namespace OnaPlotter.Utilities;

/// <summary>A window that ends now, as the History and the Stats page offer
/// it.</summary>
public sealed record HistoryPreset(string Value, string Label, TimeSpan Length);

/// <summary>
/// The part of the boat's history a page is about: a preset, or the helm's own
/// range between two readings of the helm's clock. It holds both, so that a
/// change from one to the other and back finds what was there.
/// </summary>
/// <param name="FromLocal">The start of the helm's own range; null while its
/// field is empty.</param>
/// <param name="ToLocal">Its end, likewise.</param>
public sealed record HistoryWindow(HistoryPreset Preset, bool IsCustom, DateTime? FromLocal, DateTime? ToLocal)
{
    public static IReadOnlyList<HistoryPreset> Presets { get; } =
    [
        new("1h", "Last 1 hour", TimeSpan.FromHours(1)),
        new("6h", "Last 6 hours", TimeSpan.FromHours(6)),
        new("1d", "Today (24 h)", TimeSpan.FromDays(1)),
        new("3d", "Last 3 days", TimeSpan.FromDays(3)),
        new("7d", "Last 7 days", TimeSpan.FromDays(7)),
        new("30d", "Last 30 days", TimeSpan.FromDays(30)),
        new("90d", "Last 90 days", TimeSpan.FromDays(90)),
        new("365d", "Last year", TimeSpan.FromDays(365)),
    ];

    /// <summary>How long a page waits for the track of a window. A healthy
    /// server answers in seconds, also over a satellite link: after that it is
    /// stuck, or was asked for more points than it can give.</summary>
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The preset of that <see cref="HistoryPreset.Value"/>, which is
    /// one of <see cref="Presets"/>.</summary>
    public static HistoryPreset PresetOf(string value) => Presets.Single(p => p.Value == value);

    /// <summary>The length of a window that ends now, which the server counts
    /// back by its own clock; null for the helm's own range.</summary>
    public TimeSpan? Length => IsCustom ? null : Preset.Length;

    /// <summary>What the helm has to change before the window can be loaded,
    /// or null.</summary>
    public string? Problem => !IsCustom ? null
        // A year that is still being typed is one of the first; the bounds also
        // keep the conversion to UTC within what a DateTime holds.
        : FromLocal is not { Year: > 1 and < 9999 } from || ToLocal is not { Year: > 1 and < 9999 } to
            ? "Enter a start and an end"
        : from >= to ? "The end must be after the start"
        : null;

    /// <summary>The window's ends in UTC, of one without a
    /// <see cref="Problem"/>.</summary>
    /// <param name="zone">The zone of the helm's clock.</param>
    public (DateTimeOffset From, DateTimeOffset To) Resolve(DateTimeOffset now, TimeZoneInfo zone) => IsCustom
        ? (Utc(FromLocal!.Value, zone), Utc(ToLocal!.Value, zone))
        : (now - Preset.Length, now);

    /// <summary>The helm's own range between two instants.</summary>
    /// <param name="zone">The zone of the helm's clock.</param>
    public HistoryWindow Between(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone) => this with
    {
        IsCustom = true,
        FromLocal = TimeZoneInfo.ConvertTime(from, zone).DateTime,
        ToLocal = TimeZoneInfo.ConvertTime(to, zone).DateTime,
    };

    // By the offset, as ConvertTimeToUtc throws for a time that the clocks
    // skipped in spring.
    private static DateTimeOffset Utc(DateTime local, TimeZoneInfo zone) =>
        new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
}
