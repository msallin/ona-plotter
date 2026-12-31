using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// The exact limits of the roster's rules, at given instants: which of two
/// values counts, how long an unconfirmed one does, and when a missing radar
/// goes. What the manager makes of them is in
/// <see cref="RadarOverlayManagerTests"/>.
/// </summary>
public class RadarRosterTests
{
    private static readonly DateTime T0 = TestClock.FixedUtcNow;

    private readonly RadarStateStore _store = new(new FakeTimeProvider(), new FakeBaseUrl());
    private readonly RadarRoster _roster;

    public RadarRosterTests() => _roster = new RadarRoster(_store);

    private void List(DateTime at, params RadarInfo[] radars) =>
        _roster.ApplyList(new RadarList("3.4.0", radars), at, _store.Losses, at);

    private static RadarInfo Radar(string id = "nav1", string? status = "standby", int? range = 1852) =>
        new() { Id = id, Name = id, Status = status, Range = range };

    [Test]
    [Arguments(-1, 1852)]
    [Arguments(0, 3704)]
    [Arguments(1, 3704)]
    public async Task A_Stream_Value_As_Old_As_The_Rest_Read_Is_The_Newer(int streamAfterRestMs, int expected)
    {
        _store.ApplyRange("nav1", 3704, T0.AddMilliseconds(streamAfterRestMs));

        List(T0, Radar());

        await Assert.That(_roster.Find("nav1")!.Range).IsEqualTo(expected);
    }

    [Test]
    [Arguments(0, "standby")]
    [Arguments(1, null)]
    public async Task An_Unconfirmed_Status_Counts_Through_The_Whole_Live_Window(int msPastWindow, string? expected)
    {
        List(T0, Radar());
        var now = T0 + RadarOverlayManager.StreamLiveWindow + TimeSpan.FromMilliseconds(msPastWindow);

        _roster.ApplyFailedList(now, now);

        await Assert.That(_roster.Find("nav1")!.Status).IsEqualTo(expected);
    }

    [Test]
    public async Task Only_A_Read_Lets_An_Unconfirmed_Status_Go()
    {
        List(T0, Radar());
        var later = T0 + 2 * RadarOverlayManager.StreamLiveWindow;
        _store.ApplyAntennaForward("nav1", -3, later);

        _roster.ApplyStream(T0, later);

        await Assert.That((_roster.Find("nav1")!.Status, _roster.Find("nav1")!.AntennaForward)).IsEqualTo(("standby", -3d));
    }

    [Test]
    public async Task A_State_That_Was_Read_Before_The_Held_One_Changes_Nothing()
    {
        List(T0, Radar());
        var before = _roster.Radars;

        _roster.ApplyStates([("nav1", new RadarLiveState("transmit", 926))], T0.AddSeconds(-1), _store.Losses, T0);

        await Assert.That(_roster.Radars).IsSameReferenceAs(before);
    }

    [Test]
    public async Task States_Change_Only_The_Radars_They_Name()
    {
        List(T0, Radar("b"), Radar("a"), Radar("c"));
        var before = _roster.Radars;
        var at = T0.AddSeconds(1);

        _roster.ApplyStates([("c", new RadarLiveState("transmit", 926)), ("a", new RadarLiveState("off", 1852)),
            ("gone", new RadarLiveState("transmit", 926))], at, _store.Losses, at);

        await Assert.That(string.Join(", ", _roster.Radars.Select(r => $"{r.Id} {r.Status}")))
            .IsEqualTo("a off, b standby, c transmit");
        await Assert.That(_roster.Radars[1]).IsSameReferenceAs(before[1]);
        // Whoever still renders the list from before sees no change in it.
        await Assert.That(before.All(r => r.Status == "standby")).IsTrue();
    }

    [Test]
    [Arguments(-1, true)]
    [Arguments(0, false)]
    public async Task A_Missing_Radar_Goes_With_A_Read_The_Whole_Grace_Later(int msPastGrace, bool stays)
    {
        List(T0, Radar());
        List(T0);

        List(T0 + RadarOverlayManager.PruneAfter + TimeSpan.FromMilliseconds(msPastGrace));

        await Assert.That(_roster.Find("nav1") is not null).IsEqualTo(stays);
        await Assert.That(_roster.HasMissing).IsEqualTo(stays);
    }

    [Test]
    [Arguments(-1, false, false)]
    [Arguments(0, false, true)]
    [Arguments(-1, true, false)]
    [Arguments(0, true, true)]
    public async Task A_Radar_Is_New_If_The_Stream_Named_It_Since_The_List_Read_Began(int msAfterStart, bool byRange, bool isNew)
    {
        var at = T0.AddMilliseconds(msAfterStart);
        if (byRange) _store.ApplyRange("nav1", 1852, at);
        else _store.ApplyPower("nav1", 1, at);

        await Assert.That(_roster.StreamNamesUnlisted(T0)).IsEqualTo(isNew);
        await Assert.That(_roster.ApplyStream(T0, T0)).IsEqualTo(isNew);
        // Before the first list there is nothing it could be missing from.
        await Assert.That(_roster.StreamNamesUnlisted(null)).IsFalse();
        await Assert.That(_roster.ApplyStream(null, T0)).IsFalse();
    }

    [Test]
    public async Task An_Entry_Without_An_Id_Is_Left_Out()
    {
        List(T0, Radar(""), Radar());

        await Assert.That(_roster.Radars.Select(r => r.Id)).IsEquivalentTo(["nav1"]);
    }
}
