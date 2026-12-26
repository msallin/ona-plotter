using OnaPlotter.Services.Api;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Units a test sets by hand.</summary>
internal sealed class FakeUnitPreferences(UnitSystem? units = null) : IUnitPreferences
{
    public UnitSystem Current { get; private set; } = units ?? UnitSystem.NauticalMetric;
    public ServerUnits? Server { get; set; }
    public ServerUnitsState State { get; set; }
    public int Refreshes { get; private set; }

    public event Action? Changed;

    public void Set(UnitSystem units)
    {
        Current = units;
        Changed?.Invoke();
    }

    public Task RefreshAsync()
    {
        Refreshes++;
        Changed?.Invoke();
        return Task.CompletedTask;
    }
}
