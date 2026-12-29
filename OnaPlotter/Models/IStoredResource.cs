namespace OnaPlotter.Models;

/// <summary>
/// A Signal K resource model that keeps the JSON it was read from. The
/// typed properties are a view of the fields OnaPlotter uses; the stored
/// JSON holds everything, verbatim: another client's keys, spec fields
/// OnaPlotter does not model, a timestamp in a form OnaPlotter cannot
/// parse. Signal K replaces the whole resource on PUT, so an in-place edit
/// is laid over this JSON (<c>ResourceBodyMerge</c>) instead of being
/// rebuilt from the typed view, which would delete all of that.
/// <para>Set by <c>ResourceNormalizer.Read</c> on both the REST and the
/// WebSocket path; null on a model the app built itself.</para>
/// </summary>
public interface IStoredResource
{
    /// <summary>The key of the server's map, not a field of the
    /// resource.</summary>
    string Id { get; }

    /// <summary>The resource object as the server sent it, including the
    /// server's own <c>timestamp</c> / <c>$source</c> stamps (which
    /// <c>ResourceBodyMerge</c> never writes back and the content
    /// equality ignores).</summary>
    System.Text.Json.JsonElement? Stored { get; set; }
}
