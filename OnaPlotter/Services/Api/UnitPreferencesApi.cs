using System.Net;
using System.Text.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>The unit preference a Signal K server gives this device.</summary>
/// <param name="Units">What it asks for, as far as Ona can show it.</param>
/// <param name="Name">The preset's name: "Nautical Imperial (US)".</param>
/// <param name="ForUser">It is the signed-in user's own, not the one for
/// everybody.</param>
/// <param name="Unknown">What Ona shows in a unit of its own instead: "psi for
/// pressure"; empty when there is nothing.</param>
public sealed record ServerUnits(UnitSystem Units, string Name, bool ForUser, string Unknown);

/// <summary>Reads the server's unit preferences. Read only: a chart plotter
/// does not change the boat's convention from one screen.</summary>
public interface IUnitPreferencesApi
{
    /// <summary>The preference; Ok with null when the server has none to give
    /// (a version before unit preferences). A failure says nothing about the
    /// units.</summary>
    Task<ApiResult<ServerUnits>> GetAsync(CancellationToken ct = default);
}

/// <summary>
/// The server's rule, asked for step by step because <c>/active</c> knows no
/// user: the preset named in the user's own file, else the one the
/// administrator set for everybody.
/// <code>
/// GET applicationData/user/unitpreferences/1.0.0 -> { "activePreset": "imperial-us" }   ({} without a login)
/// GET unitpreferences/presets/imperial-us, or unitpreferences/active
///     -> { "name": "Imperial (US)", "categories": { "depth": { "baseUnit": "m", "targetUnit": "foot" }, ... } }
/// </code>
/// Units the server gives to a single path are not read: Ona's readouts have
/// one unit per kind of value.
/// </summary>
public sealed class UnitPreferencesApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<UnitPreferencesApi> logger)
    : IUnitPreferencesApi
{
    public async Task<ApiResult<ServerUnits>> GetAsync(CancellationToken ct = default)
    {
        var user = await Get(SignalKUrls.UserUnitPreferencesPath, root => Text(root, "activePreset"), ct);
        // A server without security, or without a login, has no user's file. A
        // link that broke must not pass for that: the units would change.
        if (!user.Success && !IsRefusal(user.StatusCode)) return Failed(user.Error, user.StatusCode);
        if (user is { Success: true, Value: { Length: > 0 } preset })
        {
            var own = await Get(SignalKUrls.UnitPreset(preset), root => Preset(root, forUser: true), ct);
            // The server too goes on to everybody's when the preset is gone.
            if (own.Success || !IsRefusal(own.StatusCode)) return own;
        }
        var active = await Get(SignalKUrls.ActiveUnitPreferencesPath, root => Preset(root, forUser: false), ct);
        return active.StatusCode == (int)HttpStatusCode.NotFound ? new ApiResult<ServerUnits>(true, null) : active;
    }

    private Task<ApiResult<T>> Get<T>(string path, Func<JsonElement, T> parse, CancellationToken ct) =>
        ResourceHttp.GetJsonAsync(http, baseUrl.Combine(path), logger, parse, ct);

    private static ApiResult<ServerUnits> Failed(string? error, int? status) => ApiResult<ServerUnits>.Fail(error, status);

    private static bool IsRefusal(int? status) => status is >= 400 and < 500;

    private static ServerUnits Preset(JsonElement root, bool forUser)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("categories", out var categories) || categories.ValueKind != JsonValueKind.Object)
            throw new JsonException("a unit preset has categories");
        var unknown = new List<string>();
        var units = ServerUnitNames.Read(
            category => categories.TryGetProperty(category, out var c) ? Text(c, "targetUnit") : null, unknown);
        return new ServerUnits(units, Text(root, "name") ?? "unnamed", forUser, string.Join(", ", unknown));
    }

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
