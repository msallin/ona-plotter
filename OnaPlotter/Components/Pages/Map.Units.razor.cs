using Microsoft.AspNetCore.Components;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Pages;

/// <summary>The helm's units on the Map page: its own texts and the chart's
/// labels follow a change of them.</summary>
public partial class Map
{
    [Inject] private IUnitPreferences UnitPreferences { get; set; } = null!;

    [CascadingParameter] public UnitSystem Units { get; set; } = UnitSystem.NauticalMetric;

    private UnitSystem _writtenIn = UnitSystem.NauticalMetric;

    protected override void OnParametersSet()
    {
        if (Units == _writtenIn) return;
        _writtenIn = Units;
        _displaySettings?.PushChanged();
        if (_regionEdit is not null) polygonEditStats = RegionStats(polygonEditCoords);
        if (_routeEdit is not null) routeEditStats = RouteStats(routeEditCoords);
    }
}
