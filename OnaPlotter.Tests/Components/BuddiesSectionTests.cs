using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Buddy-MMSI exact-match behaviour: if the lookup falls back to
/// Contains(), a buddy name can false-match another vessel's MMSI.
/// These tests pin the correct behaviour.
/// </summary>
public class BuddiesSectionTests
{
    private static SignalkBuddy Buddy(string urn, string name) => new(urn, name);

    private static VesselListEntry Vessel(string ctx, string name, string? mmsi, double? distNm = null) =>
        new(Context: ctx, DisplayName: name, Mmsi: mmsi,
            CpaNm: null, TcpaMin: null, DistanceNm: distNm, Bearing: null,
            SogKn: null, IsBuddy: true,
            ColregsLabel: null, ColregsRole: Colregs.Role.None);

    // Sections start collapsed; expand before asserting on inner rows.
    private static void Expand(IRenderedComponent<BuddiesSection> cut) =>
        cut.Find(".section-toggle").Click();

    [Test]
    public async Task Collapsed_TheVesselListIsNotAskedFor()
    {
        using var ctx = new Bunit.BunitContext();
        int asked = 0;
        ctx.Render<BuddiesSection>(p => p
            .Add(x => x.Buddies, new[] { Buddy("urn:mrn:imo:mmsi:1234", "Friend") })
            .Add(x => x.Vessels, () => { asked++; return []; }));

        await Assert.That(asked).IsEqualTo(0);
    }

    [Test]
    public async Task BuddyWithNoMatchingVessel_Shows_NotInAisRange()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<BuddiesSection>(p => p
            .Add(x => x.Buddies, new[] { Buddy("urn:mrn:imo:mmsi:1234", "Friend") })
            .Add(x => x.Vessels, () => []));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("Friend");
        await Assert.That(cut.Markup).Contains("Not in AIS range");
    }

    [Test]
    public async Task BuddyWithMatchingMmsi_Shows_Distance()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<BuddiesSection>(p => p
            .Add(x => x.Buddies, new[] { Buddy("urn:mrn:imo:mmsi:1234", "Friend") })
            .Add(x => x.Vessels, () => [
                Vessel("vessels.urn:mrn:imo:mmsi:1234", "Friend Live", "1234", distNm: 2.4)]));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("2.4 nm");
        await Assert.That(cut.Markup).DoesNotContain("Not in AIS range");
    }

    [Test]
    public async Task BuddyNameContainingOtherMmsi_Does_Not_FalseMatch()
    {
        // A buddy's name contains "1234" as a substring. A Contains-based
        // lookup would match a different vessel whose MMSI happens to be
        // 1234; the match must be on the exact MMSI.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<BuddiesSection>(p => p
            .Add(x => x.Buddies, new[] { Buddy("urn:mrn:imo:mmsi:9999", "Boat 1234 Doe") })
            .Add(x => x.Vessels, () => [
                Vessel("vessels.urn:mrn:imo:mmsi:1234", "Different Boat", "1234", distNm: 5.0)]));
        Expand(cut);

        // Different vessel's distance must NOT leak into the buddy row.
        await Assert.That(cut.Markup).Contains("Boat 1234 Doe");
        await Assert.That(cut.Markup).Contains("Not in AIS range");
        await Assert.That(cut.Markup).DoesNotContain("5.0 nm");
    }

    // Boats without an MMSI: nothing but the URN tells them apart.
    [Test]
    public async Task TwoBuddiesWithTheSameName_AreTwoRows_AlsoWhenRenderedAgain()
    {
        using var ctx = new Bunit.BunitContext();
        SignalkBuddy[] tenders = [Buddy("urn:mrn:signalk:uuid:1", "Tender"), Buddy("urn:mrn:signalk:uuid:2", "Tender")];
        var cut = ctx.Render<BuddiesSection>(p => p
            .Add(x => x.Buddies, tenders)
            .Add(x => x.Vessels, () => []));
        Expand(cut);
        cut.Render(p => p.Add(x => x.Buddies, [.. tenders.Reverse()]));

        await Assert.That(cut.FindAll(".vessel-buddy").Count).IsEqualTo(2);
    }

    // null is a tap; a row is a role="button", so Enter and Space tap it too.
    [Test]
    [Arguments(null, true)]
    [Arguments("Enter", true)]
    [Arguments(" ", true)]
    [Arguments("a", false)]
    public async Task ARow_FocusesTheBuddyInRange_ByTapOrKey(string? key, bool focuses)
    {
        using var ctx = new Bunit.BunitContext();
        var focused = new List<string>();
        var cut = ctx.Render<BuddiesSection>(p => p
            .Add(x => x.Buddies, new[] { Buddy("urn:mrn:imo:mmsi:1234", "Friend") })
            .Add(x => x.Vessels, () => [Vessel("vessels.urn:mrn:imo:mmsi:1234", "Friend", "1234")])
            .Add(x => x.OnFocus, focused.Add));
        Expand(cut);

        if (key is null) cut.Find(".vessel-buddy").Click();
        else cut.Find(".vessel-buddy").KeyDown(new KeyboardEventArgs { Key = key });

        await Assert.That(focused).IsEquivalentTo(focuses ? ["vessels.urn:mrn:imo:mmsi:1234"] : Array.Empty<string>());
    }

    [Test]
    public async Task ARow_OfABuddyOutOfRange_HasNothingToFocus()
    {
        using var ctx = new Bunit.BunitContext();
        var focused = new List<string>();
        var cut = ctx.Render<BuddiesSection>(p => p
            .Add(x => x.Buddies, new[] { new SignalkBuddy("urn:mrn:signalk:uuid:1", "Tender") })
            .Add(x => x.Vessels, () => [])
            .Add(x => x.OnFocus, focused.Add));
        Expand(cut);

        cut.Find(".vessel-buddy").Click();
        cut.Find(".vessel-buddy").KeyDown(new KeyboardEventArgs { Key = "Enter" });

        await Assert.That(focused).IsEmpty();
    }

    [Test]
    public async Task No_Refresh_Button_In_Section()
    {
        // No in-panel Refresh button: the page reads the buddy list again
        // whenever it may have changed, so the button is visual noise. If
        // one is wanted, ship an explicit Parameter + test rather than
        // letting this title leak back in.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<BuddiesSection>(p => p
            .Add(x => x.Buddies, new[] { Buddy("urn:mrn:imo:mmsi:1", "A") })
            .Add(x => x.Vessels, () => []));

        await Assert.That(cut.FindAll("button[title='Re-fetch the buddy list from the plugin']").Count)
            .IsEqualTo(0);
    }

    [Test]
    public async Task InKilometres_TheDistanceAndSpeedAre()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.ShowIn(UnitSystem.Metric);
        var cut = ctx.Render<BuddiesSection>(p => p
            .Add(x => x.Buddies, new[] { Buddy("urn:mrn:imo:mmsi:1234", "Friend") })
            .Add(x => x.Vessels, () => [Vessel("vessels.urn:mrn:imo:mmsi:1234", "Friend", "1234", distNm: 2) with { SogKn = 5 }]));
        Expand(cut);
        await Assert.That(cut.Find(".chart-desc").TextContent).Contains("3.7 km");
        await Assert.That(cut.Find(".chart-desc").TextContent).Contains("9.3 km/h");
    }
}
