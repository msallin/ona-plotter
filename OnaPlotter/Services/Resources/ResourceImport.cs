using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Resources;

/// <summary>
/// Stores what an import file has through the <see cref="ResourceStore"/>. One
/// item after the other: that is gentle on a small server, and a cancel leaves
/// what is stored by then.
/// </summary>
internal sealed class ResourceImport(ResourceStore store, ILogger logger)
{
    // The last file that was not stored whole, and the ids its items were sent
    // with, by kind and place in the file. The same file imported again writes
    // them at the same ids, so what the server did take is not there twice.
    private (string Text, Dictionary<(ResourceKind Kind, int Index), string> Ids)? _unfinished;

    /// <summary>Stores the items of <paramref name="file"/>. Does not throw
    /// when it is cancelled: what was sent by then is in the outcome.</summary>
    /// <param name="text">The text of the file, by which it is known when it is
    /// imported again.</param>
    /// <param name="file">What is in it.</param>
    /// <param name="routeNames">The name of each of its routes, null to leave
    /// that one out.</param>
    /// <param name="onProgress">Gets the number of items done, after
    /// each.</param>
    /// <param name="ct">Cancels the import.</param>
    public async Task<ImportOutcome> StoreAsync(string text, ImportResult file, IReadOnlyList<string?> routeNames,
        Action<int> onProgress, CancellationToken ct)
    {
        var ids = _unfinished is { } last && last.Text == text ? last.Ids : [];
        _unfinished = (text, ids);
        var sent = new List<ImportedItem>();
        int done = 0, skipped = 0;
        bool isCancelled = false;
        foreach (var item in ItemsOf(file, routeNames, ct))
        {
            if (ct.IsCancellationRequested)
            {
                isCancelled = true;
                break;
            }
            if (item.Name is { } name)
            {
                if (!ids.TryGetValue((item.Kind, item.Index), out var id))
                    ids[(item.Kind, item.Index)] = id = ResourceId.New();
                try
                {
                    var (outcome, error) = await item.CreateAsync(id, name);
                    sent.Add(new(item.Kind, id, name, outcome, error));
                }
                catch (OperationCanceledException)
                {
                    // It was on its way.
                    sent.Add(new(item.Kind, id, name, WriteOutcome.Unknown));
                    isCancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogHandledError("Import of a resource failed", ex);
                    sent.Add(new(item.Kind, id, name, WriteOutcome.Refused, "the app had an error"));
                }
            }
            else skipped++;
            onProgress(++done);
        }
        if (sent.Count(i => i.Outcome == WriteOutcome.Stored) == file.TotalCount) _unfinished = null;
        return new(file, sent, done, skipped, isCancelled);
    }

    /// <summary>An item to store. <paramref name="CreateAsync"/> takes its id and
    /// its name.</summary>
    private sealed record Item(ResourceKind Kind, int Index, string? Name,
        Func<string, string, Task<(WriteOutcome Outcome, string? Error)>> CreateAsync);

    private IEnumerable<Item> ItemsOf(ImportResult file, IReadOnlyList<string?> routeNames, CancellationToken ct)
    {
        foreach (var (i, r) in file.Routes.Index())
            yield return new(ResourceKind.Route, i, routeNames[i], (id, name) => AnswerAsync(
                store.CreateRouteAsync(id, name, r.CoordsLatLon, r.PointMeta, r.Description, ct: ct)));
        foreach (var (i, w) in file.Waypoints.Index())
            yield return new(ResourceKind.Waypoint, i, w.Name, (id, name) => AnswerAsync(
                store.CreateWaypointAsync(new(id, name, w.Lat, w.Lon, w.Description), ct)));
        foreach (var (i, n) in file.Notes.Index())
            yield return new(ResourceKind.Note, i, n.Title, (id, title) => AnswerAsync(
                store.CreateNoteAsync(new(id, title, n.Description ?? "", n.Lat, n.Lon), ct)));
        foreach (var (i, r) in file.Regions.Index())
            yield return new(ResourceKind.Region, i, r.Name, (id, name) => AnswerAsync(
                store.CreatePolygonRegionAsync(new(id, name, r.Description ?? "", r.IsHazard), r.RingLatLon, ct)));

        static async Task<(WriteOutcome, string?)> AnswerAsync<T>(Task<ResourceWriteResult<T>> write) where T : class
        {
            var r = await write;
            return (r.Outcome, r.Error);
        }
    }
}

