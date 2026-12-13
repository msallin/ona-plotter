using OnaPlotter.Models;

namespace OnaPlotter.Services.Weather;

/// <summary>
/// What the app knows about the server's weather: whether a provider is
/// there, the own-position forecast, the warnings at the boat's position
/// and the last failure. Written only by <see cref="WeatherPoller"/>;
/// read by the HUD card, the Dashboard, the Paths page and the WEATHER
/// alarm. No HTTP here.
/// <para>Every <c>Apply*</c> returns whether anything changed and raises
/// <see cref="Changed"/> once when it did, so an identical refetch costs
/// no render. <see cref="Changed"/> may fire on a background thread;
/// components marshal with <c>InvokeAsync</c>.</para>
/// </summary>
public sealed class WeatherForecastStore
{
    public WeatherAvailability Availability { get; private set; } = WeatherAvailability.Unknown;

    /// <summary>Display name of the default provider while
    /// <see cref="Availability"/> is <see cref="WeatherAvailability.Available"/>.</summary>
    public string? ProviderName { get; private set; }

    /// <summary>The latest forecast for the boat's position, kept through
    /// later failures (it stays a valid forecast while the link is down).</summary>
    public WeatherPointForecast? OwnForecast { get; private set; }

    /// <summary>Why the latest probe or own-position fetch failed; null
    /// once one succeeds.</summary>
    public WeatherFailure? LastFailure { get; private set; }

    /// <summary>The server's message for <see cref="LastFailure"/>.</summary>
    public string? LastFailureMessage { get; private set; }

    /// <summary>Warnings at the boat's position, as of
    /// <see cref="WarningsFetchedUtc"/>.</summary>
    public IReadOnlyList<WeatherWarning> Warnings { get; private set; } = [];

    /// <summary>When <see cref="Warnings"/> was last fetched; null before
    /// the first successful fetch.</summary>
    public DateTime? WarningsFetchedUtc { get; private set; }

    /// <summary>False once the provider said it has no warnings
    /// (open-meteo), true once it answered, null before either.</summary>
    public bool? WarningsSupported { get; private set; }

    /// <summary>Bumped on every change.</summary>
    public int Version { get; private set; }

    public event Action? Changed;

    /// <summary>Sets the probe outcome and clears the last failure.
    /// Anything but <see cref="WeatherAvailability.Available"/>, or another
    /// default provider (a different name), drops the forecast and the
    /// warnings: they came from a provider that is no longer the one
    /// answering. The same provider again keeps them.</summary>
    public bool ApplyAvailability(WeatherAvailability availability, string? providerName)
    {
        bool changed = false;
        bool replaced = availability == WeatherAvailability.Available
                        && Availability == WeatherAvailability.Available
                        && ProviderName != providerName;
        if (availability != WeatherAvailability.Available || replaced)
        {
            if (availability != WeatherAvailability.Available) providerName = null;
            changed = OwnForecast is not null || Warnings.Count > 0 || WarningsSupported is not null;
            OwnForecast = null;
            Warnings = [];
            WarningsFetchedUtc = null;
            WarningsSupported = null;
        }
        changed |= Availability != availability || ProviderName != providerName;
        Availability = availability;
        ProviderName = providerName;
        // The server answered the question, so whatever failed before is over.
        changed |= LastFailure is not null;
        ClearFailure();
        return Commit(changed);
    }

    /// <summary>Stores a fetched own-position forecast and clears the
    /// last failure.</summary>
    public bool ApplyForecast(WeatherPointForecast forecast)
    {
        bool changed = !Equals(OwnForecast, forecast) || LastFailure is not null;
        OwnForecast = forecast;
        ClearFailure();
        return Commit(changed);
    }

    /// <summary>Records a failed probe or fetch; the held forecast stays.</summary>
    public bool ApplyFailure(WeatherFailure failure, string? message)
    {
        bool changed = LastFailure != failure || LastFailureMessage != message;
        LastFailure = failure;
        LastFailureMessage = message;
        return Commit(changed);
    }

    /// <summary>Stores the warnings fetched at <paramref name="fetchedUtc"/>.
    /// Always a change while the fetch time moves on, which keeps the
    /// staleness gate of the WEATHER alarm current.</summary>
    public bool ApplyWarnings(IReadOnlyList<WeatherWarning> warnings, DateTime fetchedUtc)
    {
        bool changed = !Warnings.SequenceEqual(warnings)
                       || WarningsFetchedUtc != fetchedUtc
                       || WarningsSupported != true;
        Warnings = warnings;
        WarningsFetchedUtc = fetchedUtc;
        WarningsSupported = true;
        return Commit(changed);
    }

    /// <summary>Records that the provider has no warnings. Warnings
    /// already held stay until their windows end.</summary>
    public bool ApplyWarningsUnsupported()
    {
        bool changed = WarningsSupported != false;
        WarningsSupported = false;
        return Commit(changed);
    }

    private void ClearFailure()
    {
        LastFailure = null;
        LastFailureMessage = null;
    }

    private bool Commit(bool changed)
    {
        if (!changed) return false;
        Version++;
        Changed?.Invoke();
        return true;
    }
}
