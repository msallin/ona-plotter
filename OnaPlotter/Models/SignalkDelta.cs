using System.Text.Json.Serialization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>
/// DTO for a SignalK delta protocol message containing one or more value updates
/// for a specific vessel context.
/// </summary>
public sealed class SignalkDelta
{
    [JsonPropertyName("context")]
    [JsonConverter(typeof(KnownContextJsonConverter))]
    public string? Context { get; set; }

    [JsonPropertyName("updates")]
    public List<SignalkUpdate>? Updates { get; set; }
}

/// <summary>A single timestamped update containing one or more path/value pairs.</summary>
public sealed class SignalkUpdate
{
    [JsonPropertyName("timestamp")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Timestamp { get; set; }

    /// <summary>Who published the update, as signalk-server stamps it:
    /// the plugin id for a plugin's own deltas ("collision-alerts",
    /// "derived-data"), "notificationsApi" for notifications raised
    /// through the server's Notifications API, a provider label plus
    /// talker for sensor data. Null when the server sent none.</summary>
    [JsonPropertyName("$source")]
    [JsonConverter(typeof(KnownTextJsonConverter))]
    public string? Source { get; set; }

    [JsonPropertyName("values")]
    public List<SignalkValue>? Values { get; set; }
}

/// <summary>A single SignalK path/value pair (e.g. "navigation.speedOverGround" = 3.5).
/// <see cref="Value"/> is <see cref="DeltaValue.Null"/> both for an explicit
/// JSON null and for a missing property; SignalK treats the two alike.</summary>
public sealed class SignalkValue
{
    [JsonPropertyName("path")]
    [JsonConverter(typeof(KnownTextJsonConverter))]
    public string? Path { get; set; }

    [JsonPropertyName("value")]
    public DeltaValue Value { get; set; }
}
