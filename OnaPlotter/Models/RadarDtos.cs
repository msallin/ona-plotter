using System.Text.Json;
using System.Text.Json.Serialization;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Models;

// DTOs for the Signal K Radar API 3.4.0
// (https://github.com/SignalK/signalk-server/blob/master/docs/develop/rest-api/radar_api.md)
//
// Split across one file because they form a tightly-coupled graph:
// a Radar has Capabilities which has a Legend and a Controls map of
// ControlDefinitions; a ControlValue sets one of them. Only the fields
// somebody reads are here; the API sends more.
//
// Wire units follow the spec: distances in metres, angles in radians
// (0..2pi for bearings, -pi..+pi for sectors/zones), speed in m/s,
// time in seconds. We don't auto-convert on deserialise - consumers
// format for the helm's chosen units.

/// <summary>
/// The <c>GET /radars</c> answer: the Radar API version the server
/// reports (null without one) and the radars it lists.
/// <see cref="PreEnvelopeRadars"/> is true for the answer of a server
/// older than Radar API 3.4.0 (a bare list, no envelope) that names
/// radars: they are not read, so <see cref="Radars"/> is empty, but the
/// overlay still tells the helm the server is too old.
/// </summary>
public sealed record RadarList(string? Version, IReadOnlyList<RadarInfo> Radars, bool PreEnvelopeRadars = false)
{
    /// <summary>The server has radars, read or not.</summary>
    public bool NamesRadars => Radars.Count > 0 || PreEnvelopeRadars;
}

/// <summary>The fields of a <c>GET /radars/{id}/state</c> body the client
/// reads: the Radar API status, the range control's value in metres and
/// how far the antenna sits forward and to starboard of the GPS (metres,
/// negative aft and to port). Each is null when missing or mistyped; only
/// some brands have the antenna controls.</summary>
public sealed record RadarLiveState(string? Status, int? Range, double? AntennaForward = null, double? AntennaStarboard = null);

/// <summary>Where a radar's antenna sits from the GPS antenna, in metres
/// along the boat: forward (negative aft) and starboard (negative port).
/// The default is on the GPS.</summary>
public readonly record struct RadarAntennaOffset(double Forward, double Starboard);

/// <summary>
/// Top-level radar device info returned by <c>GET /radars</c>. Every
/// device we know how to talk to has one of these. A Radar API 3.4.0
/// entry only names the device (name, brand, model, address);
/// <see cref="Status"/> and <see cref="Range"/> are then filled from
/// <c>GET /radars/{id}/state</c> by <c>RadarApi.GetAllAsync</c> and kept
/// current from the <c>radars.*.controls.*</c> stream values by
/// <c>RadarOverlayManager</c>. The spoke WebSocket is reached by
/// convention (<c>SignalKUrls.RadarSpokeWs</c>).
/// </summary>
public sealed class RadarInfo
{
    /// <summary>Server-assigned radar id. Populated from the dict key
    /// in <c>GET /radars</c> responses where the map-of-id pattern is
    /// used; still present as a field in some servers' list shape, so
    /// both are tolerated.</summary>
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("brand")]
    public string? Brand { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("radarIpAddress")]
    public string? RadarIpAddress { get; set; }

    /// <summary>WebSocket URL for binary spoke data. Not part of Radar
    /// API 3.4.0; honoured only when a provider supplies one on the SK
    /// origin (see <c>SignalKUrls.IsSpokeUrlOnSameOrigin</c>).</summary>
    [JsonPropertyName("spokeDataUrl")]
    public string? SpokeDataUrl { get; set; }

    // Some providers embed a snapshot of runtime state directly in the
    // list response. A Radar API 3.4.0 list leaves these out: status
    // and range then come from /state, geometry from /capabilities.

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("spokesPerRevolution")]
    public int? SpokesPerRevolution { get; set; }

    // Spec wire field is "maxSpokeLen" on the /radars list endpoint
    // and "maxSpokeLength" on /capabilities - same concept, two
    // different keys depending on endpoint. We normalise to the
    // longer C# name so callers can write a uniform
    //   caps?.MaxSpokeLength ?? info?.MaxSpokeLength
    // fallback; [JsonPropertyName] keeps the wire mapping honest.
    [JsonPropertyName("maxSpokeLen")]
    public int? MaxSpokeLength { get; set; }

    /// <summary>Current configured range in metres. Note the spec's
    /// <c>maxRange</c> lives in Capabilities; this is the live value.</summary>
    [JsonPropertyName("range")]
    public int? Range { get; set; }

    /// <summary>Metres the antenna sits forward of the GPS (negative
    /// aft); null when the radar doesn't say. Never in a list entry.</summary>
    [JsonIgnore]
    public double? AntennaForward { get; set; }

    /// <summary>Metres the antenna sits to starboard of the GPS (negative
    /// port); null when the radar doesn't say. Never in a list entry.</summary>
    [JsonIgnore]
    public double? AntennaStarboard { get; set; }

    /// <summary>The live fields together.</summary>
    [JsonIgnore]
    public RadarLiveState Live => new(Status, Range, AntennaForward, AntennaStarboard);

    /// <summary>A copy with the live fields replaced. The manager
    /// publishes a fresh entry instead of mutating one a component may
    /// still be rendering.</summary>
    public RadarInfo WithLive(RadarLiveState live)
    {
        var copy = (RadarInfo)MemberwiseClone();
        copy.Status = live.Status;
        copy.Range = live.Range;
        copy.AntennaForward = live.AntennaForward;
        copy.AntennaStarboard = live.AntennaStarboard;
        return copy;
    }
}

