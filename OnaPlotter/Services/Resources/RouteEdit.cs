using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Resources;

/// <summary>
/// One edit of a route on the chart, from its start until it is saved or
/// cancelled: which route a save writes and what of it the helm changed, what
/// is lost by ending the edit, and which draft in the
/// <see cref="IRouteDraftStore"/> is its own.
/// </summary>
public sealed class RouteEdit
{
    private string? _openedName;
    private double[][]? _openedCoords;
    private IReadOnlyList<RoutePointMeta?>? _openedPointMeta;
    // Whether a save writes the points although the helm changed none.
    private bool _mustWriteCoords;
    // The saves over the route the server may have stored, as far as this app
    // knows. A later one writes again what one of them wrote, for going back
    // to the opened value is a change too then.
    private readonly List<RouteChanges> _sent = [];
    // Likewise the saves at NewId.
    private readonly List<SentRoute> _sentNew = [];
    private RouteDraft? _latest;
    // The route this was an edit of, once a save makes a new one.
    private string? _copiedId;

    /// <summary>A new route.</summary>
    public RouteEdit(string name)
    {
        _openedName = name;
        _openedCoords = [];
    }

    /// <summary>An edit of <paramref name="route"/>.</summary>
    /// <param name="route">The route.</param>
    /// <param name="coords">Its readable points, <c>[lat, lon]</c> each.</param>
    /// <param name="leavesOut">Whether it has points that cannot be read,
    /// which a save drops.</param>
    public RouteEdit(SignalkRoute route, double[][] coords, bool leavesOut = false)
    {
        RouteId = route.Id;
        Original = route;
        _openedName = route.Name ?? "";
        _openedCoords = coords;
        _mustWriteCoords = leavesOut;
        SourceMeta = RoutePointMetaMerge.ForParsedRoute(route);
        _openedPointMeta = SourceMeta;
        Description = route.EffectiveDescription;
    }

    /// <summary>The edit that goes on from <paramref name="draft"/>.</summary>
    public RouteEdit(RouteDraft draft)
    {
        RouteId = draft.RouteId;
        _copiedId = draft.CopyOf;
        _openedName = draft.OpenedName;
        _openedCoords = draft.RouteId is null ? [] : draft.OpenedCoords;
        // The draft's meta is lined up with its coords, which load as the
        // edit's source geometry (origins 0..n-1).
        SourceMeta = draft.PointMeta;
        // Where the draft's save changed them, it writes the points anyway.
        _openedPointMeta = SourceMeta;
        Description = draft.Description;
        DraftId = draft.Id;
        HasDraft = true;
        // The saves the draft tells of may have got through.
        if (draft.NewRoute is { } made)
        {
            NewId = made.Id;
            _sentNew.AddRange(made.Sent);
            IsOriginalLost = made.IsOriginalLost;
        }
        if (RouteId is null) return;
        _mustWriteCoords = draft.WritesCoords;
        foreach (var points in draft.SentCoords ?? []) _sent.Add(new RouteChanges(points, null, []));
        var last = Changes(draft.Name ?? "", draft.Coords, draft.PointMeta);
        _sent.Add(draft.WritesName ? last with { Name = draft.Name } : last);
    }

    /// <summary>The route a save writes over; null while it makes a new
    /// one.</summary>
    public string? RouteId { get; private set; }

    /// <summary>Where a save that makes a new route puts it, a copy too: the
    /// same place until one is stored, so that trying again after a lost answer
    /// leaves one route.</summary>
    public string NewId { get; private set; } = ResourceId.New();

    /// <summary>The name of the copy that got no answer, which the server may
    /// have; null when there is none.</summary>
    public string? PendingCopy => RouteId is not null && _sentNew is [.., var last] ? last.Name : null;

    /// <summary>Whether the new route at <see cref="NewId"/> was made without
    /// the data of its original, which was gone or of no use.</summary>
    public bool IsOriginalLost { get; private set; }

