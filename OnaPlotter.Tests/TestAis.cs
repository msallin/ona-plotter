using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Tests;

/// <summary>AIS stores and targets for tests. Without a clock of its own a
/// test gets one standing at <see cref="TestClock.FixedUtcNow"/>.</summary>
internal static class TestAis
{
    private static readonly ConditionalWeakTable<AisVessel, TimeProvider> Clocks = [];

    public static AisStore Store(TimeProvider? time = null, IMapDisplaySettings? settings = null,
        ILogger<AisStore>? logger = null) =>
        new(settings ?? new FakeSettings(), time ?? TestClock.New(), logger ?? NullLogger<AisStore>.Instance);

    public static AtonStore Atons(TimeProvider? time = null) => new(time ?? TestClock.New());

    public static AisVessel Vessel(string context, TimeProvider? time = null)
    {
        time ??= TestClock.New();
        var vessel = new AisVessel(context, time, NullLogger.Instance);
        Clocks.Add(vessel, time);
        return vessel;
    }

    /// <summary>Applies a value observed at <paramref name="observedUtc"/>;
    /// null for now, on the clock <see cref="Vessel"/> made the vessel
    /// with.</summary>
    public static bool Apply(this AisVessel vessel, string path, DeltaValue value, DateTime? observedUtc = null) =>
        vessel.Apply(path, value, new Observation(observedUtc ?? NowOf(vessel)));

    private static DateTime NowOf(AisVessel vessel) =>
        Clocks.TryGetValue(vessel, out var time)
            ? time.GetUtcNow().UtcDateTime
            : throw new InvalidOperationException("Not made by TestAis.Vessel: say when the value was observed");

    /// <summary>Sets what a test needs on a vessel, where it builds it.</summary>
    public static AisVessel With(this AisVessel vessel, Action<AisVessel> set)
    {
        set(vessel);
        return vessel;
    }
}
