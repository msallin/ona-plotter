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
// ControlDefinitions; each Control has a matching ControlValue; and
// there is one Target shape. Keeping them together saves a dozen
// one-record files + imports.
//
// Wire units follow the spec: distances in metres, angles in radians
// (0..2pi for bearings, -pi..+pi for sectors/zones), speed in m/s,
// time in seconds. We don't auto-convert on deserialise - consumers
// format for the helm's chosen units.

/// <summary>
/// The <c>GET /radars</c> answer: the Radar API version the server
/// reports (null for list shapes without the versioned envelope) and
/// the radars it lists.
/// </summary>
public sealed record RadarList(string? Version, IReadOnlyList<RadarInfo> Radars);

/// <summary>The two fields of a <c>GET /radars/{id}/state</c> body the
/// client reads: the Radar API status and the range control's value in
/// metres. Either is null when missing or mistyped.</summary>
public sealed record RadarLiveState(string? Status, int? Range);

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

    /// <summary>Optional embedded snapshot of the control values, keyed
    /// by control id. Present on some servers in the list response so
    /// the client doesn't need a second round-trip.</summary>
    [JsonPropertyName("controls")]
    public Dictionary<string, ControlValue>? Controls { get; set; }

    /// <summary>A copy with the live fields replaced. The manager
    /// publishes a fresh entry instead of mutating one a component may
    /// still be rendering.</summary>
    public RadarInfo WithLive(string? status, int? range)
    {
        var copy = (RadarInfo)MemberwiseClone();
        copy.Status = status;
        copy.Range = range;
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

    [JsonPropertyName("minRange")]
    public int MinRange { get; set; }

    /// <summary>Every discrete range value the radar supports, in
    /// metres. Chartplotters should drive a stepper / dropdown off
    /// this list rather than assume evenly-spaced values.</summary>
    [JsonPropertyName("supportedRanges")]
    public int[] SupportedRanges { get; set; } = [];

    [JsonPropertyName("spokesPerRevolution")]
    public int SpokesPerRevolution { get; set; }

    [JsonPropertyName("maxSpokeLength")]
    public int MaxSpokeLength { get; set; }

    /// <summary>Number of distinct pixel intensity values in spoke
    /// data. The legend's <c>pixels</c> array length matches this.</summary>
    [JsonPropertyName("pixelValues")]
    public int PixelValues { get; set; }

    [JsonPropertyName("hasDoppler")]
    public bool HasDoppler { get; set; }

    [JsonPropertyName("hasDualRadar")]
    public bool HasDualRadar { get; set; }

    [JsonPropertyName("hasDualRange")]
    public bool HasDualRange { get; set; }

    /// <summary>True for radars that emit fewer spokes per revolution
    /// than <see cref="SpokesPerRevolution"/> implies. Clients should
    /// wedge-paint from the received angle to the previously-received
    /// angle rather than assume adjacency.</summary>
    [JsonPropertyName("hasSparseSpokes")]
    public bool HasSparseSpokes { get; set; }

    [JsonPropertyName("noTransmitSectors")]
    public int NoTransmitSectors { get; set; }

    [JsonPropertyName("controls")]
    public Dictionary<string, ControlDefinition> Controls { get; set; } = new();

    [JsonPropertyName("legend")]
    public RadarLegend? Legend { get; set; }
}

/// <summary>
/// Schema for a single radar control. Clients render UI widgets off
/// <see cref="DataType"/> + the min/max/step/descriptions fields -
/// no brand-specific rendering code required.
/// </summary>
public sealed class ControlDefinition
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>One of <c>"base"</c>, <c>"targets"</c>, <c>"guardZones"</c>,
    /// <c>"trails"</c>, <c>"advanced"</c>, <c>"installation"</c>,
    /// <c>"info"</c>. Controls the section / tab the UI renders in.</summary>
    [JsonPropertyName("category")]
    public string Category { get; set; } = "base";

    /// <summary>One of <c>"number"</c>, <c>"enum"</c>, <c>"string"</c>,
    /// <c>"button"</c>, <c>"sector"</c>, <c>"zone"</c>, <c>"rect"</c>.
    /// Drives the widget choice on the client.</summary>
    [JsonPropertyName("dataType")]
    public string DataType { get; set; } = "number";

    [JsonPropertyName("isReadOnly")]
    public bool IsReadOnly { get; set; }

    [JsonPropertyName("hasEnabled")]
    public bool HasEnabled { get; set; }

    [JsonPropertyName("hasAuto")]
    public bool HasAuto { get; set; }

    [JsonPropertyName("hasAutoAdjustable")]
    public bool HasAutoAdjustable { get; set; }

    [JsonPropertyName("minValue")]
    public double? MinValue { get; set; }

    [JsonPropertyName("maxValue")]
    public double? MaxValue { get; set; }

    [JsonPropertyName("stepValue")]
    public double? StepValue { get; set; }

    [JsonPropertyName("maxDistance")]
    public double? MaxDistance { get; set; }

    /// <summary>SI unit suffix: <c>"m"</c> / <c>"m/s"</c> /
    /// <c>"rad"</c> / <c>"rad/s"</c> / <c>"s"</c>. UI can display-
    /// convert to nm / kn / deg / min / h.</summary>
    [JsonPropertyName("units")]
    public string? Units { get; set; }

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

