using OnaPlotter.Services.State;

namespace OnaPlotter.Tests;

/// <summary>
/// MapEditingState: the Map page reports its edit mode after every
/// render, so <see cref="MapEditingState.Changed"/> must fire only on a
/// real change, or MainLayout would re-render on every chart repaint.
/// </summary>
public class MapEditingStateTests
{
    private static (MapEditingState State, Func<int> Raised) Observed()
    {
        var state = new MapEditingState();
        var raised = 0;
        state.Changed += () => raised++;
        return (state, () => raised);
    }

    [Test]
    public async Task StartsInactive()
    {
        await Assert.That(new MapEditingState().Active).IsFalse();
    }

    [Test]
    public async Task SetFalse_WhenInactive_DoesNotRaise()
    {
        var (state, raised) = Observed();
        state.Set(false);
        await Assert.That(state.Active).IsFalse();
        await Assert.That(raised()).IsEqualTo(0);
    }

    [Test]
    public async Task SetTrue_WhenInactive_ActivatesAndRaisesOnce()
    {
        var (state, raised) = Observed();
        state.Set(true);
        await Assert.That(state.Active).IsTrue();
        await Assert.That(raised()).IsEqualTo(1);
    }

    [Test]
    public async Task SetFalse_WhenActive_DeactivatesAndRaises()
    {
        var (state, raised) = Observed();
        state.Set(true);
        state.Set(false);
        await Assert.That(state.Active).IsFalse();
        await Assert.That(raised()).IsEqualTo(2);
    }

    [Test]
    public async Task EditSession_RepeatedReports_RaiseOnlyOnEnterAndLeave()
    {
        // A route edit: the page re-renders many times while waypoints
        // are added, reporting true each time, then Save / Cancel and
        // the page's later renders report false.
        var (state, raised) = Observed();
        state.Set(false);
        for (var i = 0; i < 5; i++) state.Set(true);
        for (var i = 0; i < 3; i++) state.Set(false);
        await Assert.That(state.Active).IsFalse();
        await Assert.That(raised()).IsEqualTo(2);
    }

    [Test]
    public async Task Set_WithoutSubscribers_DoesNotThrow()
    {
        var state = new MapEditingState();
        state.Set(true);
        await Assert.That(state.Active).IsTrue();
    }
}
