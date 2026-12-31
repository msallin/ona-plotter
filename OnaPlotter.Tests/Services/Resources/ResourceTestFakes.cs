using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests.Services.Resources;

/// <summary>
/// The <c>I*Api</c> fakes of the resource-store fixtures, beside
/// <see cref="FakeRouteApi"/>.
/// </summary>
internal sealed class FakeWaypointApi : IWaypointApi
{
    public List<SignalkWaypoint> Waypoints { get; } = [];
    public int LoadCount { get; private set; }
    /// <summary>Runs before a list is answered, with what is on the server by
    /// then.</summary>
    public Func<Task>? LoadHook { get; set; }
    public async Task<ResourceList<SignalkWaypoint>> GetAllAsync(CancellationToken ct = default)
    {
        LoadCount++;
        if (LoadHook is { } hook) await hook();
        return [.. Waypoints];
    }
    public Task<ApiResult<SignalkWaypoint>> GetAsync(string id, CancellationToken ct = default)
        => Task.FromResult(Waypoints.Find(w => w.Id == id) is { } waypoint
            ? ApiResult<SignalkWaypoint>.Ok(waypoint)
            : ApiResult<SignalkWaypoint>.Fail("not found", 404));
    /// <summary>The server's answer to a create.</summary>
    public Func<NewWaypoint, ResourceWriteResult<SignalkWaypoint>>? CreateHook { get; set; }
    public Task<ResourceWriteResult<SignalkWaypoint>> CreateAsync(NewWaypoint waypoint, CancellationToken ct = default)
        => Task.FromResult(CreateHook?.Invoke(waypoint) ?? ResourceWriteResult<SignalkWaypoint>.Stored(new SignalkWaypoint
        {
            Id = waypoint.Id, Name = waypoint.Name, Description = waypoint.Description,
            Latitude = waypoint.Latitude, Longitude = waypoint.Longitude,
        }));
    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default)
        => Task.FromResult(ApiResult.Ok);
    public Task<ResourceWriteResult<SignalkWaypoint>> UpdateAsync(SignalkWaypoint waypoint, string? name, string? description,
        WaypointMove? move = null, CancellationToken ct = default)
        => Task.FromResult(ResourceWriteResult<SignalkWaypoint>.Stored(waypoint));
    public Task<ApiResult> UpdateMobAsync(SignalkWaypoint waypoint, string name, string? description,
        bool isActive, string? mobAlarmId, CancellationToken ct = default)
        => Task.FromResult(ApiResult.Ok);
    public Task<ApiResult> PutWithIdAsync(string id, string name, double lat, double lon,
        string? description, bool? isMob, bool? isActive, string? mobAlarmId,
        DateTime? createdAt, CancellationToken ct = default)
        => Task.FromResult(ApiResult.Ok);
}

internal sealed class FakeNoteApi : INoteApi
{
    public List<SignalkNote> Notes { get; } = [];
    public Func<Task>? LoadHook { get; set; }
    public async Task<ResourceList<SignalkNote>> GetAllAsync(CancellationToken ct = default)
    {
        if (LoadHook is { } hook) await hook();
        return [.. Notes];
    }
    public Task<ApiResult<SignalkNote>> GetAsync(string id, CancellationToken ct = default)
        => Task.FromResult(Notes.Find(n => n.Id == id) is { } note
            ? ApiResult<SignalkNote>.Ok(note)
            : ApiResult<SignalkNote>.Fail("not found", 404));
    public Task<ResourceWriteResult<SignalkNote>> CreateAsync(NewNote note, CancellationToken ct = default)
        => Task.FromResult(ResourceWriteResult<SignalkNote>.Stored(new SignalkNote
        {
            Id = note.Id, Title = note.Title, Description = note.Description,
            Position = new NotePosition { Latitude = note.Latitude, Longitude = note.Longitude },
        }));
    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default)
        => Task.FromResult(ApiResult.Ok);
    public Task<ResourceWriteResult<SignalkNote>> UpdateAsync(SignalkNote note, string? title, string? description,
        CancellationToken ct = default)
        => Task.FromResult(ResourceWriteResult<SignalkNote>.Stored(note));
}