/// <summary>
/// Live control value. Field set depends on the control's DataType;
/// anything irrelevant is left null. <c>value</c> is the numeric (or
/// string) primary value for everything except <c>rect</c>, which
/// uses the x1/y1/x2/y2/width tuple instead.
/// </summary>
public sealed class ControlValue
{
    /// <summary>Primary value. Numeric for most controls, string for
    /// text controls. Left as <see cref="JsonElement"/> so we don't
    /// pick a C# primitive before the caller knows the DataType.
    /// <para>Consumers: <b>do not</b> bind <c>@Value</c> directly from
    /// a Razor component; read through the typed helpers
    /// <see cref="NumericValue"/> / <see cref="StringValue"/> instead.
    /// A JsonElement bound via <c>@bind</c> will stringify the entire
    /// node (e.g. <c>{"value":42}</c>) into the input.</para></summary>
    [JsonPropertyName("value")]
    public JsonElement? Value { get; set; }

    [JsonPropertyName("auto")]
    public bool? Auto { get; set; }

    [JsonPropertyName("autoValue")]
    public double? AutoValue { get; set; }

    [JsonPropertyName("enabled")]
    public bool? Enabled { get; set; }

    /// <summary>End of a sector / zone, radians. Start is in
    /// <see cref="Value"/>.</summary>
    [JsonPropertyName("endValue")]
    public double? EndValue { get; set; }

    [JsonPropertyName("startDistance")]
    public double? StartDistance { get; set; }

    [JsonPropertyName("endDistance")]
    public double? EndDistance { get; set; }

    [JsonPropertyName("x1")]
    public double? X1 { get; set; }

    [JsonPropertyName("y1")]
    public double? Y1 { get; set; }

    [JsonPropertyName("x2")]
    public double? X2 { get; set; }

    [JsonPropertyName("y2")]
    public double? Y2 { get; set; }

    [JsonPropertyName("width")]
    public double? Width { get; set; }

    /// <summary>Server hint: when present and false, the control is
    /// currently read-only because of mode (e.g. a gain slider while
    /// in auto mode). UI should disable.</summary>
    [JsonPropertyName("allowed")]
    public bool? Allowed { get; set; }

    /// <summary>Echoed from the server after a failed PUT; renders
    /// as a toast / inline warning.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("timestamp")]
    public string? Timestamp { get; set; }

    /// <summary>Numeric-valued controls: the primary value as a
    /// double, or null when the control is a string / button / the
    /// value is missing. <see cref="JsonIgnoreAttribute"/> because
    /// this is a typed accessor over <see cref="Value"/>, not a wire
    /// field - without the attribute STJ would serialise it on
    /// every PUT and the radar provider would reject the unknown
    /// "NumericValue" property.</summary>
    [JsonIgnore]
    public double? NumericValue
    {
        get
        {
            if (Value is not JsonElement el) return null;
            if (el.ValueKind == JsonValueKind.Number) return el.GetDouble();
            return null;
        }
    }

    /// <summary>String-valued controls (custom name, model name).
    /// See <see cref="NumericValue"/> for why this is <see cref="JsonIgnoreAttribute"/>.</summary>
    [JsonIgnore]
    public string? StringValue
    {
        get
        {
            if (Value is not JsonElement el) return null;
            if (el.ValueKind == JsonValueKind.String) return el.GetString();
            return null;
        }
    }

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