/// <summary>
/// Static radar capabilities from <c>GET /radars/{id}/capabilities</c>.
/// Fetch once per session per radar; the server guarantees these
/// values don't change during radar operation.
/// </summary>
public sealed class RadarCapabilities
{
    [JsonPropertyName("maxRange")]
    public int MaxRange { get; set; }

    /// <summary>Every discrete range value the radar supports, in
    /// metres. Chartplotters should drive a stepper / dropdown off
    /// this list rather than assume evenly-spaced values.</summary>
    [JsonPropertyName("supportedRanges")]
    public int[] SupportedRanges { get; set; } = [];

    [JsonPropertyName("spokesPerRevolution")]
    public int SpokesPerRevolution { get; set; }

    [JsonPropertyName("maxSpokeLength")]
    public int MaxSpokeLength { get; set; }

    /// <summary>True for radars that emit fewer spokes per revolution
    /// than <see cref="SpokesPerRevolution"/> implies. Clients should
    /// wedge-paint from the received angle to the previously-received
    /// angle rather than assume adjacency.</summary>
    [JsonPropertyName("hasSparseSpokes")]
    public bool HasSparseSpokes { get; set; }

    [JsonPropertyName("controls")]
    public Dictionary<string, ControlDefinition> Controls { get; set; } = new();

    [JsonPropertyName("legend")]
    public RadarLegend? Legend { get; set; }
}

/// <summary>
/// What a radar lets the client set one of its controls to.
/// </summary>
public sealed class ControlDefinition
{
    /// <summary>Enum-only: integer-keyed value -> human label map
    /// for rendering a dropdown / button group.</summary>
    [JsonPropertyName("descriptions")]
    public Dictionary<string, string>? Descriptions { get; set; }

    /// <summary>Enum-only: subset of <see cref="Descriptions"/> keys
    /// the client is allowed to set. Values outside this list exist
    /// (e.g. "Preparing" on power) but the server rejects PUTs for
    /// them.</summary>
    [JsonPropertyName("validValues")]
    public int[]? ValidValues { get; set; }
}

/// <summary>The PUT body that sets a radar control.</summary>
public sealed class ControlValue
{
    /// <summary>The value to set: a number for the controls set here.</summary>
    [JsonPropertyName("value")]
    public JsonElement? Value { get; set; }

    /// <summary>
    /// Builds the PUT body for the <c>range</c> control:
    /// <c>{"value":1852}</c>. The value is a JSON number; signalk-server
    /// unwraps <c>{value}</c> and mayara snaps a numeric range to the
    /// radar's nearest supported range.
    /// </summary>
    public static ControlValue ForRange(int meters) => new()
    {
        // Source-generated int converter: avoids the reflection-resolved
        // JsonSerializer.SerializeToElement<T>(value) overload that
        // would otherwise emit a trim warning under TrimMode=full.
        Value = JsonSerializer.SerializeToElement(meters, OnaJsonContext.Default.Int32),
    };

    /// <summary>Builds the PUT body for the <c>power</c> control:
    /// <c>{"value":2}</c> to transmit.</summary>
    public static ControlValue ForPower(RadarPower power) => new()
    {
        Value = JsonSerializer.SerializeToElement((int)power, OnaJsonContext.Default.Int32),
    };
}
