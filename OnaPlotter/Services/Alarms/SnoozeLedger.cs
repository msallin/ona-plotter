using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// The targets the helm has snoozed and until when, kept in the browser's
/// storage so that a reload does not sound them again. It announces nothing:
/// its owner (<see cref="AlarmManager"/>) tells the listeners.
/// </summary>
public sealed class SnoozeLedger(IKeyValueStore storage, TimeProvider time, ILogger logger) : ISnoozeLedger
{
    private const string StorageKey = "alarmSnoozes.v1";

    private readonly Dictionary<string, SnoozedTarget> _snoozed = [];

    /// <inheritdoc/>
    public int SnoozeVersion { get; private set; }

    /// <summary>The snoozed targets, the one that ends first in front.</summary>
    public IReadOnlyList<SnoozedTarget> SnoozedTargets
    {
        get
        {
            SnoozedTarget[] targets = [.. _snoozed.Values];
            Array.Sort(targets, static (a, b) => a.ExpiresAt.CompareTo(b.ExpiresAt));
            return targets;
        }
    }

    /// <inheritdoc/>
    public bool IsSnoozed(string targetKey)
    {
        if (!_snoozed.TryGetValue(targetKey, out var snooze)) return false;
        if (time.GetUtcNow().UtcDateTime < snooze.ExpiresAt) return true;
        _snoozed.Remove(targetKey);
        SnoozeVersion++;
        return false;
    }

    /// <summary>True while a snoozed target's CPA alarm would be shared at
    /// <paramref name="path"/> (<see cref="CpaAlarmRule.PublishPathFor"/>).
    /// A path does not name its target back, so the snoozes are asked: they
    /// hold also while the boat is not tracked.</summary>
    public bool SharesSnoozedPath(string path)
    {
        if (_snoozed.Count == 0 || !path.StartsWith(CpaAlarmRule.PublishPrefix, StringComparison.Ordinal))
            return false;
        var published = path.AsSpan(CpaAlarmRule.PublishPrefix.Length);
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var (key, snooze) in _snoozed)
        {
            if (now < snooze.ExpiresAt && CpaAlarmRule.IsPublishSuffixOf(published, key)) return true;
        }
        return false;
    }

    /// <inheritdoc/>
    public DateTime? SnoozedUntil(string targetKey)
        => IsSnoozed(targetKey) ? _snoozed[targetKey].ExpiresAt : null;

    /// <summary>Snoozes a target, in place of a snooze it has. Not stored
    /// before <see cref="SaveAsync"/>.</summary>
    public void Add(SnoozedTarget target)
    {
        _snoozed[target.TargetKey] = target;
        SnoozeVersion++;
    }

    /// <summary>Ends a snooze; false when there is none. Not stored before
    /// <see cref="SaveAsync"/>.</summary>
    public bool Remove(string targetKey)
    {
        if (!_snoozed.Remove(targetKey)) return false;
        SnoozeVersion++;
        return true;
    }

    /// <summary>Ends and stores what has expired.</summary>
    public void Sweep(DateTime now)
    {
        bool isChanged = false;
        foreach (var (key, snooze) in _snoozed)
        {
            if (now >= snooze.ExpiresAt) isChanged |= _snoozed.Remove(key);
        }
        if (isChanged) ChangedByItself();
    }

    /// <summary>Moves the ends with a wall clock that was set, by the
    /// <paramref name="step"/> it made; a snooze would last longer by a step
    /// back otherwise.</summary>
    public void MoveBy(TimeSpan step)
    {
        if (_snoozed.Count == 0) return;
        foreach (var (key, snooze) in _snoozed.ToArray())
            _snoozed[key] = snooze with { ExpiresAt = snooze.ExpiresAt + step };
        ChangedByItself();
    }

    // Nobody waits for the write: SaveAsync handles its failures, and each
    // write replaces the whole list.
    private void ChangedByItself()
    {
        SnoozeVersion++;
        _ = SaveAsync();
    }

    /// <summary>Reads the stored snoozes that still run; true when there are
    /// any. Storage that cannot be read leaves the ledger as it is.</summary>
    public async Task<bool> LoadAsync()
    {
        try
        {
            var raw = await storage.GetAsync(StorageKey);
            if (string.IsNullOrWhiteSpace(raw)) return false;
            var now = time.GetUtcNow().UtcDateTime;
            foreach (var s in JsonSerializer.Deserialize(raw, OnaJsonContext.Default.SnoozedTargetArray) ?? [])
            {
                if (s is not null && s.ExpiresAt > now && !string.IsNullOrEmpty(s.TargetKey)) _snoozed[s.TargetKey] = s;
            }
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "[alarm.snooze] the stored snoozes cannot be read; none is in force");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[alarm.snooze] the browser storage cannot be read; no snooze is in force");
        }
        if (_snoozed.Count == 0) return false;
        SnoozeVersion++;
        return true;
    }

    /// <summary>Stores the snoozes. A failure is logged and costs only what a
    /// reload would have kept.</summary>
    public async Task SaveAsync()
    {
        try
        {
            SnoozedTarget[] targets = [.. _snoozed.Values];
            await storage.SetAsync(StorageKey, JsonSerializer.Serialize(targets, OnaJsonContext.Default.SnoozedTargetArray));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[alarm.snooze] the browser storage cannot be written; a reload forgets the snoozes");
        }
    }
}
