using System.Text.Json;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>The built-in charts, then the server's.</summary>
public sealed class ChartAnswer : List<SignalkChart>
{
    /// <summary>The server's list could not be read, so its charts are missing
    /// here. False where the server has none.</summary>
    public bool Failed { get; init; }
}

/// <summary>
/// Reads available chart layers from the SignalK server, prefixed by
/// the built-in basemaps. Server failures degrade to the built-ins
/// alone; only caller cancellation throws.
/// </summary>
public interface IChartApi
{
    Task<ChartAnswer> GetAllAsync(CancellationToken ct = default);

    /// <summary>The chart a <c>resources.charts.{id}</c> delta describes, as
    /// <see cref="GetAllAsync"/> would list it; null for one it would leave out.</summary>
    SignalkChart? Read(string id, JsonElement value);

    /// <summary>The built-in charts <see cref="GetAllAsync"/> starts with
    /// now.</summary>
    IReadOnlyList<SignalkChart> BuiltIns { get; }

    /// <summary><see cref="BuiltIns"/> changed: the vector base map got
    /// another tile address.</summary>
    event Action? BuiltInsChanged;
}