/// <summary>An item of an import file that was sent to the server.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Id">The id it was sent with.</param>
/// <param name="Name">Its name.</param>
/// <param name="Outcome">What became of it.</param>
/// <param name="Error">Why it was not stored, for the helm.</param>
public sealed record ImportedItem(ResourceKind Kind, string Id, string Name, WriteOutcome Outcome, string? Error = null);

/// <summary>What became of an import.</summary>
/// <param name="File">What the file has.</param>
/// <param name="Sent">What was sent of it, in that order.</param>
/// <param name="Done">How many items it got through, those left out
/// included.</param>
/// <param name="Skipped">The routes the helm left out.</param>
/// <param name="IsCancelled">Whether it ended before the last item.</param>
public sealed record ImportOutcome(
    ImportResult File, IReadOnlyList<ImportedItem> Sent, int Done, int Skipped, bool IsCancelled)
{
    private static readonly ResourceKind[] s_kinds =
        [ResourceKind.Route, ResourceKind.Waypoint, ResourceKind.Note, ResourceKind.Region];

    public IEnumerable<string> StoredRouteIds =>
        Sent.Where(i => i is { Kind: ResourceKind.Route, Outcome: WriteOutcome.Stored }).Select(i => i.Id);

    /// <summary>The outcome in the helm's words, and how much it matters.
    /// <code>
    /// "Imported 2 routes, 0 waypoints, 1 note, 0 regions."
    /// "Imported 0 routes, ... 0 regions. 2 failed: not logged in (note 'Fuel', region 'Kelp')"
    /// </code>
    /// </summary>
    public (string Text, ToastLevel Level) Summary()
    {
        string text = "Imported " + string.Join(", ", s_kinds.Select(k => Tally(k, WriteOutcome.Stored)));
        var unanswered = s_kinds.Where(k => CountOf(k, WriteOutcome.Unknown) > 0)
            .Select(k => Tally(k, WriteOutcome.Unknown)).ToList();
        if (File.IgnoredTracks > 0)
            text += $" ({Counted(File.IgnoredTracks, "track")} ignored: the file already has routes)";
        if (File.LostTrackFixes > 0)
            text += $" ({Counted(File.LostTrackFixes, "track point")} left out: not on the chart)";
        if (unanswered.Count > 0)
            text += $"; no answer for {string.Join(", ", unanswered)}, which may have been saved";
        if (IsCancelled)
            text += $" (cancelled at {Done} of {File.TotalCount})";
        text += ".";
        if (unanswered.Count > 0)
            text += " Importing the file again from this page does not double them.";

        List<UnusableItem> failed =
        [
            .. File.Unusable,
            .. Sent.Where(i => i.Outcome is not (WriteOutcome.Stored or WriteOutcome.Unknown))
                .Select(i => new UnusableItem($"{i.Kind.Names().Word} '{i.Name}'", i.Error ?? "server rejected")),
        ];
        if (failed.Count > 0) return ($"{text} {failed.Count} failed: {Reasons(failed)}", ToastLevel.Error);
        if (unanswered.Count > 0 || IsCancelled || File.LostTrackFixes > 0) return (text, ToastLevel.Warning);
        if (Skipped > 0) return ($"{text} {Counted(Skipped, "route")} skipped by helm.", ToastLevel.Info);
        return (text, ToastLevel.Success);
    }

    private int CountOf(ResourceKind kind, WriteOutcome outcome) =>
        Sent.Count(i => i.Kind == kind && i.Outcome == outcome);

    private string Tally(ResourceKind kind, WriteOutcome outcome) =>
        Counted(CountOf(kind, outcome), kind.Names().Word);

    private static string Counted(int count, string word) => $"{count} {word}{(count == 1 ? "" : "s")}";

    // "not logged in (route 'Home', note 'Fuel'); HTTP 500 (region 'Kelp')"
    private static string Reasons(List<UnusableItem> failed)
    {
        var reasons = failed.GroupBy(f => f.Reason, f => f.Item).ToList();
        return string.Join("; ", reasons.Take(StandingNotice.MaxNames)
                .Select(g => $"{g.Key} ({StandingNotice.List(g.ToList())})"))
            + (reasons.Count > StandingNotice.MaxNames ? "; ..." : "");
    }
}