internal sealed class FakeRegionApi : IRegionApi
{
    public List<SignalkRegion> Regions { get; } = [];
    /// <summary>The ids the server has with data of no use.</summary>
    public HashSet<string> Unusable { get; } = [];
    public Func<Task>? LoadHook { get; set; }
    public async Task<ResourceList<SignalkRegion>> GetAllAsync(CancellationToken ct = default)
    {
        if (LoadHook is { } hook) await hook();
        ResourceList<SignalkRegion> list = [.. Regions];
        list.Unusable.UnionWith(Unusable);
        return list;
    }
    public Task<ApiResult<SignalkRegion>> GetAsync(string id, CancellationToken ct = default)
        => Task.FromResult(Regions.Find(r => r.Id == id) is { } region
            ? ApiResult<SignalkRegion>.Ok(region)
            : ApiResult<SignalkRegion>.Fail("not found", 404));
    public Task<ResourceWriteResult<SignalkRegion>> CreateCircleAsync(NewRegion region, double lat, double lon, double radiusMeters, CancellationToken ct = default)
        => Task.FromResult(ResourceWriteResult<SignalkRegion>.Stored(new SignalkRegion { Id = region.Id, Name = region.Name }));
    /// <summary>The server's answer to a new polygon.</summary>
    public Func<NewRegion, ResourceWriteResult<SignalkRegion>>? CreateHook { get; set; }
    public Task<ResourceWriteResult<SignalkRegion>> CreatePolygonAsync(NewRegion region, double[][] vertices, CancellationToken ct = default)
        => Task.FromResult(CreateHook?.Invoke(region) ?? ResourceWriteResult<SignalkRegion>.Stored(new SignalkRegion { Id = region.Id, Name = region.Name }));
    public Task<ResourceWriteResult<SignalkRegion>> UpdatePolygonAsync(SignalkRegion stored, RegionEdit edit, CancellationToken ct = default)
        => Task.FromResult(ResourceWriteResult<SignalkRegion>.Stored(stored));
    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default)
        => Task.FromResult(ApiResult.Ok);
}

/// <summary>The resources of one type on a signalk-server, which keeps what it
/// is given.</summary>
internal class FakeResourceServer(string type) : HttpMessageHandler
{
    public Dictionary<string, JsonNode> Server { get; } = [];
    public int Writes { get; private set; }
    /// <summary>What each write but a delete sent, in order.</summary>
    public List<(string Id, JsonNode Body)> Sent { get; } = [];
    /// <summary>The answer to a write; null keeps it and answers OK.</summary>
    public HttpStatusCode? Refuse { get; set; }
    /// <summary>The answer to a read of one resource; null answers what is
    /// kept.</summary>
    public HttpStatusCode? RefuseReads { get; set; }
    /// <summary>Runs when a delete has reached the server.</summary>
    public Action? BeforeDelete { get; set; }
    /// <summary>Runs once a write is stored, before it is answered.</summary>
    public Action? BeforeAnswer { get; set; }
    /// <summary>Holds the answers to the writes made from here on back until
    /// it is done.</summary>
    public Task Gate { get; set; } = Task.CompletedTask;
    /// <summary>Runs before a list the server has already read is answered.</summary>
    public Func<Task>? BeforeList { get; set; }
    /// <summary>Runs before a resource the server has already read is answered.</summary>
    public Action? BeforeRead { get; set; }

    /// <summary>Has <paramref name="change"/> happen while the first read
    /// from now on is on its way.</summary>
    public void DuringTheNextRead(Action change) =>
        BeforeRead = () => { BeforeRead = null; change(); };

    /// <summary>Whether the request is for these resources.</summary>
    public bool Has(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.Contains($"/resources/{type}");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        AnswerAsync(request, ct);

    public async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string id = request.RequestUri!.Segments[^1];
        if (request.Method == HttpMethod.Get)
        {
            if (id != type)
            {
                if (RefuseReads is { } unread) return new HttpResponseMessage(unread);
                var read = Server.TryGetValue(id, out var one)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(one.ToJsonString()) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
                BeforeRead?.Invoke();
                ct.ThrowIfCancellationRequested();
                return read;
            }
            string list = JsonSerializer.Serialize(Server);
            if (BeforeList is { } wait) await wait();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(list) };
        }
        Writes++;
        var sent = request.Method == HttpMethod.Delete ? null : JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
        if (sent is null) BeforeDelete?.Invoke();
        else Sent.Add((id, sent));
        if (Refuse is { } status) return new HttpResponseMessage(status);
        if (sent is not null) Server[id] = sent;
        else if (!Server.Remove(id)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        await Gate.WaitAsync(ct);
        BeforeAnswer?.Invoke();
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"\"{id}\"") };
    }
}
