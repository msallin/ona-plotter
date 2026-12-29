using System.Text.Json.Serialization;

namespace OnaPlotter.Models;

/// <summary>
/// SignalK subscribe envelope sent over the WebSocket
/// from the client to the server. Spec: https://signalk.org/specification/1.7.0/doc/subscription_protocol.html
///
/// <para>Named records keep the wire shape explicit, and
/// <see cref="OnaPlotter.Services.Json.OnaJsonContext"/> generates their
/// serialiser.</para>
/// </summary>
internal sealed record SignalkSubscribeRequest(
    [property: JsonPropertyName("context")] string Context,
    [property: JsonPropertyName("subscribe")] SignalkSubscribePath[] Subscribe)
{
    public static SignalkSubscribeRequest For(string context, IEnumerable<string> paths) =>
        new(context, [.. paths.Select(p => new SignalkSubscribePath(p))]);
}

/// <summary>One row of a subscribe envelope. No <c>period</c>: signalk-server
/// takes one only with the policy <c>fixed</c>, and answers any other pair with
/// an error text for every path the row matches.</summary>
internal sealed record SignalkSubscribePath(
    [property: JsonPropertyName("path")] string Path)
{
    [JsonPropertyName("policy")]
    public string Policy => "instant";
}

/// <summary>Asks for the state of an earlier request over the stream; the
/// server answers an id it does not know too. Spec:
/// https://signalk.org/specification/1.7.0/doc/request_response.html
/// </summary>
internal sealed record SignalkRequestQuery(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("query")] bool Query);
