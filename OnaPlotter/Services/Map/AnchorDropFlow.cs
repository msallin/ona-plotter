using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Map;

/// <summary>How a drop ended.</summary>
public enum AnchorDropOutcome
{
    /// <summary>Refused, or never sent: this plotter has no anchor on its
    /// way.</summary>
    NotDropped,
    /// <summary>The server has it.</summary>
    Down,
    /// <summary>No answer: it may be down. The flow waits to see, unless an
    /// anchor armed elsewhere is there already.</summary>
    Unconfirmed,
}

/// <summary>
/// The one owner of this plotter's anchor drop, from the tap until its
/// position arrives over the stream, on every page: the guard against a
/// second drop, the request, the wait, and the radius set for it. In the
/// wait "no anchor active" means "not here yet", not "raised elsewhere".
/// A drop that got no answer (<see cref="ApiResult.IsOutcomeUnknown"/>) is waited for
/// like an accepted one: the server may have it. An anchor that never shows up,
/// or was refused, is reported by a notice that stays until one does, the helm
/// drops again, or taps it away.
/// <para>A raise by another plotter in the wait can't be told from a lost
/// position; both end in that notice. The wait is not stored: after a reload
/// the chart shows what the stream brings, with no notice.</para>
/// <para>Lifecycle: scoped, one per app in WASM, so a drop outlives the chart
/// page. Single-threaded like the rest of the app, no lock.</para>
/// </summary>
public sealed class AnchorDropFlow : IDisposable
{
    /// <summary>How many seconds the position may take on one link. Counted
    /// by a timer while the link is up: asleep or offline the position can't
    /// arrive. (A browser slows the timers of a hidden tab, so there it can
    /// take longer.)</summary>
    public const int LinkSeconds = 10;

    /// <summary>The same over all links, so that one that keeps breaking
    /// can't put the report off for good.</summary>
    public const int TotalSeconds = 30;

    public const string NotConfirmed = "Anchor drop not confirmed by the server - NO anchor watch. Drop again";

    /// <summary>Shown when no drop was made: the raise before it may have
    /// ended a watch that this plotter hadn't heard of, even when it
    /// failed.</summary>
    public const string NotDropped = "Anchor not dropped - treat as NO anchor watch";

    /// <summary>Shown while the link is down in the wait.</summary>
    public const string NoLink = "No link to the server - anchor drop not confirmed, treat as NO anchor watch";

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly IAnchorAlarmApi _api;
    private readonly ISignalkClient _client;
    private readonly StandingNotice _notice;
    private readonly ITimer _timer;
    // Seconds waited on this link and on all; null while nothing is waited for.
    private (int Link, int Total)? _waited;

    public AnchorDropFlow(IAnchorAlarmApi api, ISignalkClient client, IToastService toasts, TimeProvider time)
    {
        _api = api;
        _client = client;
        _notice = new StandingNotice(toasts, ToastLevel.Error);
        _timer = time.CreateTimer(_ => Count(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _client.OnDataChanged += Follow;
        _client.OnConnectionChanged += RestartLink;
    }

    /// <summary>True while the drop request is out.</summary>
    public bool RequestInFlight { get; private set; }

    /// <summary>True while the server has the drop, or may have it, and its
    /// position hasn't been seen yet.</summary>
    public bool Pending => _waited is not null && !_client.Data.AnchorActive;

    /// <summary>From the tap until the position is here, or given up.</summary>
    public bool InProgress => RequestInFlight || Pending;

    /// <summary>The radius this plotter set for the anchor that is down or on
    /// its way; tells its own from one set elsewhere. Null once no anchor
    /// is.</summary>
    public double? OwnRadius { get; set; }

    /// <summary>Whether the anchor that is down is armed with
    /// <see cref="OwnRadius"/>.</summary>
    public bool IsOwnRadiusActive => OwnRadius is double mine
        && _client.Data.AnchorMaxRadius is double now && Math.Abs(mine - now) < 0.5;

    /// <summary>Raised when <see cref="RequestInFlight"/> or
    /// <see cref="Pending"/> changed.</summary>
    public event Action? Changed;

    /// <summary>Drops the anchor, unless a drop is in progress: null then.
    /// Raises first: the server keeps the radius of an earlier anchor over a
    /// new drop, for which the plugin checks nothing until it is set again, so
    /// every plotter would read "armed". That radius need not have reached
    /// us. When the raise fails, no drop is sent. Never throws: an exception
    /// becomes a failed result.</summary>
    public async Task<(AnchorDropOutcome Outcome, ApiResult Result)?> DropAsync()
    {
        if (InProgress) return null;
        // Here, not with the answer: the position can be ahead of that, and
        // the helm's radius too.
        OwnRadius = null;
        RequestInFlight = true;
        Changed?.Invoke();
        var result = await Try(() => _api.RaiseAsync());
        bool wasSent = result.Success;
        if (wasSent)
        {
            _client.Data.ClearAnchor();
            result = await Try(() => _api.DropAsync());
        }
        else
        {
            result = result with { Error = $"an earlier anchor could not be cleared first ({result.Error ?? "no reason given"})" };
        }
        RequestInFlight = false;
        if (wasSent && (result.Success || result.IsOutcomeUnknown))
        {
            _notice.Show("");
            // The position can be ahead of the answer.
            if (!_client.Data.AnchorActive)
            {
                _waited = (0, 0);
                _timer.Change(Second, Second);
            }
        }
        else if (!_client.Data.AnchorActive)
        {
            Report(NotDropped);
        }
        Changed?.Invoke();
        return (wasSent ? OutcomeOf(result) : AnchorDropOutcome.NotDropped, result);
    }

    /// <summary>Without an answer an anchor to arm is taken as our own, or one
    /// armed with our own radius; an anchor armed otherwise is taken as from
    /// elsewhere, though it may be our drop under a radius another client set
    /// between our raise and our drop (a known gap of the anchor flow in
    /// AGENTS.md, Footguns).</summary>
    private AnchorDropOutcome OutcomeOf(ApiResult result)
    {
        if (result.Success) return AnchorDropOutcome.Down;
        if (!result.IsOutcomeUnknown) return AnchorDropOutcome.NotDropped;
        return _client.Data.AnchorIncomplete || IsOwnRadiusActive
            ? AnchorDropOutcome.Down : AnchorDropOutcome.Unconfirmed;
    }

    private static async Task<ApiResult> Try(Func<Task<ApiResult>> request)
    {
        try { return await request(); }
        catch (Exception ex) { return ApiResult.Fail(ex.Message); }
    }

    private void Follow()
    {
        if (!_client.Data.AnchorActive)
        {
            if (!InProgress) OwnRadius = null;
            return;
        }
        _notice.Show("");
        if (_waited is not null) End();
    }

    private void RestartLink()
    {
        if (_waited is not { } waited) return;
        _waited = waited with { Link = 0 };
        if (_client.IsConnected) _notice.Show("");
    }

    private void Count()
    {
        Follow();
        if (_waited is not { } waited) return;
        if (!_client.IsConnected)
        {
            _notice.Show(NoLink);
            return;
        }
        _waited = waited = (waited.Link + 1, waited.Total + 1);
        if (waited.Link < LinkSeconds && waited.Total < TotalSeconds) return;
        Report(NotConfirmed);
        End();
    }

    // Each loss is news, also when the helm tapped the last one away.
    private void Report(string loss)
    {
        _notice.ForgetTapped();
        _notice.Show(loss);
    }

    private void End()
    {
        _waited = null;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _client.OnDataChanged -= Follow;
        _client.OnConnectionChanged -= RestartLink;
        _timer.Dispose();
    }
}
