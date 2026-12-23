using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Resources;

/// <summary>
/// Writes the resources of one type. <see cref="ResourceStore"/> has one per
/// type. What the server has taken is in the cache afterwards, and with it on
/// the chart and in the hazard alarm: with the WebSocket down there is no delta
/// to bring it, and a reload may fail. A write, a delta and a read of the list
/// that cross each other do not undo one another.
/// </summary>
/// <param name="lists">The lists and the cache of the type.</param>
/// <param name="get">Reads one resource from the server.</param>
/// <param name="delete">Deletes one on the server.</param>
/// <param name="time">The clock of the limits.</param>
internal sealed class ResourceWriter<T>(
    ResourceListReader<T> lists,
    Func<string, CancellationToken, Task<ApiResult<T>>> get,
    Func<string, CancellationToken, Task<ApiResult>> delete,
    TimeProvider time) where T : class, IStoredResource
{
    private const int NotFound = (int)System.Net.HttpStatusCode.NotFound;
    private const int Ok = (int)System.Net.HttpStatusCode.OK;
    private const int MaxReads = 3;
    private static readonly TimeSpan s_readAfterWriteLimit = TimeSpan.FromSeconds(5);

    private readonly ResourceTypeCache<T> _cache = lists.Cache;

    // What this app sent as new, by id, as the server may have it: every
    // version since the last that was stored, and that one. Kept until it is
    // deleted here, for the same id may be sent again at any time (an import
    // repeated); it is mostly the very object the cache has.
    private readonly Dictionary<string, List<T>> _created = new(StringComparer.Ordinal);

    /// <summary>Creates a resource at an id the app chose, or writes it anew
    /// when it was sent before, so that trying again after a lost answer leaves
    /// one: not over what was made of it since.</summary>
    public Task<ResourceWriteResult<T>> CreateAsync(
        string id, Func<Task<ResourceWriteResult<T>>> create, CancellationToken ct) =>
        WriteAsync(id, async arrived =>
        {
            if (_created.TryGetValue(id, out var sent))
            {
                var read = await ReadAsync(id, arrived, ct);
                if (read.Value is null && read.StatusCode != NotFound) return NotRead(read);
                if (read.Value is { } there && !sent.Exists(s => ResourceContentEquality.SameStored(s, there)))
                    return ResourceWriteResult<T>.Changed("it was saved before and changed since; edit that one");
                arrived.Clear();
            }
            else sent = [];
            var r = await create();
            if (r.Value is { } written)
            {
                if (r.Success) sent.Clear();
                sent.Add(written);
                _created[id] = sent;
            }
            return r;
        }, ct);

    /// <summary>Runs <paramref name="write"/> over what the server has now. The
    /// cache may have missed another client's change, which the write would
    /// undo, or its deletion, which it would bring back. What was read is in
    /// the cache then, also when the write is refused: the helm sees what the
    /// refusal is about.</summary>
    public Task<ResourceWriteResult<T>> UpdateAsync(
        string id, Func<T, Task<ResourceWriteResult<T>>> write, CancellationToken ct) =>
        WriteAsync(id, async arrived =>
        {
            var read = await ReadAsync(id, arrived, ct);
            if (read.Value is { } stored)
            {
                // The read has what arrived until here.
                arrived.Clear();
                return await write(stored);
            }
            return read.StatusCode == NotFound
                ? new(WriteOutcome.Gone, Error: "it is not on the server any more")
                : NotRead(read);
        }, ct);

    /// <summary>Deletes a resource on the server, then from the cache. One the
    /// server does not have counts as deleted; after a lost answer the server is
    /// asked whether it has it.</summary>
    public Task<ApiResult> DeleteAsync(string id) => ListenAsync(id, async arrived =>
    {
        var r = await delete(id, CancellationToken.None);
        bool wasTakenOff = arrived.Exists(a => a.IsGone);
        if (r.Success || r.StatusCode == NotFound)
        {
            // Its delta took it off already, ours or that of another client
            // who was faster. What is in the cache by now came after.
            if (!wasTakenOff) _cache.Remove(id);
        }
        else if (!r.IsOutcomeUnknown && !wasTakenOff || await ReadAfterAsync(id, arrived) is not { StatusCode: NotFound })
            return r;
        _created.Remove(id);
        return ApiResult.Ok;
    });

    // One the server sent that cannot be read is what another client made of
    // it: asking again does not help.
    private static ResourceWriteResult<T> NotRead(ApiResult<T> read)
    {
        string error = $"{read.Error ?? "the server did not send it"}; this time nothing was written";
        return read.StatusCode == Ok ? ResourceWriteResult<T>.Changed(error) : ResourceWriteResult<T>.Refused(error);
    }

    /// <summary>Runs <paramref name="write"/> and puts what it stored in the
    /// cache. It gets the list of what arrives for the resource
    /// meanwhile.</summary>
    /// <param name="id">The resource's id.</param>
    /// <param name="write">The write.</param>
    /// <param name="ct">Gives the write up, which throws unless it was
    /// answered by then.</param>
    private Task<ResourceWriteResult<T>> WriteAsync(
        string id, Func<List<ResourceArrival<T>>, Task<ResourceWriteResult<T>>> write, CancellationToken ct) => ListenAsync(id, async arrived =>
    {
        var r = await write(arrived);
        if (r.Outcome is WriteOutcome.Unknown) ct.ThrowIfCancellationRequested();
        if (!r.Success) return r;
        // The server sends the delta of a write before it answers the write.
        // Once that has arrived, whatever is in the cache is at least as new:
        // putting the written one there would undo another client's change that
        // came after it.
        if (arrived.Exists(a => a.Value is { } v && ResourceContentEquality.SameStored(v, r.Value))) return r;
        bool hasOther = arrived.Count > 0;
        _cache.Apply(id, r.Value);
        // What else arrived is most likely from before the write, for the deltas
        // come in order and that of the write is not here yet. Only the server
        // knows; without its answer the written one stays until the list is read
        // again.
        if (hasOther) await ReadAfterAsync(id, arrived);
        return r;
    });

    /// <summary>Runs <paramref name="act"/> with the list of what arrives for
    /// the resource meanwhile.</summary>
    private async Task<TResult> ListenAsync<TResult>(string id, Func<List<ResourceArrival<T>>, Task<TResult>> act)
    {
        List<ResourceArrival<T>> arrived = [];
        void Note(string changed, ResourceArrival<T> value)
        {
            if (changed == id) arrived.Add(value);
        }
        _cache.Arrived += Note;
        try { return await act(arrived); }
        finally { _cache.Arrived -= Note; }
    }

    /// <summary>Reads what became of the resource after a write or a delete
    /// (<see cref="ReadAsync"/>). Null when the server does not tell; the list is
    /// read again then. What was sent is done, so giving it up does not end this;
    /// its own limit does, for the helm waits.</summary>
    private async Task<ApiResult<T>?> ReadAfterAsync(string id, List<ResourceArrival<T>> arrived)
    {
        using var limit = new CancellationTokenSource(s_readAfterWriteLimit, time);
        try
        {
            var read = await ReadAsync(id, arrived, limit.Token);
            if (read.Value is not null || read.StatusCode == NotFound) return read;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
        lists.RequestReRead();
        return null;
    }

    /// <summary>Reads a resource from the server into the cache, or takes it
    /// off there (status 404). Asks again when something else has
    /// <paramref name="arrived"/> for it while the answer was on its way:
    /// either may be the newer one.</summary>
    private async Task<ApiResult<T>> ReadAsync(string id, List<ResourceArrival<T>> arrived, CancellationToken ct)
    {
        for (int reads = 0; reads < MaxReads; reads++)
        {
            int before = arrived.Count;
            object? refresh = _cache.CurrentRefresh;
            var read = await get(id, ct);
            if (read.Value is null && read.StatusCode != NotFound) return read;
            if (arrived.Count == before || IsSame(arrived[^1], read.Value))
            {
                _cache.ApplyRead(id, read.Value, refresh);
                return read;
            }
        }
        return ApiResult<T>.Fail("it keeps being changed on another plotter");

        // A version of no use is never the same as what was read: that is
        // usable, or the server has none.
        static bool IsSame(ResourceArrival<T> a, T? read) =>
            read is null ? a.IsGone : a.Value is { } v && ResourceContentEquality.SameStored(v, read);
    }
}
