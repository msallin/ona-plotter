using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Json;

/// <summary>
/// The JSON of the Signal K REST API: the resources (also as the WebSocket
/// deltas carry them), radars, notifications and every request body.
/// <para>Signal K writes camelCase names. Names are matched in any case,
/// since not every record names its members: without that a Pascal-case one
/// would read every value as its default, and MOB recovery on reload, for
/// example, would skip every entry.</para>
/// <para>A null member of a model is not written: the radar (mayara) rejects
/// a control write with null fields with HTTP 400, and the typed view of a
/// resource carries none for what it lacks. Nulls in a
/// <see cref="JsonObject"/> or <see cref="JsonElement"/> are written as they
/// are (<c>{"value":null}</c> raises the anchor). That is also why this is
/// not <see cref="OnaJsonContext"/>, whose types keep their nulls.</para>
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SignalkRoute))]
[JsonSerializable(typeof(SignalkWaypoint))]
[JsonSerializable(typeof(SignalkNote))]
[JsonSerializable(typeof(SignalkRegion))]
[JsonSerializable(typeof(RadarInfo))]
[JsonSerializable(typeof(RadarCapabilities))]
[JsonSerializable(typeof(ControlValue))]
[JsonSerializable(typeof(Dictionary<string, ServerNotificationEnvelope>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonObject))]
internal sealed partial class SignalkJsonContext : JsonSerializerContext;

/// <summary>
/// For the reads that also take a number written as text
/// (<c>"minzoom": "3"</c>), which the web defaults allow and
/// <see cref="SignalkJsonContext"/> does not: the chart list, and a route
/// followed by its href. The list of routes refuses such a route.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Dictionary<string, SignalkChart>))]
[JsonSerializable(typeof(SignalkRoute))]
internal sealed partial class SignalkWebJsonContext : JsonSerializerContext;
