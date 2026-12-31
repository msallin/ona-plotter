using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the parsing contract for the SignalK History API v2
/// (<c>/signalk/v2/api/history/values</c>). TrackApi is the thin
/// shim the History page uses; it only knows about the History API.
/// No v1 /self/track or v2 /resources/tracks fallbacks: those return
/// fixed-cadence data, and every openplotter / modern signalk-server
/// install exposes the history surface via signalk-parquet.
/// </summary>
public class TrackApiTests
{
    /// <summary>Helper: the history endpoint returns the given body,
    /// everything else 404s. Reflects the reality that TrackApi
    /// ONLY talks to /history/values.</summary>
    private static TrackApi HistoryApi(string historyBody,
        Action<HttpRequestMessage>? onRequest = null)
    {
        var http = ApiTestHelpers.MockClient(req =>
        {
            onRequest?.Invoke(req);
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path.Contains("/history/values", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(historyBody, System.Text.Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        return new TrackApi(http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<TrackApi>.Instance);
    }

    private static Task<ApiResult<TrackPoint[]>> LastHourAsync(TrackApi api) =>
        api.GetServerTrackPointsAsync(from: null, to: null, window: TimeSpan.FromHours(1), resolution: HalfMinute);

    private static readonly TimeSpan HalfMinute = TimeSpan.FromSeconds(30);

    [Test]
    public async Task History_Object_Value_Shape_Parses()
    {
        // Some influx-backed history plugins emit {latitude,
        // longitude} instead of the bare array. Both shapes must
        // parse so the History page doesn't care which plugin the
        // server has configured.
        string body = """
        {
            "values": [{"path":"navigation.position","method":"first"}],
            "data": [
                ["2026-04-23T14:00:00Z", {"latitude": 47.40, "longitude": 8.50}],
                ["2026-04-23T14:00:30Z", {"latitude": 47.41, "longitude": 8.51}]
            ]
        }
        """;
        var pts = (await LastHourAsync(HistoryApi(body))).Value;

        await Assert.That(pts).IsNotNull();
        await Assert.That(pts!.Length).IsEqualTo(2);
        await Assert.That(pts[0].Latitude).IsEqualTo(47.40);
        await Assert.That(pts[0].Longitude).IsEqualTo(8.50);
    }

    // -----------------------------------------------------------------
    // GetServerTrackPointsAsync: rich multi-path fetch with timestamps.
    // Powers the History-page segmenter and the future stats page.
    // -----------------------------------------------------------------

    private const string OnePoint =
        """{"values":[{"path":"navigation.position","method":"first"}],"data":[["2026-04-23T14:00:00Z",[-76,24]]]}""";

    /// <summary>The whole lists: a column too few is a figure that is never
    /// there, one too many is read by the server and parsed for nothing.</summary>
    [Test]
    [Arguments(TrackFetchPathSet.Rich, new[]
    {
        "navigation.position",
        "navigation.speedOverGround", "navigation.speedOverGround:min", "navigation.speedOverGround:max",
        "navigation.courseOverGroundTrue", "navigation.headingTrue",
        "environment.wind.speedTrue", "environment.wind.speedTrue:max",
        "environment.wind.speedApparent", "environment.wind.speedApparent:max", "environment.wind.directionTrue",
        "environment.depth.belowTransducer", "environment.depth.belowTransducer:min", "environment.depth.belowTransducer:max",
    })]
    [Arguments(TrackFetchPathSet.Stats, new[]
    {
        "navigation.position",
        "navigation.speedOverGround", "navigation.speedOverGround:max",
        "environment.wind.speedTrue", "environment.wind.speedTrue:max",
        "environment.wind.speedApparent", "environment.wind.speedApparent:max",
    })]
    [Arguments(TrackFetchPathSet.MapTrack, new[] { "navigation.position", "navigation.speedOverGround" })]
    [Arguments(TrackFetchPathSet.WindSeed, new[]
    {
        "navigation.position",
        "environment.wind.angleApparent", "environment.wind.speedApparent",
        "environment.wind.directionTrue", "environment.wind.speedTrue",
    })]
    public async Task A_Request_Asks_For_The_Columns_Of_Its_Path_Set(TrackFetchPathSet pathSet, string[] expected)
    {
        string? paths = null;
        var api = HistoryApi(OnePoint, req => paths = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query)["paths"]);

        await api.GetServerTrackPointsAsync(from: null, to: null, window: TimeSpan.FromHours(1), resolution: HalfMinute, pathSet: pathSet);

        await Assert.That(paths!.Split(',')).IsEquivalentTo(expected);
    }

    [Test]
    [Arguments("""{"path":"environment.depth.belowTransducer","method":"average"},{"path":"environment.depth.belowTransducer","method":"min"}""", "9.2, 1.5")]
    [Arguments("""{"path":"environment.depth.belowTransducer","method":"min"},{"path":"environment.depth.belowTransducer","method":"average"}""", "1.5, 9.2")]
    [Arguments("""{"path":"environment.depth.belowTransducer"},{"path":"environment.depth.belowTransducer","method":"min"}""", "9.2, 1.5")]
    public async Task A_Mean_And_A_Minimum_Of_One_Path_Are_Told_Apart_By_Their_Method(string columns, string cells)
    {
        string body = $$"""
        {"values": [{"path":"navigation.position","method":"first"}, {{columns}}],
         "data": [["2026-04-23T14:00:00Z", [-76.82, 24.60], {{cells}}]]}
        """;

        var point = (await LastHourAsync(HistoryApi(body))).Value!.Single();

        await Assert.That(point.Depth).IsEqualTo(9.2);
        await Assert.That(point.Extremes).IsEqualTo(new TrackExtremes(DepthMin: 1.5));
    }

    [Test]
    public async Task Each_Extreme_Reaches_Its_Own_Field_And_No_Mean()
    {
        string body = """
        {
            "values": [
                {"path":"navigation.position","method":"first"},
                {"path":"navigation.speedOverGround","method":"min"},
                {"path":"navigation.speedOverGround","method":"max"},
                {"path":"environment.wind.speedApparent","method":"max"},
                {"path":"environment.wind.speedTrue","method":"max"},
                {"path":"environment.depth.belowTransducer","method":"min"},
                {"path":"environment.depth.belowTransducer","method":"max"},
                {"path":"navigation.headingTrue","method":"max"}
            ],
            "data": [
                ["2026-04-23T14:00:00Z", [-76.82, 24.60], 1, 2, 3, 4, 5, 6, 7],
                ["2026-04-23T14:05:00Z", [-76.82, 24.60], 1, null, 3, 4, null, 6, 7]
            ]
        }
        """;

        var points = (await LastHourAsync(HistoryApi(body))).Value;

        await Assert.That(points!.Select(p => p.Extremes!)).IsEquivalentTo(
            [new TrackExtremes(1, 2, 3, 4, 5, 6), new TrackExtremes(1, null, 3, 4, null, 6)]);
        await Assert.That(points![0] with { Extremes = null }).IsEqualTo(
            new TrackPoint(new DateTime(2026, 4, 23, 14, 0, 0, DateTimeKind.Utc), 24.60, -76.82, null, null, null, null, null, null));
    }

    [Test]
    public async Task An_Average_Missing_In_A_Row_Is_Not_Filled_From_The_Extreme()
    {
        string body = """
        {
            "values": [
                {"path":"navigation.position","method":"first"},
                {"path":"environment.depth.belowTransducer","method":"average"},
                {"path":"environment.depth.belowTransducer","method":"min"}
            ],
            "data": [["2026-04-23T14:00:00Z", [-76.82, 24.60], null, 1.5]]
        }
        """;

        var point = (await LastHourAsync(HistoryApi(body))).Value!.Single();

        await Assert.That(point.Depth).IsNull();
        await Assert.That(point.Extremes!.DepthMin).IsEqualTo(1.5);
    }

    /// <summary>From the request to the trip: the server answers the paths
    /// it is asked for, and no others.</summary>
    [Test]
    public async Task A_Trip_Has_The_Wind_The_History_Page_Shows()
    {
        var stored = new Dictionary<string, string>
        {
            ["navigation.position"] = "[8.5, 47.4]",
            ["navigation.speedOverGround"] = "3",
            ["environment.wind.speedApparent"] = "7",
            ["environment.wind.speedApparent:max"] = "11",
            ["environment.wind.directionTrue"] = "1.5",
        };
        var api = new TrackApi(ApiTestHelpers.JsonClient(req =>
        {
            var asked = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query)["paths"]!.Split(',');
            var columns = asked.Select(p => p.Split(':')).Select(p => $$"""{"path":"{{p[0]}}","method":"{{p.ElementAtOrDefault(1) ?? "average"}}"}""");
            string cells = string.Join(",", asked.Select(p => stored.GetValueOrDefault(p, "null")));
            return $$"""
            {"values":[{{string.Join(",", columns)}}],
             "data":[["2026-04-23T14:00:00Z",{{cells}}],["2026-04-23T14:05:00Z",{{cells}}]]}
            """;
        }), ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<TrackApi>.Instance);

        var trip = TrackSegmenter.Segment((await LastHourAsync(api)).Value!, TimeSpan.FromMinutes(5)).Single();

        await Assert.That((trip.WindSpeedApparentAvgMs, trip.WindSpeedApparentMaxMs)).IsEqualTo((7, 11));
        await Assert.That(trip.WindDirectionTrueAvgRad!.Value).IsEqualTo(1.5).Within(1e-9);
    }

    [Test]
    [Arguments("2026-04-23T14:00:00", 14)] // no zone: UTC
    [Arguments("2026-04-23T14:00:00.000Z", 14)]
    [Arguments("2026-04-23T16:00:00+02:00", 14)]
    [Arguments("2026-04-23 14:00:00Z", 14)] // not strict ISO 8601
    public async Task A_Time_Is_Read_As_Utc(string time, int hour)
    {
        string body = $$"""
        {"values":[{"path":"navigation.position","method":"first"}], "data":[["{{time}}",[-76,24]]]}
        """;

        var point = (await LastHourAsync(HistoryApi(body))).Value!.Single();

        await Assert.That(point.Timestamp).IsEqualTo(new DateTime(2026, 4, 23, hour, 0, 0, DateTimeKind.Utc));
        await Assert.That(point.Timestamp.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    /// <summary>A short row keeps what it has; one without a usable time or
    /// without a fix is left out.</summary>
    [Test]
    public async Task Rows_That_Do_Not_Match_The_Header_Take_No_Others_With_Them()
    {
        string body = """
        {
            "values": [
                null,
                {"path":"navigation.speedOverGround"},
                {"path":"navigation.position","method":"first"},
                {"path":5},
                {"path":"environment.depth.belowTransducer"}
            ],
            "data": [
                5, [], [null, 0, 2.5, [-76, 24]], ["soon", 0, 2.5, [-76, 24]], ["2026-04-23T14:00:00Z", 0, 2.5],
                ["2026-04-23T14:01:00Z", 0, "fast", [-76, 24]],
                ["2026-04-23T14:02:00Z", 0, 2.5, [-76, 24], 0, 10, 99]
            ]
        }
        """;

        var points = (await LastHourAsync(HistoryApi(body))).Value;

        await Assert.That(points!.Select(p => (p.Timestamp.Minute, p.SpeedOverGround, p.Depth))).IsEquivalentTo(
            [(1, (double?)null, (double?)null), (2, 2.5, 10)]);
    }

    [Test]
    public async Task MapTrack_PathSet_Parser_Populates_Position_And_Sog_Only()
    {
        // Round-trip pin: when MapTrack mode is paired with a
        // matching server response (position + SOG columns), the
        // resulting TrackPoint carries lat/lon/sog AND the rich-only
        // fields stay null. Backstops the assumption that the parser
        // remains tolerant of a subset response shape.
        string body = """
        {
            "values": [
                {"path":"navigation.position","method":"first"},
                {"path":"navigation.speedOverGround","method":"average"}
            ],
            "data": [
                ["2026-04-23T14:00:00Z", [-76.82, 24.60], 3.0]
            ]
        }
        """;
        var pts = (await HistoryApi(body)
            .GetServerTrackPointsAsync(
                from: null, to: null, window: TimeSpan.FromHours(1), resolution: HalfMinute,
                pathSet: TrackFetchPathSet.MapTrack)).Value;

        await Assert.That(pts).IsNotNull();
        await Assert.That(pts!.Length).IsEqualTo(1);
        var p = pts[0];
        await Assert.That(p.Latitude).IsEqualTo(24.60);
        await Assert.That(p.Longitude).IsEqualTo(-76.82);
        await Assert.That(p.SpeedOverGround).IsEqualTo(3.0);
        await Assert.That(p.CourseOverGround).IsNull();
        await Assert.That(p.Heading).IsNull();
        await Assert.That(p.WindSpeedTrue).IsNull();
        await Assert.That(p.Depth).IsNull();
        // No extreme was asked for.
        await Assert.That(p.Extremes).IsNull();
    }

    [Test]
    public async Task RichFetch_ParsesAllSupportedColumns()
    {
        // Every path the rich query asks for present in `values`,
        // every cell populated. The TrackPoint should carry SOG, COG,
        // heading, TWS, depth - all from the per-row column
        // indices the server reported via the `values` array.
        string body = """
        {
            "context": "vessels.urn:mrn:imo:mmsi:123",
            "values": [
                {"path":"navigation.position","method":"first"},
                {"path":"navigation.speedOverGround","method":"average"},
                {"path":"navigation.courseOverGroundTrue","method":"average"},
                {"path":"navigation.headingTrue","method":"average"},
                {"path":"environment.wind.speedTrue","method":"average"},
                {"path":"environment.depth.belowTransducer","method":"average"}
            ],
            "data": [
                ["2026-04-23T14:00:00Z", [-76.82, 24.60], 2.5, 1.5708, 1.5707, 5.0, 12.4],
                ["2026-04-23T14:00:30Z", [-76.83, 24.61], 3.1, 1.5710, 1.5709, 6.0, 11.9]
            ]
        }
        """;
        var pts = (await LastHourAsync(HistoryApi(body))).Value;

        await Assert.That(pts).IsNotNull();
        await Assert.That(pts!.Length).IsEqualTo(2);
        var p = pts[0];
        await Assert.That(p.Latitude).IsEqualTo(24.60);
        await Assert.That(p.Longitude).IsEqualTo(-76.82);
        await Assert.That(p.SpeedOverGround).IsEqualTo(2.5);
        await Assert.That(p.CourseOverGround).IsEqualTo(1.5708);
        await Assert.That(p.Heading).IsEqualTo(1.5707);
        await Assert.That(p.WindSpeedTrue).IsEqualTo(5.0);
        await Assert.That(p.Depth).IsEqualTo(12.4);
        await Assert.That(p.Timestamp.ToString("o")).Contains("2026-04-23T14:00:00");
    }

    [Test]
    public async Task RichFetch_ServerOmitsUnsupportedPaths_LeavesFieldsNull()
    {
        // Server's history provider doesn't have wind paths configured.
        // The `values` array reflects what's actually being returned;
        // the parser must not assume positional alignment with what we
        // ASKED for. Only position + sog come back; the TrackPoint's
        // wind fields stay null.
        string body = """
        {
            "values": [
                {"path":"navigation.position","method":"first"},
                {"path":"navigation.speedOverGround","method":"average"}
            ],
            "data": [
                ["2026-04-23T14:00:00Z", [-76.82, 24.60], 2.5]
            ]
        }
        """;
        var pts = (await LastHourAsync(HistoryApi(body))).Value;

        await Assert.That(pts).IsNotNull();
        await Assert.That(pts!.Length).IsEqualTo(1);
        await Assert.That(pts[0].SpeedOverGround).IsEqualTo(2.5);
        await Assert.That(pts[0].WindSpeedTrue).IsNull();
        await Assert.That(pts[0].CourseOverGround).IsNull();
    }

    [Test]
    public async Task RichFetch_ServerReordersColumns_ParserUsesValuesArray()
    {
        // Server picks a different column order than the request.
        // Without the `values` lookup, positional indexing into `data`
        // would slot SOG into the COG slot. Pinned because the parser
        // explicitly walks `values` to learn the column-to-path mapping.
        string body = """
        {
            "values": [
                {"path":"environment.wind.speedTrue","method":"average"},
                {"path":"navigation.position","method":"first"},
                {"path":"navigation.speedOverGround","method":"average"}
            ],
            "data": [
                ["2026-04-23T14:00:00Z", 5.0, [-76.82, 24.60], 2.5]
            ]
        }
        """;
        var pts = (await LastHourAsync(HistoryApi(body))).Value;

        await Assert.That(pts).IsNotNull();
        await Assert.That(pts!.Length).IsEqualTo(1);
        // SOG must come from column 3 (per `values`), not column 1.
        await Assert.That(pts[0].SpeedOverGround).IsEqualTo(2.5);
        await Assert.That(pts[0].WindSpeedTrue).IsEqualTo(5.0);
        await Assert.That(pts[0].Latitude).IsEqualTo(24.60);
    }

    [Test]
    [Arguments("null")]
    [Arguments("[-76.83]")]
    [Arguments("[-76.82, 95.0]")]
    [Arguments("[1e999, 24.6]")]
    [Arguments("""{"latitude": -95.0, "longitude": -76.82}""")]
    public async Task RichFetch_SkipsRowWithoutAPositionOnTheChart(string position)
    {
        // Position null on a row = GPS outage at that aggregation tick.
        // Skip that row (no fix to plot) but keep neighbouring rows
        // that DO have a position.
        string body = $$"""
        {
            "values": [
                {"path":"navigation.position","method":"first"},
                {"path":"navigation.speedOverGround","method":"average"}
            ],
            "data": [
                ["2026-04-23T14:00:00Z", [-76.82, 24.60], 2.5],
                ["2026-04-23T14:00:30Z", {{position}}, 2.6],
                ["2026-04-23T14:01:00Z", [-76.83, 24.61], 2.7]
            ]
        }
        """;
        var pts = (await LastHourAsync(HistoryApi(body))).Value;

        await Assert.That(pts).IsNotNull();
        await Assert.That(pts!.Length).IsEqualTo(2);
    }

    [Test]
    public async Task RichFetch_BuildsAbsoluteWindowQuery_When_From_Provided()
    {
        // Helm picks an absolute date range -> the URL must carry
        // from + to in ISO 8601 + UTC, NOT a relative duration. Pin
        // both ends so a future refactor can't accidentally drop one.
        // Window deliberately stays well under the chunking cap
        // (500 × 30s = 4 h) so this test exercises the single-
        // request path; pagination is covered by its own tests.
        string? capturedQuery = null;
        string body = """{"values":[{"path":"navigation.position","method":"first"}],"data":[["2026-04-23T14:00:00Z",[-76,24]]]}""";
        var api = HistoryApi(body, req => { capturedQuery = req.RequestUri?.Query; });

        await api.GetServerTrackPointsAsync(
            from: new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
            to: new DateTimeOffset(2026, 4, 1, 1, 0, 0, TimeSpan.Zero),
            window: null, resolution: HalfMinute);

        await Assert.That(capturedQuery).IsNotNull();
        await Assert.That(capturedQuery!).Contains("from=");
        await Assert.That(capturedQuery).Contains("to=");
        // Relative duration must not be present when the absolute
        // form is used; mixing the two would produce an undefined
        // server response.
        await Assert.That(capturedQuery!.Contains("duration=")).IsFalse();
        // Timestamp shape: ISO 8601 with 'Z' suffix (UTC). URL-encoded
        // colons appear as %3A.
        await Assert.That(capturedQuery).Contains("2026-04-01T00%3A00%3A00");
    }

    /// <summary>The server reads the window as an ISO 8601 duration and the
    /// resolution as seconds.</summary>
    [Test]
    [Arguments("7", "0:05:00", "P7D", "300")]
    [Arguments("0:01:00", "0:00:01", "PT1M", "1")]
    [Arguments("36500", "4:00:00", "P36500D", "14400")]
    [Arguments(null, "0:00:30", "P1D", "30")]
    public async Task A_Window_That_Ends_Now_Is_Asked_For_By_Its_Length(string? window, string resolution, string duration, string seconds)
    {
        System.Collections.Specialized.NameValueCollection? asked = null;
        var api = HistoryApi(OnePoint, req => asked = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query));

        await api.GetServerTrackPointsAsync(from: null, to: null,
            window is null ? null : TimeSpan.Parse(window, System.Globalization.CultureInfo.InvariantCulture),
            TimeSpan.Parse(resolution, System.Globalization.CultureInfo.InvariantCulture));

        await Assert.That((asked!["duration"], asked["resolution"], asked["from"])).IsEqualTo((duration, seconds, null));
    }

    [Test]
    [Arguments(null)] // no connection
    [Arguments(HttpStatusCode.InternalServerError)]
    [Arguments(HttpStatusCode.NotImplemented)] // no history provider
    public async Task A_Failed_Request_Is_A_Failure_With_Its_Status(HttpStatusCode? status)
    {
        var http = ApiTestHelpers.MockClient(_ => status is { } refused
            ? new HttpResponseMessage(refused) { Content = new StringContent("""{"error":"no luck"}""") }
            : throw new HttpRequestException("no luck"));
        var api = new TrackApi(http, ApiTestHelpers.FixedBaseUrl(), TestClock.New(), NullLogger<TrackApi>.Instance);

        var answer = await LastHourAsync(api);

        await Assert.That(answer).IsEqualTo(ApiResult<TrackPoint[]>.Fail("no luck", (int?)status));
    }

    [Test]
    [Arguments("{ not json")]
    [Arguments("5")]
    [Arguments("""{"data":[]}""")]
    [Arguments("""{"values":[]}""")]
    [Arguments("""{"values":5,"data":[]}""")]
    [Arguments("""{"values":[],"data":5}""")]
    [Arguments("""{"values":[{"path":"navigation.speedOverGround"}],"data":[["2026-04-23T14:00:00Z",2.5]]}""")] // no positions
    public async Task A_Malformed_Answer_Is_A_Failure(string body)
    {
        var answer = await LastHourAsync(HistoryApi(body));

        await Assert.That(answer).IsEqualTo(ApiResult<TrackPoint[]>.Fail("malformed response"));
    }

    [Test]
    public async Task A_Request_That_Times_Out_Is_A_Failure()
    {
        var api = new TrackApi(ApiTestHelpers.TimeoutClient(), ApiTestHelpers.FixedBaseUrl(), TestClock.New(),
            NullLogger<TrackApi>.Instance);

        var answer = await LastHourAsync(api);

        await Assert.That(answer).IsEqualTo(ApiResult<TrackPoint[]>.Fail("request timed out"));
    }

    [Test]
    [Arguments("")]
    [Arguments("""["2026-04-23T14:00:00Z",null]""")]
    public async Task A_Window_Without_A_Fix_Is_A_Success_Without_Points(string rows)
    {
        var answer = await LastHourAsync(HistoryApi($$"""{"values":[{"path":"navigation.position","method":"first"}],"data":[{{rows}}]}"""));

        await Assert.That(answer.Success).IsTrue();
        await Assert.That(answer.Value!).IsEmpty();
    }

    // -----------------------------------------------------------------
    // Single-request contract: every (from, to, timespan, resolution)
    // shape lands on exactly one HTTP request. No chunking of
    // large windows: current providers honour the requested
    // resolution, so chunking only adds latency. Page-level
    // CancellationToken (Cancel
    // button + 30 s timeout) handles the slow-server case.
    // -----------------------------------------------------------------

    [Test]
    public async Task RichFetch_AnyWindow_StaysSingleRequest()
    {
        // Both the small-window (fits-anywhere) and the large-window
        // (7 d at 30 s) shapes must each land on exactly one HTTP
        // request; a regression that introduces chunking goes red here.
        int absoluteSmall = 0, relativeSmall = 0, absoluteLarge = 0, relativeLarge = 0;
        string body = """{"values":[{"path":"navigation.position","method":"first"}],"data":[["2026-04-23T14:00:00Z",[-76,24]]]}""";
        var api1 = HistoryApi(body, _ => absoluteSmall++);
        var api2 = HistoryApi(body, _ => relativeSmall++);
        var api3 = HistoryApi(body, _ => absoluteLarge++);
        var api4 = HistoryApi(body, _ => relativeLarge++);

        await api1.GetServerTrackPointsAsync(
            from: new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
            to: new DateTimeOffset(2026, 4, 1, 1, 0, 0, TimeSpan.Zero),
            window: null, resolution: HalfMinute);
        await LastHourAsync(api2);
        await api3.GetServerTrackPointsAsync(
            from: new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero),
            to: new DateTimeOffset(2026, 4, 8, 0, 0, 0, TimeSpan.Zero),
            window: null,
            resolution: HalfMinute);
        await api4.GetServerTrackPointsAsync(from: null, to: null, window: TimeSpan.FromDays(7), resolution: HalfMinute);

        await Assert.That(absoluteSmall).IsEqualTo(1);
        await Assert.That(relativeSmall).IsEqualTo(1);
        await Assert.That(absoluteLarge).IsEqualTo(1);
        await Assert.That(relativeLarge).IsEqualTo(1);
    }

    [Test]
    public async Task RichFetch_ParsesApparentWind_WhenColumnsPresent()
    {
        // The /wind page seeds NavigationAverages from server history;
        // apparent-wind columns must populate TrackPoint.WindAngleApparent
        // and WindSpeedApparent rather than staying null.
        string body = """
        {
            "values": [
                {"path":"navigation.position","method":"first"},
                {"path":"environment.wind.angleApparent","method":"average"},
                {"path":"environment.wind.speedApparent","method":"average"}
            ],
            "data": [["2026-04-23T14:00:00Z", [-76.82, 24.60], 0.45, 7.3]]
        }
        """;
        var pts = (await LastHourAsync(HistoryApi(body))).Value;

        await Assert.That(pts).IsNotNull();
        await Assert.That(pts!.Length).IsEqualTo(1);
        await Assert.That(pts[0].WindAngleApparent).IsEqualTo(0.45);
        await Assert.That(pts[0].WindSpeedApparent).IsEqualTo(7.3);
    }

    [Test]
    public async Task RichFetch_ParsesWindDirectionTrue_WhenColumnPresent()
    {
        // Compass-from TWD seeds the wind-page's shift-rate detector.
        // The path is environment.wind.directionTrue.
        string body = """
        {
            "values": [
                {"path":"navigation.position","method":"first"},
                {"path":"environment.wind.directionTrue","method":"average"}
            ],
            "data": [["2026-04-23T14:00:00Z", [-76.82, 24.60], 4.71]]
        }
        """;
        var pts = (await LastHourAsync(HistoryApi(body))).Value;

        await Assert.That(pts).IsNotNull();
        await Assert.That(pts!.Length).IsEqualTo(1);
        await Assert.That(pts[0].WindDirectionTrue).IsEqualTo(4.71);
    }

    [Test]
    public async Task A_Broken_Text_Costs_Its_Column_Or_Row_And_No_Others()
    {
        string body = """
        {
            "values": [{"path":"navigation.position","method":"\ud800"},{"path":"\ud800"}],
            "data": [
                ["\ud800", [-76, 24], 1],
                ["2026-04-23T14:00:00Z\ud800", [-76, 24], 1],
                ["2026-04-23T14:02:00Z", [-76, 24], 1]
            ]
        }
        """;

        var points = (await LastHourAsync(HistoryApi(body))).Value;

        await Assert.That(points!.Single().Timestamp.Minute).IsEqualTo(2);
    }
}
