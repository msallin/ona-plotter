using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Places;
using OnaPlotter.Services.Resources;
using OnaPlotter.Tests.Services.Resources;

namespace OnaPlotter.Tests.Services.Places;

public class OwnPlacesSearchTests
{
    [Test]
    public async Task TryMapWaypoint_Maps_Well_Formed()
    {
        var w = new SignalkWaypoint
        {
            Id = "wpt1",
            Name = "Anchorage Cay",
            Latitude = 24.7,
            Longitude = -81.1,
        };
        var r = OwnPlacesSearch.TryMapWaypoint(w);
        await Assert.That(r).IsNotNull();
        await Assert.That(r!.Source).IsEqualTo(PlaceSource.Waypoint);
        await Assert.That(r.Lat).IsEqualTo(24.7);
        await Assert.That(r.Lon).IsEqualTo(-81.1);
    }

    [Test]
    public async Task TryMapWaypoint_Null_When_Name_Or_Coords_Missing()
    {
        var noName = new SignalkWaypoint { Id = "x", Latitude = 0, Longitude = 0 };
        await Assert.That(OwnPlacesSearch.TryMapWaypoint(noName)).IsNull();

        var noLat = new SignalkWaypoint { Id = "x", Name = "Foo", Longitude = 0 };
        await Assert.That(OwnPlacesSearch.TryMapWaypoint(noLat)).IsNull();
    }

    [Test]
    public async Task TryMapNote_Maps_Title_And_Position()
    {
        var n = new SignalkNote
        {
            Id = "n1",
            Title = "Watch the rocks",
            Position = new NotePosition { Latitude = 47.4, Longitude = 8.5 },
        };
        var r = OwnPlacesSearch.TryMapNote(n);
        await Assert.That(r).IsNotNull();
        await Assert.That(r!.Source).IsEqualTo(PlaceSource.Note);
        await Assert.That(r.Name).IsEqualTo("Watch the rocks");
    }

    [Test]
    public async Task TryMapNote_Null_When_No_Position()
    {
        var n = new SignalkNote { Id = "n", Title = "Floating note" };
        await Assert.That(OwnPlacesSearch.TryMapNote(n)).IsNull();
    }

    [Test]
    public async Task TryMapRegion_Centroids_The_First_Outer_Ring()
    {
        // Square from (0,0) to (10,10), expected centroid (5, 5).
        // OuterRings stores [lat, lon].
        var r = new SignalkRegion
        {
            Id = "rg",
            Name = "Restricted",
            OuterRings = new List<double[][]>
            {
                new[]
                {
                    new[] { 0.0,  0.0 },
                    new[] { 0.0,  10.0 },
                    new[] { 10.0, 10.0 },
                    new[] { 10.0, 0.0 },
                },
            },
        };
        var mapped = OwnPlacesSearch.TryMapRegion(r);
        await Assert.That(mapped).IsNotNull();
        await Assert.That(mapped!.Lat).IsEqualTo(5.0);
        await Assert.That(mapped.Lon).IsEqualTo(5.0);
        await Assert.That(mapped.Source).IsEqualTo(PlaceSource.Region);
    }

    [Test]
    [Arguments(181.0, -179.0)]
    [Arguments(-181.0, 179.0)]
    [Arguments(180.0, 180.0)]
    public async Task APlaceStoredPast180Degrees_IsFoundWhereItLies(double stored, double found)
    {
        var waypoint = OwnPlacesSearch.TryMapWaypoint(
            new SignalkWaypoint { Id = "w", Name = "Taveuni", Latitude = -16.8, Longitude = stored });
        var note = OwnPlacesSearch.TryMapNote(
            new SignalkNote { Id = "n", Title = "Taveuni", Position = new NotePosition { Latitude = -16.8, Longitude = stored } });

        await Assert.That(waypoint!.Lon).IsEqualTo(found).Within(1e-9);
        await Assert.That(note!.Lon).IsEqualTo(found).Within(1e-9);
    }

    [Test]
    [Arguments(91.0, 0.0)]
    [Arguments(double.NaN, 0.0)]
    [Arguments(0.0, double.PositiveInfinity)]
    public async Task APlaceThatIsNowhere_IsNotFound(double lat, double lon)
    {
        await Assert.That(OwnPlacesSearch.TryMapWaypoint(
            new SignalkWaypoint { Id = "w", Name = "Nowhere", Latitude = lat, Longitude = lon })).IsNull();
        await Assert.That(OwnPlacesSearch.TryMapNote(
            new SignalkNote { Id = "n", Title = "Nowhere", Position = new NotePosition { Latitude = lat, Longitude = lon } })).IsNull();
    }

