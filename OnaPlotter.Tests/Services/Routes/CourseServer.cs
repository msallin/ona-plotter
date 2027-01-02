using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Tests.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Routes;

/// <summary>
/// The course and the routes of a signalk-server (its src/api/course), shared by
/// any number of plotters. A route is read when it is set and at every step; a
/// leg starts at the waypoint before it, at the boat for the first one or after
/// a restart; a request that is refused changes nothing.
/// </summary>
internal sealed class CourseServer : HttpMessageHandler
{
    private const string CoursePath = "/signalk/v2/api/vessels/self/navigation/course";

    private readonly FakeResourceServer _routes = new("routes");
    private readonly List<FakeSignalkClient> _plotters = [];

    public CourseServer() => Http = new HttpClient(this);

    public HttpClient Http { get; }

    public CourseApi Course => new(Http, ApiTestHelpers.FixedBaseUrl(), new FakeSettings(), NullLogger<CourseApi>.Instance);
    public RouteApi RouteApi => new(Http, ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance);

    /// <summary>The routes stored, by id.</summary>
    public Dictionary<string, JsonNode> Routes => _routes.Server;

    /// <summary>Every request that changes something, oldest first: "PUT
    /// activeRoute r1 2", "PUT restart", "PUT route x", "DELETE course".</summary>
    public List<string> Changes { get; } = [];

    /// <summary>Runs before each request is carried out, with its name as in
    /// <see cref="Changes"/> or "GET course" and "GET route x"; an answer it
    /// gives is given instead of carrying it out.</summary>
    public Func<string, HttpResponseMessage?>? Before { get; set; }

    /// <summary>What a request waits for before it is carried out.</summary>
    public Func<string, Task>? Hold { get; set; }

    /// <summary>What the answer to a request waits for once it is carried
    /// out.</summary>
    public Func<string, Task>? HoldAnswer { get; set; }

    /// <summary>The stream is behind: it tells nothing of the course until it is
    /// set back.</summary>
    public bool IsStreamBehind
    {
        get => _isStreamBehind;
        set
        {
            _isStreamBehind = value;
            if (!value) TellAll();
        }
    }
    private bool _isStreamBehind;

    /// <summary>A server that starts every route at its first waypoint.</summary>
    public bool StartsAtTheFirst { get; init; }

    /// <summary>A server that does not tell where a leg starts.</summary>
    public bool TellsNoStart { get; init; }

    /// <summary>The answer to a question about the course, as it is now: what
    /// happens then overtakes it.</summary>
    public HttpResponseMessage CourseNow() => new(HttpStatusCode.OK) { Content = new StringContent(CourseJson()) };

    /// <summary>Requests that start with one of these are carried out, but
    /// their answer is lost.</summary>
    public HashSet<string> Unanswered { get; } = [];

    // --- The course ---------------------------------------------------------------------------

    public string? ActiveId { get; private set; }
    public int Index { get; private set; }
    public bool Reverse { get; private set; }
    public (double Lat, double Lon)? Next { get; private set; }
    public (double Lat, double Lon)? Previous { get; private set; }
    public (double Lat, double Lon) Boat { get; set; }
    public double ArrivalCircle { get; set; }

    /// <summary>The course: the route, the next waypoint's index, where it is
    /// and where the leg to it starts.</summary>
    public (string? Id, int Index, (double, double)? Next, (double, double)? Previous) State =>
        (ActiveId, Index, Next, Previous);

    /// <summary>What another client makes of a route, null for its
    /// removal.</summary>
    public void Change(string id, JsonNode? route)
    {
        if (route is null) Routes.Remove(id);
        else Routes[id] = route;
        TellOf(id);
        // The server reads the active route again.
        if (id == ActiveId && Points(id, Reverse) is { } points) Go(Index, points, keepsStart: true);
    }

    private void TellOf(string id)
    {
        foreach (var plotter in _plotters)
            if (plotter.IsConnected)
                plotter.RaiseResourceDelta("routes", id, Routes.TryGetValue(id, out var kept) ? kept.ToJsonString() : "null");
    }

    /// <summary>A plotter that hears of every change from now on.</summary>
    public FakeSignalkClient Join()
    {
        var client = new FakeSignalkClient();
        _plotters.Add(client);
        client.Connect();
        Tell(client);
        return client;
    }

    /// <summary>Stores a route along 8 E, a waypoint at each latitude.</summary>
    public void Store(string id, params double[] latitudes) => Store(id, new JsonObject(), latitudes);

    /// <summary>Stores a route with these feature properties.</summary>
    public void Store(string id, JsonObject properties, params double[] latitudes)
    {
        Routes[id] = new JsonObject
        {
            ["name"] = "Route " + id,
            ["feature"] = new JsonObject
            {
                ["type"] = "Feature",
                ["geometry"] = new JsonObject
                {
                    ["type"] = "LineString",
                    ["coordinates"] = new JsonArray([.. latitudes.Select(lat => (JsonNode)new JsonArray(8.0, lat))]),
                },
                ["properties"] = properties,
            },
        };
        TellOf(id);
    }

    /// <summary>Follows a route, as any client may.</summary>
    public bool Follow(string id, int index, bool reverse = false)
    {
        if (Points(id, reverse) is not { } points) return false;
        ActiveId = id;
        Reverse = reverse;
        return Go(StartsAtTheFirst ? 0 : index, points);
    }

