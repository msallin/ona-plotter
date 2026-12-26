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

    // The presets are round in metres and miles: "250 m", "1 nm"; "820 ft".
    private string RegionRadiusLabel(double meters) => UnitSystem.IsNear(meters)
        ? $"{Units.Length.Text(meters, 0)} {Units.Length.Symbol}"
        : $"{Units.Distance.Brief(meters)} {Units.Distance.Symbol}";
}
