using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>CRUD for SignalK notes - short geolocated text annotations
/// (the boat-world equivalent of a Google-Maps pushpin note).</summary>
public interface INoteApi
{
    /// <summary>All the server has. Throws <see cref="HttpRequestException"/>
    /// when they cannot be got.</summary>
    Task<ResourceList<SignalkNote>> GetAllAsync(CancellationToken ct = default);

    /// <summary>One note as the server has it now. Status 404 when it has
    /// none by that id.</summary>
    Task<ApiResult<SignalkNote>> GetAsync(string id, CancellationToken ct = default);

    /// <summary>Creates a note, by PUT at its id: creating it again after an
    /// answer was lost leaves one note, not two. Refused at a position that is
    /// not on the chart.</summary>
    Task<ResourceWriteResult<SignalkNote>> CreateAsync(NewNote note, CancellationToken ct = default);

    /// <summary>PUT a new title / description on an existing note (null
    /// leaves the stored one alone), preserving its position and every other field of
    /// <paramref name="note"/> as the server sent it (Signal K's PUT
    /// replaces the whole resource). Used by the Layers-panel Edit button
    /// (rename-style). The position is intentionally not editable
    /// here - relocating a note is rarer than renaming and keeping
    /// the body small avoids a second prompt the helm has to dismiss.</summary>
    Task<ResourceWriteResult<SignalkNote>> UpdateAsync(SignalkNote note, string? title, string? description,
        CancellationToken ct = default);

    Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default);
}

/// <summary>A note to create.</summary>
/// <param name="Id">Its id on the server: <see cref="ResourceId.New"/>.</param>
/// <param name="Title">The title.</param>
/// <param name="Description">The text.</param>
/// <param name="Latitude">Degrees.</param>
/// <param name="Longitude">Degrees.</param>
public sealed record NewNote(string Id, string Title, string Description, double Latitude, double Longitude);
