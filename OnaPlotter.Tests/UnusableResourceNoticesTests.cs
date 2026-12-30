using OnaPlotter.Services;
using OnaPlotter.Tests.Services.Resources;

namespace OnaPlotter.Tests;

/// <summary>What becomes of a route, waypoint or note that the server changes
/// to data Ona cannot use, and what the helm is told of it.</summary>
public class UnusableResourceNoticesTests
{
    private const string GoodRoute = """{"name":"Home","feature":{"type":"Feature","geometry":{"type":"LineString","coordinates":[[13.4,52.5],[13.5,52.6]]}}}""";
    private const string GoodNote = """{"title":"Reef","position":{"latitude":24.7,"longitude":-81.1}}""";
    private const string GoodWaypoint = """{"name":"MOB","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[8.5,47.4]}}}""";

    private readonly ResourceServer _server = new();
    private readonly ToastService _toasts = new(TestClock.New());
    private readonly UnusableResourceNotices _notices;

    public UnusableResourceNoticesTests() => _notices = new UnusableResourceNotices(_server.Store, _toasts);

    [After(Test)]
    public async Task Dispose()
    {
        _notices.Dispose();
        await _server.Store.DisposeAsync();
    }

    private string Notice() => _toasts.Active.SingleOrDefault()?.Message ?? "";

    private void Tap() => _toasts.Dismiss(_toasts.Active.Single().Id);

    [Test]
    [Arguments("routes", GoodRoute, "42", "", "route Home (no longer shown)")]
    [Arguments("routes", GoodRoute, """{"feature":{"geometry":{"type":"Polygon","coordinates":[]}}}""", "", "route Home (no longer shown)")]
    [Arguments("routes", GoodRoute, """{"name":"Home","feature":{"type":"Feature"}}""", ".feature.geometry", "route Home (no longer shown)")]
    [Arguments("routes", """{"feature":{"geometry":{"type":"LineString","coordinates":[]}}}""", "42", "", "route x1 (no longer shown)")]
    [Arguments("notes", GoodNote, """{"title":"Rocks"}""", "", "note Reef (no longer shown)")]
    [Arguments("waypoints", GoodWaypoint, "42", "", "waypoint MOB (still shown as it was)")]
    [Arguments("waypoints", GoodWaypoint, """{"name":"MOB"}""", "", "waypoint MOB (still shown as it was)")]
    public async Task AnUpdateOfNoUse_IsTold_UntilThereIsAUsableOne(
        string type, string good, string bad, string removedField, string told)
    {
        var store = _server.Store;
        int Held() => store.Routes.Count + store.Notes.Count + store.Waypoints.Count(w => w.Latitude is 47.4);
        _server.Push(type, "x1", good);
        await Assert.That((Held(), Notice())).IsEqualTo((1, ""));

        _server[type]["x1"] = bad;
        _server.Delta(type, "x1" + removedField, removedField == "" ? bad : "null");
        await Assert.That(Notice()).IsEqualTo("Changed on the server to something Ona cannot show: " + told);
        await Assert.That(Held()).IsEqualTo(told.Contains("still") ? 1 : 0);

        // Another field of it does not make the old version the server's.
        _server.Delta(type, "x1.description", "\"Text\"");
        if (store.ReRead is { } reRead) await reRead;
        await Assert.That(Notice()).EndsWith(told);

        _server.Push(type, "x1", good);
        await Assert.That((Held(), Notice())).IsEqualTo((1, ""));
    }

    [Test]
    public async Task ATappedNotice_ComesBackOnlyForAnother()
    {
        foreach (var id in new[] { "r1", "r2" }) _server.Push("routes", id, GoodRoute.Replace("Home", id));
        _server.Push("routes", "r1", "42");
        Tap();
        _server.Push("routes", "r1", "43");
        await Assert.That(Notice()).IsEqualTo("");

        _server.Push("routes", "r2", "42");
        await Assert.That(Notice()).EndsWith(": route r2 (no longer shown)");
    }

    [Test]
    public async Task OneThatWasNeverHere_IsNotTold_AndADeletedOneNoLonger()
    {
        // A note may be to a region instead of a position: that is no fault.
        _server.Push("notes", "n1", """{"title":"Of a region"}""");
        await Assert.That(Notice()).IsEqualTo("");

        _server.Push("notes", "n1", GoodNote);
        _server.Push("notes", "n1", "42");
        _server.Push("notes", "n1", "null");
        await Assert.That(Notice()).IsEqualTo("");
    }

    [Test]
    [Arguments("routes", GoodRoute, """{"name":"Home"}""", "route Home (no longer shown)")]
    [Arguments("notes", GoodNote, "42", "note Reef (no longer shown)")]
    [Arguments("waypoints", GoodWaypoint, "42", "waypoint MOB (still shown as it was)")]
    [Arguments("waypoints", GoodWaypoint, """{"name":"MOB"}""", "waypoint MOB (still shown as it was)")]
    public async Task AChangeWhileTheLinkWasDown_IsToldByTheList_UntilTheServerDeletesIt(
        string type, string good, string bad, string told)
    {
        _server.Push(type, "x1", good);
        _server[type]["x1"] = bad;
        // Twice: what the first left must not go with the second.
        await _server.Store.RefreshAllAsync();
        await _server.Store.RefreshAllAsync();
        await Assert.That(Notice()).EndsWith(told);
        await Assert.That(_server.Store.Waypoints.Count(w => w.Latitude is 47.4)).IsEqualTo(type == "waypoints" ? 1 : 0);

        _server[type].Clear();
        await _server.Store.RefreshAllAsync();
        await Assert.That(Notice()).IsEqualTo("");
        await Assert.That(_server.Store.Waypoints.Count).IsEqualTo(0);
    }

    [Test]
    public async Task WhatHappenedBeforeTheNotices_IsToldToo()
    {
        _server.Push("routes", "r1", GoodRoute);
        _server.Push("routes", "r1", "42");
        var toasts = new ToastService(TestClock.New());

        using var late = new UnusableResourceNotices(_server.Store, toasts);

        await Assert.That(toasts.Active.Single().Message).EndsWith("route Home (no longer shown)");
    }
}