    /// <summary>Makes a waypoint of the active route the next one, as any
    /// client or the server itself may.</summary>
    public bool Step(int to) => Points(ActiveId, Reverse) is { } points && Go(to, points);

    /// <summary>The leg starts where the boat is.</summary>
    public bool Restart()
    {
        if (Next is null) return false;
        Previous = Boat;
        TellAll();
        return true;
    }

    /// <summary>A course to a point, or none.</summary>
    public void Go((double Lat, double Lon)? to)
    {
        ActiveId = null;
        Next = to;
        Previous = to is null ? null : Boat;
        TellAll();
    }

    private bool Go(int to, (double Lat, double Lon)[] points, bool keepsStart = false)
    {
        Index = Math.Clamp(to, 0, points.Length - 1);
        Next = points[Index];
        if (!keepsStart) Previous = Index == 0 ? Boat : points[Index - 1];
        TellAll();
        return true;
    }

    private (double Lat, double Lon)[]? Points(string? id, bool reverse)
    {
        if (id is null || !Routes.TryGetValue(id, out var route)) return null;
        var points = route["feature"]!["geometry"]!["coordinates"]!.AsArray()
            .Select(p => (p![1]!.GetValue<double>(), p[0]!.GetValue<double>())).ToArray();
        if (reverse) Array.Reverse(points);
        return points;
    }

    // --- The requests -------------------------------------------------------------------------

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string path = request.RequestUri!.AbsolutePath;
        bool isRoute = _routes.Has(request);
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct));
        string name = isRoute ? $"{request.Method} route {request.RequestUri.Segments[^1]}"
            : path == CoursePath ? $"{request.Method} course"
            : path == CoursePath + "/activeRoute"
                ? $"PUT activeRoute {Id(body!)} {body!["pointIndex"]}{((bool)body["reverse"]! ? " reverse" : "")}"
            : path == CoursePath + "/activeRoute/pointIndex" ? $"PUT pointIndex {body!["value"]}"
            : path == CoursePath + "/restart" ? "PUT restart"
            : path == CoursePath + "/destination" ? "PUT destination"
            : throw new NotSupportedException(path);
        if (Hold is { } hold) await hold(name);
        if (Before?.Invoke(name) is { } instead) return instead;
        if (request.Method != HttpMethod.Get) Changes.Add(name);

        HttpResponseMessage answer;
        if (isRoute)
        {
            answer = await _routes.AnswerAsync(request, ct);
            string id = request.RequestUri.Segments[^1];
            if (request.Method != HttpMethod.Get && answer.IsSuccessStatusCode) TellOf(id);
        }
        else if (request.Method == HttpMethod.Get)
        {
            answer = CourseNow();
        }
        else
        {
            if ((double?)body?["arrivalCircle"] is { } circle) ArrivalCircle = circle;
            bool done = name switch
            {
                "DELETE course" => Clear(),
                "PUT restart" => Restart(),
                "PUT destination" => GoTo(body!["position"]!),
                _ when name.StartsWith("PUT pointIndex") => Step((int)body!["value"]!),
                _ => Follow(Id(body!), (int)body!["pointIndex"]!, (bool)body["reverse"]!),
            };
            answer = new(done ? HttpStatusCode.OK : HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
        }
        if (HoldAnswer is { } holdAnswer) await holdAnswer(name);
        if (Unanswered.Any(u => name.StartsWith(u, StringComparison.Ordinal))) throw new HttpRequestException("no answer");
        return answer;

        static string Id(JsonNode body) => SignalKUrls.ExtractRouteId((string)body["href"]!);

        bool GoTo(JsonNode position)
        {
            Go(((double)position["latitude"]!, (double)position["longitude"]!));
            return true;
        }

        bool Clear()
        {
            Go(null);
            return true;
        }
    }

    private string CourseJson() => $$"""
        {
          "activeRoute": {{(ActiveId is null ? "null" : $$"""{"href":"/resources/routes/{{ActiveId}}","pointIndex":{{Index}},"reverse":{{(Reverse ? "true" : "false")}}}""")}},
          "nextPoint": {{Point(Next)}},
          "previousPoint": {{Point(TellsNoStart ? null : Previous)}}
        }
        """;

    private static string Point((double Lat, double Lon)? at) => at is not { } p ? "null" : string.Create(
        CultureInfo.InvariantCulture, $$$"""{"position":{"latitude":{{{p.Lat}}},"longitude":{{{p.Lon}}}}}""");

    // --- The stream ---------------------------------------------------------------------------

    private void TellAll()
    {
        foreach (var plotter in _plotters) Tell(plotter);
    }

    private void Tell(FakeSignalkClient plotter)
    {
        if (!plotter.IsConnected || IsStreamBehind) return;
        var data = plotter.Data;
        if (Next is not { } next) data.ClearCourse();
        else
        {
            if (ActiveId is null) data.ClearActiveRoute();
            else
            {
                data.ApplyString(SkPaths.Navigation.Course.ActiveRouteHref, "/resources/routes/" + ActiveId);
                data.ApplyBool(SkPaths.Navigation.Course.ActiveRouteReverse, Reverse);
                data.Apply(SkPaths.Navigation.Course.ActiveRoutePointIndex, Index);
            }
            data.ApplyCourseNextPointPosition(next.Lat, next.Lon);
            if (!TellsNoStart && Previous is { } start) data.ApplyCoursePreviousPointPosition(start.Lat, start.Lon);
        }
        plotter.RaiseDataChanged();
    }
}
