namespace OnaPlotter.Services.ServerNotifications;

/// <summary>
/// What one notification states, for
/// <see cref="ServerNotificationStore.Apply"/>:
/// <code>
/// {"state":"alarm","message":"Bilge","method":["sound"],"location":"Engine Room"}
///   -> State "alarm", Message "Bilge", MethodIncludesSound true, Location "Engine Room"
/// </code>
/// A part that is not stated is null. A null <see cref="State"/>, as "normal"
/// and "cleared", states that there is no alarm.
/// </summary>
public readonly record struct NotificationValue
{
    public string? State { get; init; }
    public string? Message { get; init; }

    /// <summary>The notification's UUID, of a Signal K v2 server
    /// (2.21 on).</summary>
    public string? Id { get; init; }

    /// <summary>The acknowledge and silence flags, of the same
    /// servers.</summary>
    public NotificationStatus? Status { get; init; }

    public double? Latitude { get; init; }
    public double? Longitude { get; init; }

    /// <summary>When it was raised, so that a MOB shows the same time on
    /// every plotter.</summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>Whether <c>method</c> names "sound"; null without one, which
    /// counts as audible.</summary>
    public bool? MethodIncludesSound { get; init; }

    public CollisionAlertData? Collision { get; init; }
    public string? TargetRef { get; init; }
    public string? Source { get; init; }

    /// <summary>As the server sent it: a blank one is none.</summary>
    public string? Location { get; init; }
}
