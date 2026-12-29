using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>
/// SignalK notes client. Unlike routes/waypoints, the note resource uses
/// a bare <c>{title, description, position: {latitude, longitude}}</c>
/// shape with no Feature/properties wrapper; see the upstream Note
/// definition in sk-types. Peer SignalK clients read the same
/// endpoint.
/// </summary>
public sealed class NoteApi : INoteApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly TimeProvider _time;
    private readonly ILogger<NoteApi> _logger;

    public NoteApi(HttpClient http, ISignalKBaseUrl baseUrl, TimeProvider time, ILogger<NoteApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _time = time;
        _logger = logger;
    }

    public Task<ResourceList<SignalkNote>> GetAllAsync(CancellationToken ct = default) =>
        ResourceHttp.GetResourcesAsync<SignalkNote>(
            _http, _baseUrl.Combine(SignalKUrls.NotesPath), _logger, ResourceNormalizer.ReadNote, ResourceNormalizer.Note, ct);

    public Task<ApiResult<SignalkNote>> GetAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.GetResourceAsync(_http, _baseUrl.Combine(SignalKUrls.Note(id)), _logger, json => Read(id, json), ct);

    private static SignalkNote? Read(string id, JsonElement value) =>
        ResourceNormalizer.ReadNote(value) is { } note ? ResourceNormalizer.Note(id, note) : null;

    public Task<ResourceWriteResult<SignalkNote>> CreateAsync(NewNote note, CancellationToken ct = default) =>
        ChartPosition.IsValid(note.Latitude, note.Longitude)
            ? PutAsync(note.Id, new()
            {
                ["title"] = note.Title,
                ["description"] = note.Description,
                // The server refuses a note's longitude past 180, unlike that
                // of the other resources.
                ["position"] = new JsonObject
                {
                    ["latitude"] = note.Latitude,
                    ["longitude"] = ChartPosition.WithinHalfTurn(note.Longitude),
                },
                // For the popup's "when did this appear". Not of the schema;
                // the server keeps fields it does not know.
                ["createdAt"] = SignalkTimestamp.FormatUtc(_time.GetUtcNow().UtcDateTime),
            }, ct)
            : Task.FromResult(ResourceWriteResult<SignalkNote>.Refused("its position is not on the chart"));

    // SignalK replaces the whole resource on PUT (no PATCH), so the edit goes
    // over the stored note: position, createdAt ("when was this pinned", not
    // "when did the title change"), mimeType, url and other clients' fields all
    // round-trip unchanged.
    public Task<ResourceWriteResult<SignalkNote>> UpdateAsync(SignalkNote note, string? title, string? description,
        CancellationToken ct = default) =>
        PutAsync(note.Id, ResourceBodyMerge.Merge(note, new() { ["title"] = title, ["description"] = description },
            SignalkJsonContext.Default.SignalkNote), ct);

    private Task<ResourceWriteResult<SignalkNote>> PutAsync(string id, JsonObject body, CancellationToken ct) =>
        ResourceHttp.PutResourceAsync(_http, _baseUrl.Combine(SignalKUrls.Note(id)), body, json => Read(id, json), ct);

    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.DeleteAsync(_http, _baseUrl.Combine(SignalKUrls.Note(id)), ct);
}
