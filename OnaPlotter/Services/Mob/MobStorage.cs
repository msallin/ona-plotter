using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace OnaPlotter.Services.Mob;

/// <summary>
/// The records the MOB services leave for the page after this one. Each kind
/// has a key of its own, so a corrupt one keeps none of the others from
/// loading. Nobody waits for a save (<see cref="RecordSaver"/>).
/// </summary>
internal sealed class MobStorage(IKeyValueStore kv, ILogger logger) : IDisposable
{
    private readonly RecordSaver _saver = new(kv, (key, ex) =>
        logger.LogWarning(ex, "[mob] could not save {Key}; a reload will not resume it", key));

    /// <summary>Saves <paramref name="records"/> in the place of what is
    /// there. None leaves no entry.</summary>
    public void Save<T>(string key, IEnumerable<T> records, JsonTypeInfo<T[]> type)
    {
        var array = records.ToArray();
        _saver.Save(key, array.Length == 0 ? null : JsonSerializer.Serialize(array, type));
    }

    /// <summary>Reads a record. Missing, corrupted, from another version
    /// or unreadable: empty, and overwritten by the next save.</summary>
    public async Task<T[]> LoadAsync<T>(string key, JsonTypeInfo<T[]> type)
    {
        try
        {
            var json = await _saver.ReadAsync(key).ConfigureAwait(false);
            return string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize(json, type) ?? [];
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[mob] could not read {Key}", key);
            return [];
        }
    }

    /// <summary>Saves nothing from here on.</summary>
    public void Dispose() => _saver.Dispose();
}
