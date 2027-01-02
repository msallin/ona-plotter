using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>Dictionary-backed <see cref="ISnoozeLedger"/> for the views
/// that follow the helm's snoozes (chart chip, vessel list).</summary>
internal sealed class FakeSnoozeLedger : ISnoozeLedger, ICpaDismissals
{
    private readonly Dictionary<string, DateTime> _until = new(StringComparer.Ordinal);

    public static FakeSnoozeLedger None => new();

    public int SnoozeVersion { get; private set; }

    // Nothing dismissed: tests of that run a real manager.
    public int DismissVersion => 0;

    public bool IsCpaDismissed(string targetKey) => false;

    public void Snooze(string targetKey, DateTime until)
    {
        _until[targetKey] = until;
        SnoozeVersion++;
    }

    public void Unsnooze(string targetKey)
    {
        if (_until.Remove(targetKey)) SnoozeVersion++;
    }

    public DateTime? SnoozedUntil(string targetKey)
        => _until.TryGetValue(targetKey, out var u) ? u : null;

    public bool IsSnoozed(string targetKey) => _until.ContainsKey(targetKey);
}
