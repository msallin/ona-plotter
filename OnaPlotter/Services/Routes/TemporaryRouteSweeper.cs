using Microsoft.Extensions.Hosting;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Services.Routes;

/// <summary>
/// Deletes the copies of routes that this app made to end one early
/// (<see cref="TemporaryRouteCopy"/>), once nobody follows them any more: those
/// of this plotter, of another, and of one that is gone. No other route is ever
/// deleted: not Freeboard's temporary ones, nor a copy that somebody has renamed
/// or edited since, in any app (<see cref="TemporaryRoute"/>).
///
/// <para><b>Never one that is or may be in use.</b> A copy goes only after this
/// plotter has seen for <see cref="UnfollowedLooks"/> looks in a row, a minute
/// apart, that it is not followed, and the server says so too at the end. That
/// is far longer than any plotter offers the Undo of a Stop, and than a copy
/// takes from being stored to being followed. While there is no link the course
/// is not known: the count starts again with the next one, as it does after a
/// sleep. It counts looks rather than comparing with when the copy was made, for
/// the plotters' clocks differ.</para>
///
/// <para>Several plotters on one server do the same: the first deletes it, the
/// others find it gone. A login without write access deletes nothing and asks
/// only once per connection.</para>
/// </summary>
/// <param name="client">The link and the course as the stream tells it.</param>
/// <param name="course">The server's course.</param>
/// <param name="routes">Reads a route.</param>
/// <param name="store">The routes there are.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">Hears of what was not deleted.</param>
public sealed class TemporaryRouteSweeper(
    ISignalkClient client, ICourseApi course, IRouteApi routes, ResourceStore store, TimeProvider time,
    ILogger<TemporaryRouteSweeper> logger) : IHostedService, IDisposable
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>For how many looks in a row a copy must not be followed.</summary>
    internal const int UnfollowedLooks = 10;

    // How often in a row each copy was seen not to be followed.
    private readonly Dictionary<string, int> _unfollowed = [];
    private string? _followedHref;
    private DateTimeOffset _lastLook;
    private bool _isDenied;
    private ITimer? _timer;

    /// <summary>The look under way, for tests to await.</summary>
    internal Task Looking { get; private set; } = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_timer is not null) return Task.CompletedTask;
        client.OnDataChanged += FollowCourse;
        client.OnConnectionChanged += StartAgain;
        _timer = time.CreateTimer(_ => { if (Looking.IsCompleted) Looking = LookAsync(); }, null, Interval, Interval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        client.OnDataChanged -= FollowCourse;
        client.OnConnectionChanged -= StartAgain;
        _timer?.Dispose();
    }

    private void StartAgain()
    {
        _unfollowed.Clear();
        _isDenied = false;
    }

    // Also one followed only between two looks.
    private void FollowCourse()
    {
        string? href = client.Data.ActiveRouteHref;
        if (href == _followedHref) return;
        Forget(_followedHref);
        Forget(_followedHref = href);

        void Forget(string? followed)
        {
            if (followed is not null) _unfollowed.Remove(SignalKUrls.ExtractRouteId(followed));
        }
    }

    private async Task LookAsync()
    {
        try
        {
            var now = time.GetUtcNow();
            bool slept = now - _lastLook > Interval * 2;
            _lastLook = now;
            if (slept || !client.IsConnected) _unfollowed.Clear();
            if (!client.IsConnected || _isDenied) return;

            string followed = SignalKUrls.ExtractRouteId(client.Data.ActiveRouteHref ?? "");
            foreach (var route in store.Routes)
            {
                if (!route.IsTemporary || route.Id == followed) continue;
                int looks = _unfollowed.GetValueOrDefault(route.Id) + 1;
                _unfollowed[route.Id] = looks;
                if (looks < UnfollowedLooks || !await IsLeftOverAsync(route.Id)) continue;
                await DeleteAsync(route.Id);
                if (_isDenied) return;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[routes] looking for temporary routes to delete failed");
        }
    }

    /// <summary>Whether the server says that a copy is not followed, and is
    /// still one: somebody may have kept or changed it unheard.</summary>
    private async Task<bool> IsLeftOverAsync(string id)
    {
        var kept = await routes.GetAsync(id);
        if (kept.Value is not { IsTemporary: true }) return false;
        // Last, right before the delete.
        var asked = await course.AskAsync(client.Data);
        // Null for an answer that is no course: it tells nothing.
        if (asked.Value is not { AutoAdvance: not null } answer) return false;
        if (answer.Route is { } at && RouteLeg.Of(at).RouteId == id)
        {
            _unfollowed.Remove(id);
            return false;
        }
        // Started, or the link lost, while the server was asked.
        return _unfollowed.GetValueOrDefault(id) >= UnfollowedLooks;
    }

    private async Task DeleteAsync(string id)
    {
        var deleted = await store.DeleteRouteAsync(id);
        _unfollowed.Remove(id);
        if (deleted.Success) return;
        _isDenied = deleted.StatusCode is 401 or 403;
        logger.LogInformation("[routes] temporary route {Id} not deleted: {Status} {Error}", id, deleted.StatusCode, deleted.Error);
    }
}
