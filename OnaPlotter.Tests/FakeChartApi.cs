using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary><see cref="IChartApi"/> that lists the charts it was given.</summary>
internal sealed class FakeChartApi(params SignalkChart[] charts) : IChartApi
{
    public Task<List<SignalkChart>> GetAllAsync(CancellationToken ct = default) => Task.FromResult(charts.ToList());
    public IReadOnlyList<SignalkChart> BuiltIns => [.. charts.Where(c => OnaPlotter.Utilities.BuiltInCharts.IsBuiltIn(c.Identifier))];
    public event Action? BuiltInsChanged { add { } remove { } }
}
