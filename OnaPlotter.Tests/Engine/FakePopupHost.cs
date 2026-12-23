using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests.Engine;

/// <summary>The page's popup host, recorded.</summary>
internal sealed class FakePopupHost : IMapPopupHost
{
    public IMapPopupControl? Control { get; private set; }
    public List<(int Id, MapAnchored Content)> Shown { get; } = [];
    public List<int> Hidden { get; } = [];
    public int Detaches { get; private set; }

    public void Attach(IMapPopupControl control) => Control = control;

    public void Detach(IMapPopupControl control)
    {
        if (ReferenceEquals(Control, control)) Control = null;
        Detaches++;
    }

    public void Show(int id, MapAnchored content) => Shown.Add((id, content));

    public void Hide(int id) => Hidden.Add(id);

    public (int Id, MapAnchored Content) Last => Shown[^1];
}