    /// <summary>The route that a new one made of this edit is a copy of: it has
    /// the altitudes and other data that the edit does not show. Null when
    /// there is none.</summary>
    public string? OriginalId => RouteId ?? _copiedId;

    /// <summary><see cref="OriginalId"/>'s route as the edit opened it, for when
    /// the server does not have it any more; null when it was opened without
    /// one.</summary>
    public SignalkRoute? Original { get; private set; }

    /// <summary>The names and descriptions of the points the edit started
    /// from.</summary>
    public RoutePointMeta?[]? SourceMeta { get; }

    /// <summary>The route's description, for a new route: a save over an old
    /// one leaves the server's.</summary>
    public string? Description { get; }

    /// <summary>The id of this edit's draft; null for one that was stored
    /// without.</summary>
    public string? DraftId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>Whether the draft store has work of this edit that is not
    /// known to be on the server.</summary>
    public bool HasDraft { get; private set; }

    /// <summary>Whether ending the edit loses something: the helm changed it,
    /// or a save of it, a copy too, did not get through. Points that could not
    /// be read are no loss: they are still on the server.</summary>
    public bool IsUnsaved(string name, double[][] coords, IReadOnlyList<RoutePointMeta?>? pointMeta) =>
        HasDraft || _sent.Count > 0 || _sentNew.Count > 0 || IsChanged(name, coords, pointMeta);

    /// <summary>Whether the helm changed the route since the edit started, or
    /// was last saved.</summary>
    public bool IsChanged(string name, double[][] coords, IReadOnlyList<RoutePointMeta?>? pointMeta) =>
        name != _openedName || !IsOpened(coords, pointMeta);

    /// <summary>What to write over the stored route for the values the helm
    /// has now. A value the helm did not change is left out, so that another
    /// client's change to it stands.</summary>
    public RouteChanges Changes(string name, double[][] coords, IReadOnlyList<RoutePointMeta?>? pointMeta)
    {
        bool writesCoords = _mustWriteCoords || _sent.Exists(s => s.Coords is not null) || !IsOpened(coords, pointMeta);
        return new RouteChanges(writesCoords ? coords : null, writesCoords ? pointMeta : null,
            KnownCoords(_openedCoords, _sent.ConvertAll(s => s.Coords)),
            _sent.Exists(s => s.Name is not null) || name != _openedName ? name : null);
    }

    /// <summary>What to write for a new route or a copy: all of it.</summary>
    public RouteChanges NewRoute(string name, double[][] coords, IReadOnlyList<RoutePointMeta?>? pointMeta) =>
        new(coords, pointMeta, KnownCoords(null, _sentNew.ConvertAll(s => (double[][]?)s.Coords)), name,
            _sentNew.ConvertAll(s => s.Name));

    // Once each: a draft keeps them, and every retry sends one.
    private static List<double[][]> KnownCoords(double[][]? opened, List<double[][]?> sent)
    {
        List<double[][]> known = opened is null ? [] : [opened];
        foreach (var s in sent)
            if (s is { } points && !known.Exists(k => StoredPoints.Same(k, points))) known.Add(points);
        return known;
    }

    // The positions of an out-and-back route are the same once it is reversed:
    // only what the points are called tells.
    private bool IsOpened(double[][] coords, IReadOnlyList<RoutePointMeta?>? pointMeta) =>
        _openedCoords is not null && StoredPoints.Same(coords, _openedCoords)
        && RoutePointLabels.CountAlike(pointMeta, _openedPointMeta, coords.Length) == coords.Length;

    /// <summary>Call before <paramref name="changes"/> are sent: from then on
    /// the server may have them. Nothing is sent of empty ones.</summary>
    public void Sending(RouteChanges changes)
    {
        if (!changes.IsEmpty) _sent.Add(changes);
    }

    /// <summary>Call with what became of <paramref name="changes"/>. When the
    /// route is not on the server any more, the next save makes a new
    /// one, and until then whatever is drawn is unsaved.</summary>
    public void Answered(RouteChanges changes, WriteOutcome outcome)
    {
        if (!MayBeStored(outcome)) _sent.Remove(changes);
        if (outcome is not WriteOutcome.Gone) return;
        _copiedId = RouteId;
        RouteId = null;
        _openedCoords = [];
        // The drawing is not the copy that may be there.
        TakeNewId();
    }

