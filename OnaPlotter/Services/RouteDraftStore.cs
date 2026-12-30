using System.Text.Json;
using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Services;

/// <summary><see cref="IRouteDraftStore"/> in the browser's
/// localStorage, all drafts under one key, which the app's tabs share.</summary>
/// <param name="kv">The storage.</param>
/// <param name="tabs">Tells the holds of this tab to the others, and theirs to
/// this one.</param>
public sealed class RouteDraftStore(IKeyValueStore kv, ITabHolds tabs) : IRouteDraftStore
{
    /// <summary>The list of drafts. The version changes with a format older
    /// builds cannot read.</summary>
    public const string StorageKey = "route.drafts.v2";

    /// <summary>Where builds that kept a single draft have it: read while
    /// there is no list, and gone with the first write of one.</summary>
    public const string SingleDraftKey = "route.draft.v1";

    /// <summary>The topic of <see cref="ITabHolds"/>: the ids of the drafts
    /// whose edits are open.</summary>
    private const string TabTopic = "ona.routeEdits";

    // A chart that was drawn over the dateline has longitudes beyond 180, in
    // the copy of the world the helm had on the screen.
    private const double MaxLongitude = 540;

    // This tab's changes run in the order they were asked for, or a draft being
    // saved would come back after it was cleared.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // One entry for every hold, so that an edit that is open while its save is
    // under way is held until both have ended.
    private readonly List<string> _held = [];

    public IDisposable Hold(string? id)
    {
        // "" is the draft without an id, which older builds kept.
        var hold = new Release(this, id ?? "");
        _held.Add(id ?? "");
        TellTabs();
        return hold;
    }

    private sealed class Release(RouteDraftStore store, string id) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            store._held.Remove(id);
            store.TellTabs();
        }
    }

    private void TellTabs() => _ = tabs.SetHeldAsync(TabTopic, [.. _held]);

    public async Task<IReadOnlyList<RouteDraft>> LoadAsync(CancellationToken ct = default)
    {
        IReadOnlyList<RouteDraft> loaded = [];
        // Writes back when some could not be used, which are gone then.
        await ChangeAsync(drafts =>
        {
            loaded = drafts;
            return false;
        }, ct);
        if (loaded.Count == 0) return loaded;
        var elsewhere = await tabs.HeldElsewhereAsync(TabTopic);
        return [.. loaded.Where(d => !_held.Contains(d.Id ?? "") && !elsewhere.Contains(d.Id ?? ""))];
    }

    public Task SaveAsync(RouteDraft draft, CancellationToken ct = default) => ChangeAsync(drafts =>
    {
        drafts.RemoveAll(d => d.Id == draft.Id);
        drafts.Add(draft);
        return true;
    }, ct);

    public Task ClearAsync(string? id, CancellationToken ct = default) =>
        ChangeAsync(drafts => drafts.RemoveAll(d => d.Id == id) > 0, ct);

    public async Task<IDisposable?> TakeAsync(RouteDraft offered)
    {
        // Before the stamp: a tab that starts after it is told of the hold.
        var hold = Hold(offered.Id);
        bool isTaken = false;
        try
        {
            await ChangeAsync(drafts =>
            {
                int i = drafts.FindIndex(d =>
                    d.Id == offered.Id && d.SavedAtIso == offered.SavedAtIso && d.Taken == offered.Taken);
                isTaken = i >= 0;
                if (isTaken) drafts[i] = drafts[i] with { Taken = Guid.NewGuid().ToString() };
                return isTaken;
            }, CancellationToken.None);
        }
        // A storage that cannot be written must not keep the helm from the
        // draft on the screen.
        catch (JSException) { isTaken = true; }
        if (isTaken) return hold;
        hold.Dispose();
        return null;
    }

    /// <summary>Runs <paramref name="change"/> on the kept drafts and stores
    /// them when it returns true; again when another tab changed them
    /// meanwhile, or that one's draft would be lost.</summary>
    private async Task ChangeAsync(Func<List<RouteDraft>, bool> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            string? list, changed;
            do
            {
                list = await kv.GetAsync(StorageKey, ct);
                var (drafts, hasUnusable) = Read(list ?? await kv.GetAsync(SingleDraftKey, ct));
                if (!change(drafts) && !hasUnusable) return;
                changed = drafts.Count == 0 ? null : JsonSerializer.Serialize(drafts, OnaJsonContext.Default.ListRouteDraft);
            }
            while (!await kv.ReplaceIfEqualsAsync(StorageKey, list, changed, ct));
            await kv.RemoveAsync(SingleDraftKey, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The usable drafts in <paramref name="json"/>, and whether an
    /// entry was dropped, so the list must be written back. localStorage can
    /// hold anything: a browser extension or a build with another format may
    /// have written it.</summary>
    private static (List<RouteDraft> Drafts, bool HasUnusable) Read(string? json)
    {
        List<RouteDraft> drafts = [];
        if (string.IsNullOrEmpty(json)) return (drafts, false);
        int count = 1;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) Add(doc.RootElement);
            else
            {
                count = doc.RootElement.GetArrayLength();
                foreach (var entry in doc.RootElement.EnumerateArray()) Add(entry);
            }
        }
        catch (JsonException) { }
        return (drafts, drafts.Count != count);

        void Add(JsonElement entry)
        {
            try
            {
                if (Usable(entry.Deserialize(OnaJsonContext.Default.RouteDraft)) is { } draft) drafts.Add(draft);
            }
            catch (JsonException) { }
        }
    }

    /// <summary><paramref name="draft"/> as it can be restored; null when its
    /// points are not a route the chart can draw.</summary>
    private static RouteDraft? Usable(RouteDraft? draft)
    {
        if (draft?.Coords is not { Length: >= 2 } coords || !AreUsable(coords)) return null;
        return draft with
        {
            // Out of step with the points it would name the wrong ones.
            PointMeta = draft.PointMeta?.Length == coords.Length ? draft.PointMeta : null,
            OpenedCoords = draft.OpenedCoords is { } opened && AreUsable(opened) ? opened : null,
            SentCoords = draft.SentCoords is { } sent ? Array.FindAll(sent, s => s is not null && AreUsable(s)) : null,
            NewRoute = draft.NewRoute is { Id.Length: > 0, Sent: { } saves } made
                ? made with { Sent = Array.FindAll(saves, s => s is { Name: not null, Coords: not null } && AreUsable(s.Coords)) }
                : null,
        };
    }

    // One bad point takes the draft along: NaN or infinity makes the whole
    // line vanish from the chart.
    private static bool AreUsable(double[][] coords) => Array.TrueForAll(coords, c =>
        c is [var lat, var lon]
        && double.IsFinite(lat) && Math.Abs(lat) <= 90
        && double.IsFinite(lon) && Math.Abs(lon) <= MaxLongitude);
}
