using OnaPlotter.Services.State;

namespace OnaPlotter.Tests;

/// <summary>
/// MapBottomPanelState: the Map page reports whether a bottom edit panel
/// is open after every render, so <see cref="MapBottomPanelState.Changed"/>
/// must fire only on a real change, or MainLayout would re-render on
/// every chart repaint.
/// </summary>
public class MapBottomPanelStateTests
{
    private static (MapBottomPanelState State, Func<int> Raised) Observed()
    {
        var state = new MapBottomPanelState();
        var raised = 0;
        state.Changed += () => raised++;
        return (state, () => raised);
    }

    [Test]
    public async Task StartsClosed()
    {
        await Assert.That(new MapBottomPanelState().Open).IsFalse();
    }

    [Test]
    public async Task SetFalse_WhenClosed_DoesNotRaise()
    {
        var (state, raised) = Observed();
        state.Set(false);
        await Assert.That(state.Open).IsFalse();
        await Assert.That(raised()).IsEqualTo(0);
    }

    [Test]
    public async Task SetTrue_WhenClosed_OpensAndRaisesOnce()
    {
        var (state, raised) = Observed();
        state.Set(true);
        await Assert.That(state.Open).IsTrue();
        await Assert.That(raised()).IsEqualTo(1);
    }

    [Test]
    public async Task SetFalse_WhenOpen_ClosesAndRaises()
    {
        var (state, raised) = Observed();
        state.Set(true);
        state.Set(false);
        await Assert.That(state.Open).IsFalse();
        await Assert.That(raised()).IsEqualTo(2);
    }

    [Test]
    public async Task EditSession_RepeatedReports_RaiseOnlyOnOpenAndClose()
    {
        // A route edit: the page re-renders many times while waypoints
        // are added, reporting true each time, then Save / Cancel and
        // the page's later renders report false.
        var (state, raised) = Observed();
        state.Set(false);
        for (var i = 0; i < 5; i++) state.Set(true);
        for (var i = 0; i < 3; i++) state.Set(false);
        await Assert.That(state.Open).IsFalse();
        await Assert.That(raised()).IsEqualTo(2);
    }

    [Test]
    public async Task Set_WithoutSubscribers_DoesNotThrow()
    {
        var state = new MapBottomPanelState();
        state.Set(true);
        await Assert.That(state.Open).IsTrue();
    }
}
