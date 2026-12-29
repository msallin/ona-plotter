using System.Globalization;
using System.Text.Json;
using System.Xml;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>HTTP client for the SignalK v2 History API
/// (<c>/signalk/v2/api/history/values</c>). Implemented by
/// signalk-parquet / signalk-to-influxdb2 (either is required for
/// the History + Stats pages to show anything). The
/// <see cref="TrackFetchPathSet"/> says which columns come, so that
/// the Map's reload doesn't pull ones it discards.</summary>
public sealed class TrackApi : ITrackApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly TimeProvider _time;
    private readonly ILogger<TrackApi> _logger;

    // A path alone gives the server's default, the mean over a step of the
    // resolution (its first fix for the position); with one of these after it
    // the lowest or highest reading in that step.
    private const string Min = ":min", Max = ":max";

    /// <summary>What the History page shows of a trip. The position is in
    /// every set: a row without one is skipped, as there is no point with no
    /// fix.</summary>
    private static readonly string[] RichPaths =
    [
        SkPaths.Navigation.Position,
        SkPaths.Navigation.SpeedOverGround,
        SkPaths.Navigation.SpeedOverGround + Min,
        SkPaths.Navigation.SpeedOverGround + Max,
        SkPaths.Navigation.CourseOverGroundTrue,
        SkPaths.Navigation.HeadingTrue,
        SkPaths.Environment.Wind.SpeedTrue,
        SkPaths.Environment.Wind.SpeedTrue + Max,
        SkPaths.Environment.Wind.SpeedApparent,
        SkPaths.Environment.Wind.SpeedApparent + Max,
        SkPaths.Environment.Wind.DirectionTrue,
        SkPaths.Environment.Depth.BelowTransducer,
        SkPaths.Environment.Depth.BelowTransducer + Min,
        SkPaths.Environment.Depth.BelowTransducer + Max,
    ];

    /// <summary>What <see cref="StatsAggregator"/> reads.</summary>
    private static readonly string[] StatsPaths =
    [
        SkPaths.Navigation.Position,
        SkPaths.Navigation.SpeedOverGround,
        SkPaths.Navigation.SpeedOverGround + Max,
        SkPaths.Environment.Wind.SpeedTrue,
        SkPaths.Environment.Wind.SpeedTrue + Max,
        SkPaths.Environment.Wind.SpeedApparent,
        SkPaths.Environment.Wind.SpeedApparent + Max,
    ];

    /// <summary>Slim path set for the Map's server-track overlay:
    /// position + SOG only. The chart colours by speed bucket
    /// and ignores every other field, so the wider <see cref="RichPaths"/>
    /// shape would be pure waste on every map reload - extra columns
    /// the server materialises and JSON-serialises, and this side
    /// parses + discards. The parser handles a subset response cleanly
    /// (missing columns map to null TrackPoint fields), so this is a
    /// strict request-side trim.</summary>
    private static readonly string[] MapTrackPaths =
    [
        SkPaths.Navigation.Position,
        SkPaths.Navigation.SpeedOverGround,
    ];

    /// <summary>Wind-seed path set: drives the WindRose page's history
    /// chart + AWS chips by pre-warming the NavigationAverages rolling
    /// buffers from server history. Position is included because the
    /// parser still requires it; the four wind columns are what the
    /// caller actually consumes.</summary>
    private static readonly string[] WindSeedPaths =
    [
        SkPaths.Navigation.Position,
        SkPaths.Environment.Wind.AngleApparent,
        SkPaths.Environment.Wind.SpeedApparent,
        SkPaths.Environment.Wind.DirectionTrue,
        SkPaths.Environment.Wind.SpeedTrue,
    ];

    private static string[] PathsFor(TrackFetchPathSet pathSet) => pathSet switch
    {
        TrackFetchPathSet.MapTrack => MapTrackPaths,
        TrackFetchPathSet.WindSeed => WindSeedPaths,
        TrackFetchPathSet.Stats => StatsPaths,
        _ => RichPaths,
    };

    public TrackApi(HttpClient http, ISignalKBaseUrl baseUrl, TimeProvider time, ILogger<TrackApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Single round-trip per call: the production history providers
    /// (signalk-parquet, signalk-to-influxdb2) return as much data as
    /// the requested window + resolution implies, so client-side
    /// chunking would only add latency. The page-level
    /// CancellationToken (helm-tap-Cancel + 30 s timeout) guards
    /// against a slow / wedged server.
    /// </remarks>
    public Task<ApiResult<TrackPoint[]>> GetServerTrackPointsAsync(
        DateTimeOffset? from,
        DateTimeOffset? to,
        TimeSpan? window,
        TimeSpan resolution,
        TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
        CancellationToken ct = default)
    {
        string pathsParam = string.Join(',', PathsFor(pathSet));

        string url = _baseUrl.Combine(SignalKUrls.HistoryValuesPath)
            + $"?paths={Uri.EscapeDataString(pathsParam)}"
            // Plain seconds: unlike the duration, no ISO 8601 is understood here.
            + $"&resolution={(long)resolution.TotalSeconds}";

        if (from is DateTimeOffset fromUtc)
        {
            // Absolute window. Default the upper bound to "now" if the
            // caller passed only `from` - common for "everything since
            // yesterday at 8am".
            var toUtc = to ?? _time.GetUtcNow();
            url += $"&from={Uri.EscapeDataString(fromUtc.UtcDateTime.ToString("o", CultureInfo.InvariantCulture))}"
                + $"&to={Uri.EscapeDataString(toUtc.UtcDateTime.ToString("o", CultureInfo.InvariantCulture))}";
        }
        else
        {
            url += $"&duration={XmlConvert.ToString(window ?? TimeSpan.FromDays(1))}";
        }

        return ResourceHttp.GetJsonAsync(_http, url, _logger, ParsePoints, ct);
    }

    /// <summary>What a column of the answer holds: a value of
    /// <see cref="TrackPoint"/>. The names index the values of a row.</summary>
    private enum Field
    {
        Unused,
        Position,
        SpeedOverGround, SpeedOverGroundMin, SpeedOverGroundMax,
        CourseOverGround,
        Heading,
        WindAngleApparent,
        WindSpeedApparent, WindSpeedApparentMax,
        WindSpeedTrue, WindSpeedTrueMax,
        WindDirectionTrue,
        Depth, DepthMin, DepthMax,
        Count,
    }

    /// <summary>The field of a column. An extreme never stands in for the
    /// mean, nor the mean for an extreme: the helm would read a depth the
    /// boat was not in.</summary>
    private static Field FieldOf(string? path, string? method) => (path, method) switch
    {
        (SkPaths.Navigation.Position, _) => Field.Position,
        (SkPaths.Navigation.SpeedOverGround, "min") => Field.SpeedOverGroundMin,
        (SkPaths.Navigation.SpeedOverGround, "max") => Field.SpeedOverGroundMax,
        (SkPaths.Environment.Wind.SpeedApparent, "max") => Field.WindSpeedApparentMax,
        (SkPaths.Environment.Wind.SpeedTrue, "max") => Field.WindSpeedTrueMax,
        (SkPaths.Environment.Depth.BelowTransducer, "min") => Field.DepthMin,
        (SkPaths.Environment.Depth.BelowTransducer, "max") => Field.DepthMax,
        (_, "min" or "max") => Field.Unused,
        (SkPaths.Navigation.SpeedOverGround, _) => Field.SpeedOverGround,
        (SkPaths.Navigation.CourseOverGroundTrue, _) => Field.CourseOverGround,
        (SkPaths.Navigation.HeadingTrue, _) => Field.Heading,
        (SkPaths.Environment.Wind.AngleApparent, _) => Field.WindAngleApparent,
        (SkPaths.Environment.Wind.SpeedApparent, _) => Field.WindSpeedApparent,
        (SkPaths.Environment.Wind.SpeedTrue, _) => Field.WindSpeedTrue,
        (SkPaths.Environment.Wind.DirectionTrue, _) => Field.WindDirectionTrue,
        (SkPaths.Environment.Depth.BelowTransducer, _) => Field.Depth,
        _ => Field.Unused,
    };

    private static bool IsExtreme(Field field) => field is Field.SpeedOverGroundMin or Field.SpeedOverGroundMax
        or Field.WindSpeedApparentMax or Field.WindSpeedTrueMax or Field.DepthMin or Field.DepthMax;

    /// <summary>The points of an answer. <c>values</c> tells what each column
    /// holds: the server may reorder them and leave out what it doesn't have.
    /// Empty without rows that have a position.</summary>
    /// <exception cref="JsonException">It is no answer to what was asked.</exception>
    private static TrackPoint[] ParsePoints(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new JsonException("no history values");
        if (data.GetArrayLength() == 0) return [];

        Field[] columns = [.. values.EnumerateArray().Select(v => FieldOf(Text(v, "path"), Text(v, "method")))];
        if (!columns.Contains(Field.Position)) throw new JsonException("history values without positions");
        bool hasExtremes = columns.Any(IsExtreme);

        // An archive has tens of thousands of rows: each is walked once.
        var points = new TrackPoint[data.GetArrayLength()];
        var cells = new double?[(int)Field.Count];
        int count = 0;
        foreach (var row in data.EnumerateArray())
        {
            if (ReadRow(row, columns, cells, hasExtremes) is { } point) points[count++] = point;
        }
        if (count < points.Length) Array.Resize(ref points, count);
        return points;
    }

    private static string? Text(JsonElement column, string name) =>
        column.ValueKind == JsonValueKind.Object && column.TryGetProperty(name, out var text)
            && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    /// <summary>One row, the time and then a cell for each column; null
    /// without a time or a fix.</summary>
    /// <param name="row">The row.</param>
    /// <param name="columns">What the cells after the time hold.</param>
    /// <param name="cells">Room for the numbers, by field.</param>
    /// <param name="hasExtremes">Whether any column is an extreme.</param>
    private static TrackPoint? ReadRow(JsonElement row, Field[] columns, double?[] cells, bool hasExtremes)
    {
        if (row.ValueKind != JsonValueKind.Array) return null;
        var rest = row.EnumerateArray();
        if (!rest.MoveNext() || !TryReadTime(rest.Current, out var time)) return null;

        Array.Clear(cells);
        double lat = 0, lon = 0;
        bool hasFix = false;
        foreach (var field in columns)
        {
            if (!rest.MoveNext()) break;
            if (field == Field.Position)
            {
                if (!TryParsePosition(rest.Current, out lat, out lon)) return null;
                hasFix = true;
            }
            else if (rest.Current.ValueKind == JsonValueKind.Number) cells[(int)field] = rest.Current.GetDouble();
        }
        if (!hasFix) return null;

        double? Cell(Field field) => cells[(int)field];
        return new TrackPoint(
            Timestamp: time,
            Latitude: lat,
            Longitude: lon,
            SpeedOverGround: Cell(Field.SpeedOverGround),
            CourseOverGround: Cell(Field.CourseOverGround),
            Heading: Cell(Field.Heading),
            WindAngleApparent: Cell(Field.WindAngleApparent),
            WindSpeedApparent: Cell(Field.WindSpeedApparent),
            WindSpeedTrue: Cell(Field.WindSpeedTrue),
            Depth: Cell(Field.Depth),
            WindDirectionTrue: Cell(Field.WindDirectionTrue),
            Extremes: !hasExtremes ? null : new TrackExtremes(
                SpeedOverGroundMin: Cell(Field.SpeedOverGroundMin),
                SpeedOverGroundMax: Cell(Field.SpeedOverGroundMax),
                WindSpeedApparentMax: Cell(Field.WindSpeedApparentMax),
                WindSpeedTrueMax: Cell(Field.WindSpeedTrueMax),
                DepthMin: Cell(Field.DepthMin),
                DepthMax: Cell(Field.DepthMax)));
    }

    /// <summary>A row's time in UTC; one without a zone is UTC.</summary>
    private static bool TryReadTime(JsonElement cell, out DateTime utc)
    {
        utc = default;
        if (cell.ValueKind != JsonValueKind.String) return false;
        // Without a string per row. It reads strict ISO 8601 only.
        if (cell.TryGetDateTime(out var time))
        {
            utc = time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime();
            return true;
        }
        return DateTime.TryParse(cell.GetString(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc);
    }

    /// <summary>Parse a <c>navigation.position</c> value cell. Both
    /// the array form (<c>[lon, lat]</c>, signalk-parquet default) and
    /// the object form (<c>{"latitude": 59.9, "longitude": 10.7}</c>,
    /// some influx setups) are tolerated - the History page shouldn't have to know
    /// which provider is configured. False for one that is not on the
    /// chart.</summary>
    private static bool TryParsePosition(JsonElement value, out double lat, out double lon)
    {
        lat = 0; lon = 0;
        if (value.ValueKind == JsonValueKind.Array
            && value.GetArrayLength() >= 2
            && value[0].ValueKind == JsonValueKind.Number
            && value[1].ValueKind == JsonValueKind.Number)
        {
            lon = value[0].GetDouble();
            lat = value[1].GetDouble();
        }
        else if (!value.TryGetLatLon(out lat, out lon)) return false;
        return ChartPosition.IsValid(lat, lon);
    }
}
