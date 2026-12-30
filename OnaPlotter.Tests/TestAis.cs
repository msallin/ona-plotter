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
    public static AisStore Store(TimeProvider? time = null, IMapDisplaySettings? settings = null,
        ILogger<AisStore>? logger = null) =>
        new(settings ?? new FakeSettings(), time ?? TestClock.New(), logger ?? NullLogger<AisStore>.Instance);

    public static AtonStore Atons(TimeProvider? time = null) => new(time ?? TestClock.New());

    public static AisVessel Vessel(string context, TimeProvider? time = null) =>
        new(context, time ?? TestClock.New(), NullLogger.Instance);

    /// <summary>Sets what a test needs on a vessel, where it builds it.</summary>
    public static AisVessel With(this AisVessel vessel, Action<AisVessel> set)
    {
        set(vessel);
        return vessel;
    }
}
