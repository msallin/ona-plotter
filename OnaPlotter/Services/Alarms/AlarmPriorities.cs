namespace OnaPlotter.Services.Alarms;

/// <summary>Every rule's <see cref="IAlarmRule.Priority"/>, lower first. It
/// only orders alarms that tie on severity, life safety and time to the
/// event, so equal values are allowed.</summary>
public static class AlarmPriorities
{
    // Someone's life depends on the answer.
    public const int Sart = 50;

    // Grounding, then what leaves a safety alarm blind, then the anchor.
    public const int Shallow = 100;
    public const int DepthLost = 110;
    public const int PositionLost = 120;
    public const int AnchorDrag = 140;
    public const int AnchorIncomplete = 145;

    // A tie.
    public const int Deadman = 150;
    public const int AnchorTide = 150;
    public const int Hazard = 150;

    // A tie on purpose: to the helm both are CPA.
    public const int Cpa = 200;
    public const int CollisionAlerts = 200;

    // A tie.
    public const int Approach = 250;
    public const int ServerNotification = 250;

    public const int WindShift = 300;
    public const int Weather = 400;
}
