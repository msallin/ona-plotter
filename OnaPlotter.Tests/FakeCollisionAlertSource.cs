using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>Test double for <see cref="ICollisionAlertSource"/>: covers
/// exactly the contexts in <see cref="Covered"/>. <see cref="None"/> is
/// the "no plugin" default for rule fixtures that don't care.</summary>
internal sealed class FakeCollisionAlertSource : ICollisionAlertSource
{
    public static FakeCollisionAlertSource None => new();

    public HashSet<string> Covered { get; } = new(StringComparer.Ordinal);
    public bool Enabled { get; set; } = true;
    public CollisionAlertsPresence Presence { get; set; } = CollisionAlertsPresence.Absent;
    public CollisionAlertsQuiet Quiet { get; set; } = CollisionAlertsQuiet.None;
    public bool QuietIsStale { get; set; }
    public string? OtherCpaPublisher { get; set; }

    public bool CoversTarget(AisVessel vessel, DateTime now) => Enabled && Covered.Contains(vessel.Context);
}
