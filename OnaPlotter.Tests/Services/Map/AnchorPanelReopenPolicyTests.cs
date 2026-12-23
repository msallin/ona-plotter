using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins when the Map page reopens the Set-radius panel for an anchor
/// dropped without an alarm radius: once per sighting, never fighting a
/// helm who closed it, and waiting out other edit panels.
/// </summary>
public class AnchorPanelReopenPolicyTests
{
    private const double Lat = 54.0;
    private const double Lon = 11.0;
    // ~0.000045 deg of latitude is ~5 m.
    private const double Lat5m = 54.000045;

    private static bool Tick(AnchorPanelReopenPolicy p, bool incomplete = true, double lat = Lat,
        double lon = Lon, bool panelOpen = false, bool otherEdit = false, bool raising = false) =>
        p.ShouldReopen(incomplete, incomplete ? lat : null, incomplete ? lon : null, panelOpen, otherEdit, raising);

    [Test]
    public async Task Edge_Opens_Once()
    {
        // Page reloaded mid-gap: the first tick that sees the state opens.
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p)).IsTrue();
        await Assert.That(Tick(p)).IsFalse();
        await Assert.That(Tick(p)).IsFalse();
    }

    [Test]
    public async Task Not_Incomplete_Never_Opens()
    {
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p, incomplete: false)).IsFalse();
    }

    [Test]
    public async Task Missing_Coordinates_Never_Opens()
    {
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(p.ShouldReopen(true, null, Lon, false, false, false)).IsFalse();
    }

    [Test]
    public async Task Panel_Already_Open_Consumes_The_Sighting()
    {
        // Drop -> Set radius continuation: the panel is up, and closing it
        // later must not bounce it straight back.
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p, panelOpen: true)).IsFalse();
        await Assert.That(Tick(p)).IsFalse();
    }

    [Test]
    public async Task Route_Edit_Blocks_Then_Opens_When_It_Ends()
    {
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p, otherEdit: true)).IsFalse();
        await Assert.That(Tick(p, otherEdit: true)).IsFalse();
        await Assert.That(Tick(p)).IsTrue();
        await Assert.That(Tick(p)).IsFalse();
    }

    [Test]
    public async Task Raise_In_Flight_Blocks()
    {
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p, raising: true)).IsFalse();
        // Raise confirmed: the state ends, nothing pending any more.
        await Assert.That(Tick(p, incomplete: false)).IsFalse();
        await Assert.That(Tick(p, incomplete: false)).IsFalse();
    }

    [Test]
    public async Task Dismissed_Same_Pin_Stays_Closed()
    {
        // Helm closed the panel; leaving and coming back to the Map page
        // is a new page instance, but within this page a radius set and
        // cleared again at the same pin must not reopen.
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p)).IsTrue();
        p.MarkDismissed(Lat, Lon);
        await Assert.That(Tick(p, incomplete: false)).IsFalse();
        await Assert.That(Tick(p)).IsFalse();
    }

    [Test]
    public async Task Dismissed_Then_Dropped_Again_At_The_Same_Spot_Reopens()
    {
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p)).IsTrue();
        p.MarkDismissed(Lat, Lon);
        await Assert.That(Tick(p, incomplete: false)).IsFalse();
        p.ForgetDismissal();
        await Assert.That(Tick(p)).IsTrue();
    }

    [Test]
    public async Task Dismissed_Then_ReDrop_5m_Away_Reopens()
    {
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p)).IsTrue();
        p.MarkDismissed(Lat, Lon);
        await Assert.That(Tick(p, incomplete: false)).IsFalse();
        await Assert.That(Tick(p, lat: Lat5m)).IsTrue();
    }

    [Test]
    public async Task Pin_Moves_While_Not_Armed_Counts_As_New_Sighting()
    {
        // Re-drop at a new spot from another plotter without a raise.
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p)).IsTrue();
        p.MarkDismissed(Lat, Lon);
        await Assert.That(Tick(p, lat: Lat5m)).IsTrue();
    }

    [Test]
    public async Task Gps_Jitter_Below_1m_Is_The_Same_Pin()
    {
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p)).IsTrue();
        await Assert.That(Tick(p, lat: Lat + 0.000005)).IsFalse();   // ~0.55 m
    }

    [Test]
    public async Task Incomplete_False_Then_True_Reopens()
    {
        // Radius set, later cleared again by another plotter: new sighting.
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p)).IsTrue();
        await Assert.That(Tick(p, incomplete: false)).IsFalse();
        await Assert.That(Tick(p)).IsTrue();
    }

    [Test]
    public async Task Rearm_Reopens_Once_The_Other_Edit_Ends()
    {
        // Panel auto-opened, then the helm starts a route edit: the page
        // closes the panel and re-arms; it comes back after the edit.
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p)).IsTrue();
        p.Rearm();
        await Assert.That(Tick(p, otherEdit: true)).IsFalse();
        await Assert.That(Tick(p)).IsTrue();
        await Assert.That(Tick(p)).IsFalse();
    }

    [Test]
    public async Task Rearm_Without_A_Not_Armed_Pin_Does_Nothing()
    {
        var p = new AnchorPanelReopenPolicy();
        p.Rearm();
        await Assert.That(Tick(p, incomplete: false)).IsFalse();
    }

    [Test]
    public async Task Rearm_Still_Honours_A_Dismissal()
    {
        var p = new AnchorPanelReopenPolicy();
        await Assert.That(Tick(p)).IsTrue();
        p.MarkDismissed(Lat, Lon);
        p.Rearm();
        await Assert.That(Tick(p)).IsFalse();
    }
}
