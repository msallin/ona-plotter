using Microsoft.AspNetCore.Components;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components;

/// <summary>
/// Hands the units to every component that asks:
/// <code>[CascadingParameter] public UnitSystem Units { get; set; } = UnitSystem.NauticalMetric;</code>
/// Each is drawn again when the units change, and only then.
/// </summary>
public static class CascadingUnits
{
    public static CascadingValueSource<UnitSystem> Of(IUnitPreferences preferences)
    {
        var shown = preferences.Current;
        var source = new CascadingValueSource<UnitSystem>(shown, isFixed: false);
        preferences.Changed += () =>
        {
            if (preferences.Current == shown) return;
            shown = preferences.Current;
            _ = source.NotifyChangedAsync(shown);
        };
        return source;
    }
}