    private static bool MayBeStored(WriteOutcome outcome) => outcome is WriteOutcome.Stored or WriteOutcome.Unknown;

    /// <summary>Saves a new route, or a copy, at <see cref="NewId"/>: over what
    /// an earlier save of it left there, as an edit of that route would, or
    /// else by making it. When another client changed that one, the next save
    /// goes to another place, beside it.</summary>
    /// <param name="store">The store.</param>
    /// <param name="route">From <see cref="NewRoute"/>.</param>
    /// <param name="readOriginal">Reads the route it is a copy of; null for a
    /// copy of none. Asked only when the route has to be made.</param>
    /// <param name="keepDraft">Stores the draft of this save again, which tells
    /// that the original is lost: the helm hears of it once the new one is
    /// known to be saved, which may be after a reload.</param>
    /// <param name="ct">Gives the save up.</param>
    public async Task<ResourceWriteResult<SignalkRoute>> SaveNewAsync(ResourceStore store, RouteChanges route,
        Func<Task<ApiResult<SignalkRoute>?>> readOriginal, Func<Task> keepDraft, CancellationToken ct = default)
    {
        string id = NewId;
        // A new route writes all of it.
        string name = route.Name!;
        double[][] coords = route.Coords!;
        if (_sentNew.Count > 0)
        {
            var r = await SendAsync(() => store.UpdateRouteAsync(id, route, ct));
            if (r.Outcome is not WriteOutcome.Gone) return r;
        }
        var original = await readOriginal();
        IsOriginalLost = original is { Success: false, StatusCode: (int)HttpStatusCode.NotFound } or { IsUnreadable: true };
        if (IsOriginalLost) await keepDraft();
        else if (original is { Success: false })
            return ResourceWriteResult<SignalkRoute>.Refused(
                "the original route could not be read, and without it the new one would lose its altitudes and other data"
                + (original.Error is null ? "" : $" ({original.Error})")
                + ". Nothing was saved and the drawing is kept: save again once the route can be read");
        return await SendAsync(() => store.CreateRouteAsync(
            id, name, coords, route.PointMeta, Description, original?.Value, ct));

        async Task<ResourceWriteResult<SignalkRoute>> SendAsync(Func<Task<ResourceWriteResult<SignalkRoute>>> send)
        {
            // From here on the server may have it, also when the save is given
            // up.
            var sent = new SentRoute(name, coords);
            _sentNew.Add(sent);
            var r = await send();
            if (!MayBeStored(r.Outcome)) _sentNew.Remove(sent);
            if (r.Outcome is WriteOutcome.Changed && id == NewId) TakeNewId();
            return r;
        }
    }

    private void TakeNewId()
    {
        NewId = ResourceId.New();
        _sentNew.Clear();
        IsOriginalLost = false;
    }

    /// <summary>The name a save writes: a copy is marked as one, unless the
    /// helm entered another name, and a route without a name gets one, unless
    /// the save writes over a route that had none.</summary>
    /// <param name="entered">What the helm has entered.</param>
    /// <param name="asCopy">Whether the save makes a copy.</param>
    /// <param name="defaultName">The default name for the route with this
    /// id.</param>
    public string NameToSave(string entered, bool asCopy, Func<string, string> defaultName)
    {
        string? existingId = asCopy ? null : RouteId;
        bool isOpenedName = entered == _openedName;
        if (string.IsNullOrWhiteSpace(entered))
            return existingId is not null && isOpenedName ? entered : defaultName(existingId ?? NewId);
        return asCopy && isOpenedName && !entered.EndsWith(" (copy)", StringComparison.Ordinal)
            ? entered + " (copy)"
            : entered;
    }

