using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The points of the active route in travel order: from the store, or else
/// the server, with the time to ask again after a failure. It draws nothing.
/// <para>
/// Taking a route over has three steps: <see cref="Take"/>,
/// <see cref="ReadAsync"/> and <see cref="Adopt"/>. Reads can overlap, so the
/// caller adopts only the answer to its latest one.
/// </para>
/// </summary>
/// <param name="routeApi">The server's routes.</param>
/// <param name="time">Clock of the retries.</param>
/// <param name="onMissing">Told once when the route turns out not to be on the
/// server, or to have points that cannot be read.</param>
/// <param name="logger">Gets the failed reads.</param>
internal sealed class ActiveRouteGeometry(IRouteApi routeApi, TimeProvider time, Action onMissing, ILogger logger)
{
    /// <summary>Wait before retrying a failed fetch: ticks come several times
    /// a second, and a server answering 503 should not be asked that
    /// often.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>The same for a route the server does not have, or whose
    /// points cannot be read. It is asked again because a server that is
    /// starting up says so too, and another plotter may repair it.</summary>
    private static readonly TimeSpan MissingRetryDelay = TimeSpan.FromSeconds(30);

    // The store's word on the route, until it has been adopted: a change that
    // ends early leaves it to the next.
    private ApiResult<RouteGeometry>? _fromStore;
    private DateTimeOffset? _retryAt;
    private bool _missingTold;

    /// <summary>Href of the active route; null while none is.</summary>
    public string? Href { get; private set; }

    /// <summary>Id of the active route; null while none is.</summary>
    public string? RouteId { get; private set; }

    /// <summary>The direction <see cref="Points"/> are in, and the next ones
    /// read will be.</summary>
    public bool Reverse { get; private set; }

    /// <summary>The points held, on no leg yet; null until they are read. The
    /// last good ones stay through a refetch and an outage.</summary>
    public RoutePoints? Points { get; private set; }

    /// <summary>False while <see cref="Points"/> are being read again, or the
    /// last read of them failed.</summary>
    public bool IsCurrent { get; private set; }

    /// <summary>The last read failed and it is time for another.</summary>
    public bool IsRetryDue => _retryAt is { } at && time.GetUtcNow() >= at;

    /// <summary>Whether <paramref name="data"/>'s course is on this route, in
    /// this direction.</summary>
    public bool IsOf(NavigationData data) =>
        data.ActiveRouteHref == Href && (data.ActiveRouteReverse ?? false) == Reverse;

    /// <summary>The helm turned round: the points count from the other
    /// end.</summary>
    public void Turn()
    {
        Reverse = !Reverse;
        if (Points is { } held) Points = InTravelOrder(held.RouteId, held.Coords, held.Labels, turn: true);
    }

    /// <summary>Keeps a change to the active route for the next read, which
    /// then asks no server that could fail and leave the former
    /// points.</summary>
    /// <param name="route">The route now, null when it is gone.</param>
    public void KeepChanged(SignalkRoute? route) =>
        _fromStore = route is null
            ? ApiResult<RouteGeometry>.Fail("removed", (int)HttpStatusCode.NotFound)
            : RouteGeometry.Of(route);

    /// <summary>Has the next read take the route at <paramref name="href"/>
    /// from <paramref name="routes"/>, or ask the server when it is not there
    /// or cannot be read.</summary>
    public void LookUp(string? href, IReadOnlyList<SignalkRoute> routes)
    {
        _fromStore = null;
        if (string.IsNullOrEmpty(href)) return;
        var id = SignalKUrls.ExtractRouteId(href);
        var stored = RouteGeometry.Of(routes.FirstOrDefault(r => r.Id == id));
        if (stored.Value is not null) _fromStore = stored;
    }

    /// <summary>Makes the route at <paramref name="href"/> (null: none) the
    /// active one. The points held stay when it is so already.</summary>
    public void Take(string? href)
    {
        if (href != Href)
        {
            Points = null;
            _missingTold = false;
        }
        Href = href;
        RouteId = string.IsNullOrEmpty(href) ? null : SignalKUrls.ExtractRouteId(href);
        IsCurrent = false;
        _retryAt = null;
    }

    /// <summary>The points of the route taken, to <see cref="Adopt"/>; null
    /// when asking for them failed. It never throws.</summary>
    public async Task<ApiResult<RouteGeometry>?> ReadAsync()
    {
        try
        {
            return _fromStore ?? await routeApi.GetGeometryAsync(Href!);
        }
        catch (Exception ex)
        {
            // A warning, not an error: the relay sends errors to the server.
            logger.LogWarning(ex, "[active-route] the route's points were not read; it is tried again");
            return null;
        }
    }

    /// <summary>
    /// Goes by the <paramref name="answer"/> of <see cref="ReadAsync"/>. New
    /// points replace those held. A route that is gone, or not whole, loses
    /// them: they are no plan to steer by. After any other failure they stay,
    /// as the route the helm activated is still there.
    /// </summary>
    /// <returns>True when <see cref="Points"/> are new.</returns>
    public bool Adopt(ApiResult<RouteGeometry>? answer)
    {
        _fromStore = null;
        if (answer is { StatusCode: (int)HttpStatusCode.NotFound } or { IsUnreadable: true })
        {
            Points = null;
            _retryAt = time.GetUtcNow() + MissingRetryDelay;
            if (!_missingTold)
            {
                _missingTold = true;
                onMissing();
            }
            return false;
        }
        if (answer?.Value is not { } geometry)
        {
            _retryAt = time.GetUtcNow() + RetryDelay;
            return false;
        }
        var labels = RoutePointLabels.Build(geometry.PointMeta, geometry.Coords.Length);
        Points = InTravelOrder(RouteId!, geometry.Coords, RoutePointLabels.Any(labels) ? labels : null, turn: Reverse);
        IsCurrent = true;
        _missingTold = false;
        return true;
    }

    private RoutePoints InTravelOrder(string routeId, double[][] coords, string?[]? labels, bool turn)
    {
        coords = RouteProgress.InTravelOrder(coords, turn);
        if (labels is not null) labels = RouteProgress.InTravelOrder(labels, turn);
        return new(routeId, coords, RouteProgress.AlongMeters(coords), labels, Next: null, Reverse);
    }
}
