using OnaPlotter.Services.Js;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The page's callbacks for a chart engine that runs in .NET (contract
/// §10, the GL chart's <see cref="IMapPageCallbacks"/>). Each member is the
/// page's <c>[JSInvokable]</c> of the same name and signature, which the
/// Leaflet chart calls through <c>dotNetRef</c>: the interface binds to
/// those methods, so both engines reach one body and nothing is forwarded
/// twice. <c>MapPageCallbacksTests</c> pins that every member is such a
/// <c>[JSInvokable]</c>. The page hands itself to the engine in
/// <see cref="MapInitRequest.Callbacks"/>, with its edit state
/// (<see cref="MapInitRequest.Edits"/>, which holds back the GL context
/// menu while an edit owns the presses).
/// </summary>
public partial class Map : IMapPageCallbacks
{
}
