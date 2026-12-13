using OnaPlotter.Models;

namespace OnaPlotter.Services.Weather;

/// <summary>
/// What the app knows about the server's weather: whether a provider is
/// there, the own-position forecast and the last failure. Written only
/// by <see cref="WeatherPoller"/>; read by the HUD card, the Dashboard
/// and the Paths page. No HTTP here.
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

    /// <summary>Bumped on every change.</summary>
    public int Version { get; private set; }

    public event Action? Changed;

    /// <summary>Sets the probe outcome and clears the last failure.
    /// Anything but <see cref="WeatherAvailability.Available"/> drops the
    /// forecast: it came from a provider that is no longer there.</summary>
    public bool ApplyAvailability(WeatherAvailability availability, string? providerName)
    {
        bool changed = false;
        if (availability != WeatherAvailability.Available)
        {
            providerName = null;
            changed = OwnForecast is not null;
            OwnForecast = null;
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
