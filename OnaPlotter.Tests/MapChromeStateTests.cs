using OnaPlotter.Services.State;

namespace OnaPlotter.Tests;

/// <summary>
/// MapChromeState: the Map page reports its bottom-panel and anchor-drag
/// state after every render, so <see cref="MapChromeState.Changed"/> must
/// fire only on a real change, or MainLayout would re-render on every
/// chart repaint.
/// </summary>
public class MapChromeStateTests
{
    private static (MapChromeState State, Func<int> Raised) Observed()
    {
        var state = new MapChromeState();
        var raised = 0;
        state.Changed += () => raised++;
        return (state, () => raised);
    }

    [Test]
    public async Task StartsWithBothFlagsOff()
    {
        var state = new MapChromeState();
        await Assert.That(state.BottomPanelOpen).IsFalse();
        await Assert.That(state.AnchorDragging).IsFalse();
    }

    [Test]
    public async Task SetSameValues_DoesNotRaise()
    {
        var (state, raised) = Observed();
        state.Set(false, false);
        await Assert.That(raised()).IsEqualTo(0);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task SetChangedValues_StoresBothAndRaisesOnce(bool panelOpen, bool dragging)
    {
        var (state, raised) = Observed();
        state.Set(panelOpen, dragging);
        await Assert.That(state.BottomPanelOpen).IsEqualTo(panelOpen);
        await Assert.That(state.AnchorDragging).IsEqualTo(dragging);
        await Assert.That(raised()).IsEqualTo(1);
    }

    [Test]
    public async Task ChangeOfOneFlag_KeepsTheOtherAndRaises()
    {
        var (state, raised) = Observed();
        state.Set(true, true);
        state.Set(true, false);
        await Assert.That(state.BottomPanelOpen).IsTrue();
        await Assert.That(state.AnchorDragging).IsFalse();
        await Assert.That(raised()).IsEqualTo(2);
    }

    [Test]
    public async Task AnchorDragSession_RepeatedReports_RaiseOnlyOnChanges()
    {
        // An anchor drags, the helm opens the set-radius panel from the
        // alarm card, sets a wider radius (drag clears) and closes the
        // panel; the page re-renders many times in each phase.
        var (state, raised) = Observed();
        for (var i = 0; i < 4; i++) state.Set(false, true);
        for (var i = 0; i < 4; i++) state.Set(true, true);
        for (var i = 0; i < 4; i++) state.Set(true, false);
        for (var i = 0; i < 4; i++) state.Set(false, false);
        await Assert.That(raised()).IsEqualTo(4);
    }

    [Test]
    public async Task Set_WithoutSubscribers_DoesNotThrow()
    {
        var state = new MapChromeState();
        state.Set(true, true);
        await Assert.That(state.BottomPanelOpen).IsTrue();
    }
}
