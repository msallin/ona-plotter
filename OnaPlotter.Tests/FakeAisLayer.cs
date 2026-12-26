using OnaPlotter.Engine.Facades;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>An AIS layer that keeps every push in <see cref="Updates"/> and
/// answers it with <see cref="Answer"/>, on a chart that is otherwise silent
/// (<see cref="Chart"/>).</summary>
internal sealed class FakeAisLayer : IAisLayer
{
    public List<AisUpdatePayload> Updates { get; } = [];

    /// <summary>Takes or refuses a push; every push is taken by default.</summary>
    public Func<AisUpdatePayload, bool> Answer { get; set; } = _ => true;

    /// <summary>How many of the next pushes are refused, whatever
    /// <see cref="Answer"/> says.</summary>
    public int Refusals { get; set; }

    /// <summary>Runs on every Harbor switch.</summary>
    public Action<bool> HarborSwitch { get; set; } = _ => { };

    public IMapLayerSource Chart { get; }

    public FakeAisLayer() => Chart = new FakeMapLayers(MapLayers.Silent with { Ais = this });

    /// <summary>The vessels of the nth push.</summary>
    public AisVesselPayload[] V(int n) => Updates[n].Vessels;

    public bool UpdateAisTargets(AisUpdatePayload update)
    {
        Updates.Add(update);
        if (Refusals == 0) return Answer(update);
        Refusals--;
        return false;
    }

    public void SetHarborMode(bool enabled) => HarborSwitch(enabled);

    public void SetAisLabelsVisible(bool visible) { }
    public bool FocusVessel(string context) => false;
    public void SetSignalKBaseUrl(string url) { }
    public void SetUnits(UnitSystem units) { }
}
