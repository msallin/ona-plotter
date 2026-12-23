using OnaPlotter.Services.Js;

namespace OnaPlotter.Engine.Facades;

/// <summary>The popup host of a chart session that was given none
/// (<see cref="MapInitRequest.Popups"/> null): it shows nothing, so the GL
/// chart's taps and hovers still work while no popup reaches a page.</summary>
public sealed class NoPopupHost : IMapPopupHost
{
    public static NoPopupHost Instance { get; } = new();

    private NoPopupHost()
    {
    }

    public void Attach(IMapPopupControl control)
    {
    }

    public void Detach(IMapPopupControl control)
    {
    }

    public void Show(int id, MapAnchored content)
    {
    }

    public void Hide(int id)
    {
    }
}
