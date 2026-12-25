using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The page's callbacks for the chart engine (contract §10). It hands
/// itself to the engine in <see cref="MapInitRequest.Callbacks"/>, with its
/// edit state (<see cref="MapInitRequest.Edits"/>, which holds back the
/// chart's context menu while an edit owns the presses).
/// </summary>
public partial class Map : IMapPageCallbacks
{
}
