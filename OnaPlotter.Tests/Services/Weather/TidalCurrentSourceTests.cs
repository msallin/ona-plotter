using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests.Services.Weather;

/// <summary>What <see cref="TidalCurrentSource"/> keeps, for whom and how
/// long, and how it puts a view over the antimeridian together.</summary>
public class TidalCurrentSourceTests
{
    private static readonly DateTime Noon = TestClock.FixedUtcNow;
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    private readonly FakeTimeProvider _clock = new(TestClock.FixedUtcNow);
    private readonly FakeCurrentsApi _api = new();
    private readonly FakeBaseUrl _server = new();
    private readonly TidalCurrentSource _source;

    public TidalCurrentSourceTests() => _source = new TidalCurrentSource(_api, _server, _clock);

    private static ViewSpan View(double west = 10, double east = 11) => ViewSpan.Of(new GeoBounds(54, west, 54.6, east))!.Value;

    private static CurrentBox Box(double west = 10, double east = 11) => CurrentBox.Around(View(west, east), 9);

    [Test]
    public async Task A_Frame_Is_Held_For_Its_Time_Its_Place_And_Its_Server()
    {
        await Assert.That(_source.GetHeld(View(), Noon, Day)).IsNull();
        var frame = (await _source.GetAsync(Box(), Noon)).Value;

        await Assert.That(_source.GetHeld(View(10.1, 11.1), Noon, Day)).IsSameReferenceAs(frame);
        await Assert.That(_source.GetHeld(View(), Noon.AddHours(1), Day)).IsNull();
        await Assert.That(_source.GetHeld(View(12, 13), Noon, Day)).IsNull();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(_source.GetHeld(View(), Noon, TimeSpan.FromMinutes(5))).IsNull();
        await Assert.That(_source.LastUsed).IsSameReferenceAs(frame);
        _server.BaseUrl = "http://other.local";
        await Assert.That(_source.GetHeld(View(), Noon, Day)).IsNull();
        await Assert.That(_source.LastUsed).IsNull();
    }

    [Test]
    public async Task A_Small_Box_Without_Places_Looks_Around_Itself()
    {
        // The nearest place is a tenth of a degree north of the box.
        var place = new TidalCurrent(54.2, 10, 1, 1);
        _api.Grid = (area, _) => area.North > place.Lat ? FakeCurrentsApi.Ok(place) : FakeCurrentsApi.Ok();

        var frame = (await _source.GetAsync(new CurrentBox(54, 54.1, 10, 0.1, 600), Noon)).Value!;
        await Assert.That((frame.Currents.Single(), frame.Box.North)).IsEqualTo((place, 54.1));
        await Assert.That(_api.Calls[^1].MaxPoints).IsEqualTo(CurrentBox.FewestPoints);

        // A wide one would have had it.
        _api.Calls.Clear();
        frame = (await _source.GetAsync(new CurrentBox(53, 54.1, 10, 1, 600), Noon)).Value!;
        await Assert.That((frame.Currents.Count, _api.Calls.Count)).IsEqualTo((0, 1));

        _api.Grid = (area, _) => area.North > place.Lat ? FakeCurrentsApi.Fail(500) : FakeCurrentsApi.Ok();
        await Assert.That((await _source.GetAsync(new CurrentBox(54, 54.1, 10, 0.1, 600), Noon.AddHours(1))).StatusCode).IsEqualTo(500);
    }

    [Test]
    public async Task The_Newest_Frame_Wins_And_A_Failure_Costs_None()
    {
        await _source.GetAsync(Box(), Noon);
        _clock.Advance(TimeSpan.FromMinutes(5));
        var newer = (await _source.GetAsync(Box(10.05, 11.05), Noon)).Value;
        _api.Grid = (_, _) => FakeCurrentsApi.Fail(503);
        var failed = await _source.GetAsync(Box(10.05, 11.05), Noon);

        await Assert.That((failed.Success, failed.StatusCode)).IsEqualTo((false, 503));
        await Assert.That(_source.GetHeld(View(), Noon, Day)).IsSameReferenceAs(newer);
    }

