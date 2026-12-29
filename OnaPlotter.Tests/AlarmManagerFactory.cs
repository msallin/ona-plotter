using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>Builds an <see cref="AlarmManager"/> with the fakes every
/// test needs (in-memory storage, <see cref="FakeSettings"/>) so a
/// fixture only names what it cares about. The manager itself requires
/// all five dependencies.</summary>
internal static class AlarmManagerFactory
{
    public static AlarmManager Create(IEnumerable<IAlarmRule> rules, TimeProvider time,
        FakeSettings? settings = null, IKeyValueStore? kv = null, IUnitPreferences? units = null,
        ILogger<AlarmManager>? logger = null)
        => new(rules, kv ?? new InMemoryKv(), settings ?? new FakeSettings(),
            units ?? new FakeUnitPreferences(), time, logger ?? NullLogger<AlarmManager>.Instance);
}