    [Test]
    [Arguments(179.0, -177.0, -179.0)]
    [Arguments(179.0, 183.0, -179.0)]
    [Arguments(177.0, -179.0, 179.0)]
    public async Task ARegionAcrossTheAntimeridian_IsFoundInItsMiddle(double west, double east, double middle)
    {
        var mapped = OwnPlacesSearch.TryMapRegion(new SignalkRegion
        {
            Id = "rg",
            Name = "Reef",
            OuterRings = [[[-18.0, west], [-18.0, east], [-16.0, east], [-16.0, west]]],
        });

        await Assert.That(mapped!.Lat).IsEqualTo(-17.0).Within(1e-9);
        await Assert.That(mapped.Lon).IsEqualTo(middle).Within(1e-9);
    }

    [Test]
    public async Task TryMapRegion_Null_When_No_Outer_Rings()
    {
        var r = new SignalkRegion { Id = "rg", Name = "Empty" };
        await Assert.That(OwnPlacesSearch.TryMapRegion(r)).IsNull();
    }

    private readonly FakeWaypointApi _waypoints = new();
    private readonly FakeNoteApi _notes = new();
    private readonly FakeRegionApi _regions = new();
    private readonly ResourceStore _store;
    private readonly OwnPlacesSearch _search;

    public OwnPlacesSearchTests()
    {
        _store = new ResourceStore(new FakeRouteApi(), _waypoints, _notes, _regions,
            ResourceStoreTests.NewStubClient(), NullLogger<ResourceStore>.Instance, TimeProvider.System);
        _search = new OwnPlacesSearch(_store);
    }

    [After(Test)]
    public async Task DisposeStore() => await _store.DisposeAsync();

    private static SignalkWaypoint Waypoint(string id, string name) =>
        new() { Id = id, Name = name, Latitude = 24.7, Longitude = -81.1 };

    private static SignalkRegion Region(string name) =>
        new() { Id = "g1", Name = name, OuterRings = [[[47.0, 8.0], [47.1, 8.0], [47.1, 8.1], [47.0, 8.0]]] };

    private async Task<string[]> FindAsync(string query) =>
        [.. (await _search.SearchAsync(query)).Select(r => $"{r.Source} {r.Name}")];

    [Test]
    [Arguments("bay", new[] { "Waypoint Bay of Pigs", "Note Shoal in the bay", "Region Tampa Bay" })]
    [Arguments(" MARATHON ", new[] { "Waypoint Marathon Marina" })]
    [Arguments("", new string[0])]
    [Arguments("   ", new string[0])]
    public async Task Finds_Every_Kind_By_A_Part_Of_The_Name(string query, string[] found)
    {
        _waypoints.Waypoints.AddRange([Waypoint("w1", "Bay of Pigs"), Waypoint("w2", "Marathon Marina"),
            new SignalkWaypoint { Id = "w3", Latitude = 24.7, Longitude = -81.1 }]);
        _notes.Notes.Add(new SignalkNote
            { Id = "n1", Title = "Shoal in the bay", Position = new NotePosition { Latitude = 47.4, Longitude = 8.5 } });
        _regions.Regions.Add(Region("Tampa Bay"));
        await _store.RefreshAllAsync();

        await Assert.That(await FindAsync(query)).IsEquivalentTo(found, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Finds_At_Most_Ten()
    {
        _waypoints.Waypoints.AddRange(Enumerable.Range(1, 12).Select(i => Waypoint($"w{i}", $"Buoy {i}")));
        await _store.RefreshAllAsync();
        await Assert.That((await FindAsync("buoy")).Length).IsEqualTo(10);
    }

    [Test]
    public async Task Finds_What_Another_Plotter_Changed_At_Once()
    {
        _regions.Regions.Add(Region("Reef"));
        await _store.RefreshAllAsync();
        await Assert.That(await FindAsync("reef")).IsEquivalentTo(["Region Reef"]);

        PushRegion("""
            {"name":"Shoal","feature":{"type":"Feature","geometry":{"type":"Polygon",
             "coordinates":[[[8.0,47.0],[8.0,47.1],[8.1,47.1],[8.0,47.0]]]}}}
            """);
        await Assert.That(await FindAsync("reef")).IsEmpty();
        await Assert.That(await FindAsync("shoal")).IsEquivalentTo(["Region Shoal"]);

        PushRegion("null");
        await Assert.That(await FindAsync("shoal")).IsEmpty();

        void PushRegion(string json) =>
            _store.HandleResourceDelta("regions", "g1", JsonDocument.Parse(json).RootElement);
    }

    [Test]
    public async Task A_Search_Right_After_The_Start_Waits_For_The_First_Lists()
    {
        var arrived = new TaskCompletionSource();
        _waypoints.Waypoints.Add(Waypoint("w1", "Marathon Marina"));
        _waypoints.LoadHook = () => arrived.Task;
        _ = _store.RefreshAllAsync(cause: "startup");

        var found = FindAsync("marathon");
        arrived.SetResult();

        await Assert.That(await found).IsEquivalentTo(["Waypoint Marathon Marina"]);
    }
}
