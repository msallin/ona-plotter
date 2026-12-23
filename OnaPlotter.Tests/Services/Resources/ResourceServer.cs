using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>A resource server held in memory, and a store that reads it with
/// the real Api classes.</summary>
internal sealed class ResourceServer : HttpMessageHandler
{
    private readonly Dictionary<string, Dictionary<string, string>> _json = new()
    {
        ["routes"] = [],
        ["waypoints"] = [],
        ["notes"] = [],
        ["regions"] = [],
    };

    // The last delta of each resource since the server started.
    private readonly Dictionary<(string Type, string Id), string> _deltas = [];

    public ResourceServer()
    {
        var http = new HttpClient(this);
        var url = ApiTestHelpers.FixedBaseUrl();
        Store = new ResourceStore(
            new RouteApi(http, url, NullLogger<RouteApi>.Instance),
            new WaypointApi(http, url, Time, NullLogger<WaypointApi>.Instance),
            new NoteApi(http, url, Time, NullLogger<NoteApi>.Instance),
            new RegionApi(http, url, Time, NullLogger<RegionApi>.Instance),
            Client, Log, Time);
    }

    public FakeTimeProvider Time { get; } = new();
    public SignalkClient Client { get; } = ResourceStoreTests.NewStubClient();
    public RecordingLogger<ResourceStore> Log { get; } = new();
    public ResourceStore Store { get; }

    /// <summary>The JSON of one type's resources, by id.</summary>
    public Dictionary<string, string> this[string type] => _json[type];

    /// <summary>What a list waits for before it goes out, by type. It has what
    /// was there when it was asked for.</summary>
    public Dictionary<string, TaskCompletionSource> Held { get; } = [];

    /// <summary>The types whose list the server fails to answer.</summary>
    public HashSet<string> Down { get; } = [];

    /// <summary>The types of the lists that were read, in that order.</summary>
    public List<string> Reads { get; } = [];

    /// <summary>Changes a resource, or deletes it with "null", and sends the
    /// delta.</summary>
    public void Push(string type, string id, string json)
    {
        Change(type, id, json);
        Delta(type, id, json);
    }

    /// <summary>As <see cref="Push"/> while no link hears the delta.</summary>
    public void Change(string type, string id, string json)
    {
        if (json == "null") _json[type].Remove(id);
        else _json[type][id] = json;
        _deltas[(type, id)] = json;
    }

    /// <summary>The server starts again: it has its resources, and none of
    /// the deltas.</summary>
    public void Restart() => _deltas.Clear();

    public void Delta(string type, string path, string json) =>
        Store.HandleResourceDelta(type, path, JsonDocument.Parse(json).RootElement);

    /// <summary>The attempt to connect succeeds. As signalk-server does, it
    /// answers the subscription with the deltas it has.</summary>
    public void Connect()
    {
        Client.MarkConnectionOpened();
        Client.RaiseConnectionChanged();
        foreach (var ((type, id), json) in _deltas) Delta(type, id, json);
    }

    /// <summary>The link is lost, or the attempt to connect fails; the next
    /// attempt begins.</summary>
    public void Disconnect()
    {
        Client.MarkConnectionClosed();
        Client.RaiseConnectionChanged();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var type = request.RequestUri!.Segments[^1];
        Reads.Add(type);
        var body = "{" + string.Join(",", _json[type].Select(r => $"\"{r.Key}\":{r.Value}")) + "}";
        if (Held.TryGetValue(type, out var held)) await held.Task.WaitAsync(ct);
        if (Down.Contains(type)) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
