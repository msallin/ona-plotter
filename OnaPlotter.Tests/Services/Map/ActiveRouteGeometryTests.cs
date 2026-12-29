using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>What <see cref="ActiveRouteGeometry"/> holds after an answer, and
/// when it asks again. The reads as a sync does them are in
/// <see cref="ActiveRouteControllerTests"/>.</summary>
public class ActiveRouteGeometryTests
{
    private const string Href = "/resources/routes/r1";
    private static readonly double[] A = [54.5, 11.2], B = [54.6, 11.3], C = [54.7, 11.4];

    private readonly FakeTimeProvider _time = new(TestClock.FixedUtcNow);
    private int _told;

    /// <summary>One whose route r1 is taken. The tests hand it the answers, so
    /// it has no server.</summary>
    private ActiveRouteGeometry NewTaken()
    {
        var geometry = new ActiveRouteGeometry(null!, _time, () => _told++, NullLogger.Instance);
        geometry.Take(Href);
        return geometry;
    }

    private static ApiResult<RouteGeometry> Points(params RoutePointMeta?[] meta) =>
        ApiResult<RouteGeometry>.Ok(new([A, B, C], meta));

    [Test]
    public async Task Points_Are_Held_In_Travel_Order_And_Turn_With_Their_Labels()
    {
        var geometry = NewTaken();
        geometry.Turn();

        await Assert.That(geometry.Adopt(Points(new RoutePointMeta("Buoy A", null)))).IsTrue();

        await Assert.That(geometry.Points!.Coords).IsEquivalentTo([C, B, A], CollectionOrdering.Matching);
        await Assert.That(geometry.Points.Labels!).IsEquivalentTo([null, null, "Buoy A"], CollectionOrdering.Matching);
        await Assert.That((geometry.Points.RouteId, geometry.Points.Reverse, geometry.Points.Next)).IsEqualTo(("r1", true, null));

        geometry.Turn();

        await Assert.That(geometry.Points.Coords).IsEquivalentTo([A, B, C], CollectionOrdering.Matching);
        await Assert.That(geometry.Points.Labels!).IsEquivalentTo(["Buoy A", null, null], CollectionOrdering.Matching);
        await Assert.That(geometry.Points.Reverse).IsFalse();
    }

    [Test]
    public async Task A_Route_Without_Labels_Holds_None()
    {
        var geometry = NewTaken();

        geometry.Adopt(Points(new RoutePointMeta("WP1", null)));

        await Assert.That(geometry.Points!.Labels).IsNull();
    }

    [Test]
    [Arguments(null, true, 5)]   // no answer
    [Arguments(503, true, 5)]
    [Arguments(404, false, 30)]
    [Arguments(200, false, 30)]  // with a point that cannot be read
    public async Task Only_A_Lost_Route_Loses_Its_Points_And_Every_Failure_Is_Retried(int? status, bool kept, int seconds)
    {
        var geometry = NewTaken();
        geometry.Adopt(Points());
        await Assert.That((geometry.IsCurrent, geometry.IsRetryDue)).IsEqualTo((true, false));

        geometry.Take(Href);
        bool isNew = geometry.Adopt(status is null ? null : ApiResult<RouteGeometry>.Fail("failed", status));

        await Assert.That((isNew, geometry.IsCurrent, geometry.Points is not null)).IsEqualTo((false, false, kept));
        _time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromTicks(1));
        await Assert.That(geometry.IsRetryDue).IsFalse();
        _time.Advance(TimeSpan.FromTicks(1));
        await Assert.That(geometry.IsRetryDue).IsTrue();
        geometry.Take(Href);
        await Assert.That(geometry.IsRetryDue).IsFalse();
    }

    [Test]
    public async Task A_Lost_Route_Is_Told_Again_Only_After_It_Was_Back_Or_Another_Was_Followed()
    {
        var lost = ApiResult<RouteGeometry>.Fail("gone", 404);
        var geometry = NewTaken();

        geometry.Adopt(lost);
        geometry.Take(Href);
        geometry.Adopt(lost);
        await Assert.That(_told).IsEqualTo(1);

        geometry.Adopt(Points());
        geometry.Adopt(lost);
        await Assert.That(_told).IsEqualTo(2);

        geometry.Take("/resources/routes/r2");
        geometry.Adopt(lost);
        await Assert.That(_told).IsEqualTo(3);
    }
}