    /// <summary>What to keep of a save that starts now until the server has
    /// it.</summary>
    /// <param name="routeId">The route the save writes over; null for a new
    /// one.</param>
    /// <param name="name">The name.</param>
    /// <param name="coords">The points.</param>
    /// <param name="pointMeta">Their names and descriptions.</param>
    /// <param name="changes">What the save writes, from <see cref="Changes"/> or
    /// <see cref="NewRoute"/>.</param>
    /// <param name="utcNow">The time.</param>
    public RouteDraft Draft(string? routeId, string name, double[][] coords, RoutePointMeta?[]? pointMeta,
        RouteChanges changes, DateTime utcNow)
    {
        double[][][] sent = routeId is null ? [] : [.. changes.KnownCoords.Where(k => !ReferenceEquals(k, _openedCoords))];
        List<SentRoute> sentNew = [];
        foreach (var save in routeId is null ? [.. _sentNew, new SentRoute(name, coords)] : _sentNew)
            // Once each, for every retry sends one.
            if (!sentNew.Exists(s => s.Name == save.Name && StoredPoints.Same(s.Coords, save.Coords))) sentNew.Add(save);
        return _latest = new(routeId, name, coords,
            utcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            pointMeta, Description, DraftId, _openedName, _openedCoords,
            sent.Length > 0 ? sent : null, changes.Name is not null, changes.Coords is not null,
            CopyOf: routeId is null ? OriginalId : null,
            NewRoute: sentNew.Count > 0 ? new NewRouteDraft(NewId, [.. sentNew], IsOriginalLost) : null);
    }

    /// <summary>Call once a <see cref="Draft"/> is in the store.</summary>
    public void DraftKept() => HasDraft = true;

    /// <summary>Call when the edit is given up, and its draft with it.</summary>
    public void DraftDropped() => HasDraft = false;

    /// <summary>What the store should have of this edit now; null for
    /// nothing, or for a restored draft it has already.</summary>
    public RouteDraft? KeptDraft => HasDraft ? _latest : null;

    /// <summary>Call when the server has stored these values as
    /// <paramref name="routeId"/>: the edit goes on from them, and the next
    /// save writes over that route.</summary>
    public void Stored(string routeId, string name, double[][] coords, IReadOnlyList<RoutePointMeta?>? pointMeta)
    {
        // The next copy is one of the route just made.
        if (routeId != Original?.Id) Original = null;
        RouteId = routeId;
        _openedName = name;
        _openedCoords = coords;
        _openedPointMeta = pointMeta;
        _mustWriteCoords = false;
        _sent.Clear();
        // A copy without an answer keeps its place.
        if (routeId == NewId) TakeNewId();
        HasDraft = false;
    }

    /// <summary>Call when the server has stored the save of
    /// <paramref name="draft"/> as <paramref name="routeId"/> after it was
    /// given up. A later save writes over that route instead of making
    /// another. True when no later save has begun: the store can drop the
    /// draft then.</summary>
    public bool StoredLate(RouteDraft draft, string routeId, bool isCopy)
    {
        // Every save has read the drawing into points of its own.
        bool isLatest = ReferenceEquals(draft.Coords, _latest!.Coords);
        if (isCopy)
        {
            // Else a later copy may be on its way to the same place.
            if (routeId == NewId && _sentNew is [.., var last] && ReferenceEquals(last.Coords, draft.Coords))
            {
                TakeNewId();
                _latest = _latest! with { NewRoute = null };
            }
            if (isLatest) HasDraft = false;
            return isLatest;
        }
        if (isLatest)
        {
            Stored(routeId, draft.Name!, draft.Coords, draft.PointMeta);
            return true;
        }
        if (RouteId is null && routeId == NewId)
        {
            // The later saves went to the same place.
            RouteId = routeId;
            Original = null;
            _sent.AddRange(_sentNew.ConvertAll(s => new RouteChanges(s.Coords, null, [], s.Name)));
            TakeNewId();
        }
        if (RouteId == routeId) _sent.Add(new RouteChanges(draft.Coords, draft.PointMeta, [], draft.Name));
        return false;
    }
}
