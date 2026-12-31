using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary><see cref="IChartApi"/> that lists the charts it was given.</summary>
internal sealed class FakeChartApi(params SignalkChart[] charts) : IChartApi
{
    public Task<ChartAnswer> GetAllAsync(CancellationToken ct = default) => Task.FromResult<ChartAnswer>([.. charts]);
    public SignalkChart? Read(string id, System.Text.Json.JsonElement value) => null;
    public IReadOnlyList<SignalkChart> BuiltIns => [.. charts.Where(c => OnaPlotter.Utilities.BuiltInCharts.IsBuiltIn(c.Identifier))];
    public event Action? BuiltInsChanged { add { } remove { } }
}
