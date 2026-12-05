using System.Text.Json;
using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Keeps <see cref="NavigationData.TideForecast"/> filled from the Signal K
/// <c>tides</c> resource, which signalk-tides and signalk-tides-api both
/// serve with about 7 days of highs and lows. The delta paths only carry
/// the next high and low; the ANCHOR TIDE alarm needs every low of a night
/// at anchor.
/// <para>Started on every connect by <see cref="SignalkConnectSeeding"/>.
/// Fetches once a tide plugin publishes <c>environment.tide.heightNow</c>,
/// again every <see cref="RefetchInterval"/> and as soon as
/// <c>environment.tide.stationName</c> changes. A server without the
/// resource answers 404, which drops any forecast held; consumers then
/// fall back to the next low on the delta paths.</para>
/// </summary>
public sealed class SignalkTideForecastSeeder
{
    /// <summary>The forecast is a harmonic prediction that changes only
    /// with the station, so a half-hourly refresh is plenty.</summary>
    internal static readonly TimeSpan RefetchInterval = TimeSpan.FromMinutes(30);

    /// <summary>How often the loop looks for a station change or a due
    /// refresh. Bounds how late the first fetch lands after the tide
    /// plugin's first delta.</summary>
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly NavigationData _data;
    private readonly ILogger<SignalkTideForecastSeeder> _logger;
    private readonly Action _onDataChanged;

    public SignalkTideForecastSeeder(
        HttpClient http,
        ISignalKBaseUrl baseUrl,
        NavigationData data,
        ILogger<SignalkTideForecastSeeder> logger,
        Action onDataChanged)
    {
        _http = http;
        _baseUrl = baseUrl;
        _data = data;
        _logger = logger;
        _onDataChanged = onDataChanged;
    }

    /// <summary>Refresh loop for one connection; ends with
    /// <paramref name="ct"/>.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        bool fetched = false;
        string? fetchedForStation = null;
        TimeSpan sinceFetch = TimeSpan.Zero;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (ShouldFetch(_data.TideHeightNow is not null, fetched, fetchedForStation,
                        _data.TideStationName, sinceFetch))
                {
                    fetched = true;
                    fetchedForStation = _data.TideStationName;
                    sinceFetch = TimeSpan.Zero;
                    await SeedAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                // Reconnect or dispose; a new loop starts on the next connect.
                return;
            }
            catch (Exception ex)
            {
                // A bug in one refresh must not end them for the session.
                _logger.LogWarning(ex, "Tide forecast refresh failed; will retry on next interval");
            }

            try
            {
                await Task.Delay(CheckInterval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            sinceFetch += CheckInterval;
        }
    }

    /// <summary>Whether the loop fetches now: only while a tide plugin
    /// publishes (no requests on servers without one), then on the first
    /// pass, when the station changed since the last fetch, or when
    /// <see cref="RefetchInterval"/> has passed. A failed fetch counts as
    /// a fetch, so a 404 is retried half-hourly, not every minute.</summary>
    internal static bool ShouldFetch(bool tidePublishing, bool fetched, string? fetchedForStation,
        string? currentStation, TimeSpan sinceFetch)
    {
        if (!tidePublishing) return false;
        if (!fetched) return true;
        if (!string.Equals(fetchedForStation, currentStation, StringComparison.Ordinal)) return true;
        return sinceFetch >= RefetchInterval;
    }

    /// <summary>
    /// GETs the resource and stores it. A 404 (no provider, or signalk-tides
    /// with no station in range) drops the held forecast; any other
    /// failure keeps it, since its extremes stay valid predictions and
    /// <see cref="TidePrediction"/> checks them against the live next low
    /// before use.
    /// </summary>
    public async Task SeedAsync(CancellationToken ct)
    {
        var url = _baseUrl.Combine(SignalKUrls.TidesPath);
        var result = await ResourceHttp.GetJsonAsync(_http, url, _logger, static root => Parse(root), ct);
        // The connection ended while the request was out: a newer
        // connection's loop owns the forecast now, and this answer (a
        // 404 from the old server, say) must not overwrite it.
        if (ct.IsCancellationRequested) return;
        if (!result.Success)
        {
            _logger.LogDebug("Tides resource {Url} failed: {Status} {Error}",
                url, result.StatusCode, result.Error);
            // Only "no such resource" means there is no forecast; a 5xx or
            // an auth error says nothing about it, and the held one is
            // still checked against the live next low before use.
            if (result.StatusCode != 404) return;
            if (_data.ApplyTideForecast(null)) _onDataChanged.Invoke();
            return;
        }
        if (_data.ApplyTideForecast(result.Value)) _onDataChanged.Invoke();
    }

    /// <summary>
    /// Parses the resource body; null when it holds no usable extremes.
    /// Entries without a parseable time or a finite level are skipped.
    /// <code>
    /// {"datum": "MLLW", "units": "meters",
    ///  "station": {"id": "noaa/9414290", "name": "San Francisco", ...},
    ///  "extremes": [
    ///    {"time": "2025-03-29T00:45:00.000Z", "level": 0.025, "high": false, "low": true, "label": "Low"},
    ///    {"time": "2025-03-29T07:20:00.000Z", "level": 1.928, "high": true, "low": false, "label": "High"}]}
    /// -> TideForecast("MLLW", "San Francisco",
    ///      [Low 0.025 m at 00:45Z, High 1.928 m at 07:20Z])
    /// </code>
    /// </summary>
    internal static TideForecast? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("extremes", out var extremesEl)
            || extremesEl.ValueKind != JsonValueKind.Array)
            return null;

        var extremes = new List<TideExtreme>();
        foreach (var e in extremesEl.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            if (!e.TryGetProperty("time", out var timeEl) || timeEl.ValueKind != JsonValueKind.String
                || !SignalkTimestamp.TryParseUtc(timeEl.GetString(), out var time))
                continue;
            if (!e.TryGetProperty("level", out var levelEl) || levelEl.ValueKind != JsonValueKind.Number
                || !levelEl.TryGetDouble(out var level) || !double.IsFinite(level))
                continue;
            extremes.Add(new TideExtreme(time, level, IsLow(e)));
        }
        if (extremes.Count == 0) return null;
        extremes.Sort(static (a, b) => a.TimeUtc.CompareTo(b.TimeUtc));

        string? datum = root.TryGetProperty("datum", out var datumEl) && datumEl.ValueKind == JsonValueKind.String
            ? datumEl.GetString()
            : null;
        string? station = root.TryGetProperty("station", out var stationEl)
                          && stationEl.ValueKind == JsonValueKind.Object
                          && stationEl.TryGetProperty("name", out var nameEl)
                          && nameEl.ValueKind == JsonValueKind.String
            ? nameEl.GetString()
            : null;
        return new TideForecast(datum, station, extremes);
    }

    // "low": true is the documented flag; "label": "Low" covers a
    // provider that sets only the label.
    private static bool IsLow(JsonElement e)
    {
        if (e.TryGetProperty("low", out var lowEl)
            && lowEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return lowEl.GetBoolean();
        return e.TryGetProperty("label", out var labelEl)
               && labelEl.ValueKind == JsonValueKind.String
               && string.Equals(labelEl.GetString(), "Low", StringComparison.OrdinalIgnoreCase);
    }
}