    [Test]
    public async Task The_Newest_Frame_Wins_Over_One_Used_Since()
    {
        await _source.GetAsync(Box(), Noon);
        _clock.Advance(TimeSpan.FromMinutes(5));
        var newer = (await _source.GetAsync(Box(10.2, 11.2), Noon)).Value;
        // Shows the older one, on a view only it serves.
        await Assert.That(_source.GetHeld(View(9.8, 10.8), Noon, Day)).IsNotNull();

        await Assert.That(_source.GetHeld(View(10.1, 11.1), Noon, Day)).IsSameReferenceAs(newer);
    }

    [Test]
    public async Task Of_Two_Frames_Of_One_Instant_The_One_Held_Longer_Serves()
    {
        var first = (await _source.GetAsync(Box(), Noon)).Value;
        await _source.GetAsync(Box(10.2, 11.2), Noon);

        await Assert.That(_source.GetHeld(View(10.1, 11.1), Noon, Day)).IsSameReferenceAs(first);
    }

    [Test]
    public async Task The_Frames_Used_Last_Stay()
    {
        for (int hour = 0; hour < TidalCurrentSource.Capacity; hour++) await _source.GetAsync(Box(), Noon.AddHours(hour));
        _source.GetHeld(View(), Noon, Day);

        // One that is held already takes no room, a new one does.
        await _source.GetAsync(Box(), Noon.AddHours(2));
        await Assert.That(_source.GetHeld(View(), Noon.AddHours(1), Day)).IsNotNull();
        await _source.GetAsync(Box(), Noon.AddHours(100));

        await Assert.That(_source.GetHeld(View(), Noon, Day)).IsNotNull();
        await Assert.That(_source.GetHeld(View(), Noon.AddHours(3), Day)).IsNull();
    }

    [Test]
    public async Task Each_Side_Of_The_Antimeridian_Brings_What_Lies_In_It_Edges_And_All()
    {
        static TidalCurrent At(double lon) => new(-17, lon, 1, 1);
        _api.Grid = (area, _) => area.West > 0
            ? FakeCurrentsApi.Ok(At(179.5), At(180), At(-179.5))
            : FakeCurrentsApi.Ok(At(-179), At(179.5));

        var frame = (await _source.GetAsync(new CurrentBox(-18, -16, 179, 2, 600), Noon)).Value!;

        await Assert.That(frame.Currents.Select(c => c.Lon)).IsEquivalentTo([179.5, 180, -179]);
    }

    [Test]
    public async Task One_Area_Keeps_All_The_Server_Says_Of_It()
    {
        // A grid goes on for a node around what was asked for.
        _api.Grid = (_, _) => FakeCurrentsApi.Ok(new TidalCurrent(54.3, 9, 1, 1));

        var frame = (await _source.GetAsync(Box(), Noon)).Value!;

        await Assert.That(frame.Currents.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Over_The_Antimeridian_No_Current_Comes_Twice()
    {
        // Each part answers with places on both sides, as a grid that goes on
        // for a node does.
        _api.Grid = (_, _) => FakeCurrentsApi.Ok(new TidalCurrent(-17, 179.9, 1, 1), new TidalCurrent(-17, -180, 1, 1), new TidalCurrent(-17, -179.8, 1, 1));
        var box = CurrentBox.Around(ViewSpan.Of(new GeoBounds(-18, 178, -16, 182))!.Value, 9);

        var frame = (await _source.GetAsync(box, Noon)).Value!;

        await Assert.That(_api.Calls.Count).IsEqualTo(2);
        await Assert.That(frame.Currents.Select(c => c.Lon)).IsEquivalentTo([179.9, -180, -179.8]);

        _api.Grid = (area, _) => area.West < 0 ? FakeCurrentsApi.Fail(500) : FakeCurrentsApi.Ok();
        await Assert.That((await _source.GetAsync(box, Noon.AddHours(1))).StatusCode).IsEqualTo(500);
        await Assert.That(_source.GetHeld(ViewSpan.Of(new GeoBounds(-18, 178, -16, 182))!.Value, Noon.AddHours(1), Day)).IsNull();
    }
}
