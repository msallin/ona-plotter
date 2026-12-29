using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Radar;

/// <summary>
/// The capabilities of the radars, each fetched until it is usable and then
/// kept: they don't change while the server knows the radar.
/// <para><see cref="Values"/> is replaced on every change, never
/// mutated.</para>
/// </summary>
internal sealed class RadarCapabilitiesCache(IRadarApi radarApi, ISignalKBaseUrl baseUrl, TimeProvider time, ILogger logger)
{
    private Dictionary<string, RadarCapabilities?> _values = new(StringComparer.Ordinal);
    // When the last fetch failed or came back provisional.
    private readonly Dictionary<string, DateTime> _failedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<RadarCapabilities?>> _fetches = new(StringComparer.Ordinal);

    /// <summary>What was fetched so far, a provisional body included.</summary>
    public IReadOnlyDictionary<string, RadarCapabilities?> Values => _values;

    public bool IsFetching(string radarId) => _fetches.ContainsKey(radarId);

    /// <summary>Forgets every radar that is not in
    /// <paramref name="radarIds"/>.</summary>
    public void Keep(IReadOnlySet<string> radarIds)
    {
        if (_values.Keys.Any(id => !radarIds.Contains(id)))
        {
            _values = new Dictionary<string, RadarCapabilities?>(
                _values.Where(v => radarIds.Contains(v.Key)), StringComparer.Ordinal);
        }
        foreach (var id in _failedAt.Keys.Where(id => !radarIds.Contains(id)).ToArray()) _failedAt.Remove(id);
    }

    /// <summary>Forgets everything: another server has other radars. A fetch
    /// that is still out no longer holds up one from the new
    /// server.</summary>
    public void Clear()
    {
        _values = new Dictionary<string, RadarCapabilities?>(StringComparer.Ordinal);
        _fetches.Clear();
        _failedAt.Clear();
    }

    /// <summary>Fetches capabilities, concurrently, for every id in <paramref name="radarIds"/> without usable ones:
    /// none cached, or a provisional body (the provider answered before
    /// it knew the radar). A failure is not cached; it is retried on a
    /// later pass, at most every
    /// <see cref="RadarOverlayManager.CapabilitiesRetrySpacing"/>.
    /// A fetch another pass already started is never repeated: a helm's
    /// tick (<paramref name="joinRunning"/>) waits for it, an automatic
    /// pass leaves the radar to the pass that started it, so one hanging
    /// fetch can't hold up a standby teardown elsewhere. Results are
    /// recorded as they come back: a synchronous step, and adding
    /// capabilities never invalidates what a pass of the manager is
    /// doing.</summary>
    public async Task PrefetchAsync(IEnumerable<string> radarIds, bool joinRunning, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        string server = baseUrl.BaseUrl;
        var owned = new List<(string Id, Task<RadarCapabilities?> Fetch)>();
        var awaited = new List<(string Id, Task<RadarCapabilities?> Fetch)>();
        foreach (var id in radarIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal))
        {
            if (_fetches.TryGetValue(id, out var running))
            {
                if (joinRunning) awaited.Add((id, running));
                continue;
            }
            if (!NeedsFetch(id) || !MayFetch(id, now)) continue;
            var fetch = FetchAsync(id, ct);
            _fetches[id] = fetch;
            owned.Add((id, fetch));
            awaited.Add((id, fetch));
        }
        if (awaited.Count == 0) return;
        try { await Task.WhenAll(awaited.Select(f => f.Fetch)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A joined fetch was cancelled with the pass that started it;
            // what did come back is still recorded.
        }
        finally
        {
            foreach (var (id, fetch) in owned)
            {
                if (_fetches.TryGetValue(id, out var current) && ReferenceEquals(current, fetch))
                    _fetches.Remove(id);
            }
        }
        // The last server's radar of this id may be another model.
        if (server != baseUrl.BaseUrl) return;
        Record(awaited
            .Where(f => f.Fetch.IsCompletedSuccessfully)
            .Select(f => (f.Id, f.Fetch.Result))
            .ToList());
    }

    private bool NeedsFetch(string radarId) =>
        !(_values.TryGetValue(radarId, out var caps) && caps is not null && !IsProvisional(caps));

    private async Task<RadarCapabilities?> FetchAsync(string radarId, CancellationToken ct)
    {
        try { return await radarApi.GetCapabilitiesAsync(radarId, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogHandledError($"[radar] capabilities fetch for {radarId} failed", ex);
            return null;
        }
    }

    private bool MayFetch(string radarId, DateTime now) =>
        !_failedAt.TryGetValue(radarId, out var failedAt) || now - failedAt >= RadarOverlayManager.CapabilitiesRetrySpacing;

    // Stores non-null results (one dictionary copy for the batch, so the
    // range dropdown re-renders once) and stamps failed or provisional
    // fetches for the retry spacing.
    private void Record(IReadOnlyList<(string Id, RadarCapabilities? Caps)> results)
    {
        if (results.Count == 0) return;
        var now = time.GetUtcNow().UtcDateTime;
        Dictionary<string, RadarCapabilities?>? next = null;
        foreach (var (id, caps) in results)
        {
            if (caps is null || IsProvisional(caps)) _failedAt[id] = now;
            else _failedAt.Remove(id);
            if (caps is null) continue;
            next ??= new Dictionary<string, RadarCapabilities?>(_values, StringComparer.Ordinal);
            next[id] = caps;
        }
        if (next is not null) _values = next;
    }

    /// <summary>A capabilities body that is kept for the UI but fetched
    /// again: no geometry, no maximum range, or no range list (neither
    /// <c>supportedRanges</c> nor the range control's
    /// <c>validValues</c>).</summary>
    public static bool IsProvisional(RadarCapabilities caps) =>
        caps is not { SpokesPerRevolution: > 0, MaxSpokeLength: > 0 }
        || caps.MaxRange <= 0
        || (caps.SupportedRanges.Length == 0
            && !(caps.Controls.TryGetValue("range", out var range)
                 && range.ValidValues is { Length: > 0 }));
}
