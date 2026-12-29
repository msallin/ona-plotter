namespace OnaPlotter.Services.Mob;

/// <summary>Saved record of a raise, so a reload goes on with it.
/// <para><see cref="RaisedAtUtc"/> is the instant the helm pressed MOB.
/// A pin made after a reload counts from it too.</para>
/// <para><see cref="ClearRequested"/>: the helm cancelled while the POST
/// was out. The retry loop then deletes what the answer names and does not
/// send the raise again. Saved, so a reload in between does the
/// same.</para>
/// <para><see cref="ServerId"/> is the tail of the server's path: a UUID
/// of its own after a raise through <c>/notifications/mob</c>.</para></summary>
public sealed record PendingRaise(
    string LocalId,
    string? Message,
    double? Latitude,
    double? Longitude,
    string? ServerId = null,
    bool ClearRequested = false,
    DateTime? RaisedAtUtc = null);

/// <summary>Saved record of an alarm the server still has to delete, as its
/// MOB was cancelled here.
/// <para><see cref="Name"/> is the name of the MOB's path;
/// <see cref="AlarmId"/> is the id the server gave the alarm there, null
/// while it is not known. <see cref="LandUntil"/> marks the clear of a
/// raise the server never answered: until then a POST may still land, so
/// a list without the MOB does not finish the clear. The rest tells the
/// alarm from another one at the path of a plugin.</para></summary>
internal sealed record PendingAlarmClear(
    string Name,
    string? AlarmId,
    DateTime? LandUntil = null,
    string? Message = null,
    DateTime? CreatedAt = null,
    string? Source = null)
{
    internal MobAlarm Alarm => new(AlarmId, Message, CreatedAt, Source);

    /// <summary>This clear in the place of an earlier one of the same MOB,
    /// with what only that one knows of the path.</summary>
    public PendingAlarmClear Over(PendingAlarmClear earlier) => Name != earlier.Name ? this : this with
    {
        AlarmId = AlarmId ?? earlier.AlarmId,
        LandUntil = LandUntil ?? earlier.LandUntil,
    };
}

/// <summary>Saved record of a pin that still has to be set inactive on the
/// server, as its MOB has ended. The fields are those of the pin at that
/// time: it is written from them when the server's copy is not at hand.
/// <para><see cref="CheckServerFirst"/>: the MOB was cleared on another
/// plotter, which sees to the pin itself. It is read first, left alone when
/// it is already inactive or gone, and otherwise written from the server's
/// copy, so that plotter's edits survive.</para></summary>
internal sealed record PendingPinDeactivate(
    string WaypointId,
    string? Name,
    double Latitude,
    double Longitude,
    string? MobAlarmId,
    DateTime? CreatedAt,
    bool CheckServerFirst = false);

/// <summary>Both of the above in one record, as a version before them saved
/// a cancel. Read once, so that one still pending when the app is updated
/// goes on.</summary>
internal sealed record PendingClear(
    string NotificationId,
    bool NotificationDeletePending,
    string? WaypointId,
    bool WaypointDeactivatePending,
    string? WaypointName,
    double? WaypointLat,
    double? WaypointLon,
    string? WaypointMobAlarmId,
    DateTime? WaypointCreatedAt,
    bool WaypointCheckServerFirst = false,
    string? AlarmId = null,
    DateTime? LandUntil = null,
    string? AlarmMessage = null,
    DateTime? AlarmCreatedAt = null,
    string? AlarmSource = null)
{
    /// <summary>Only a raise from here can have an alarm id that is not
    /// known. A record without either is from when the name was the
    /// id.</summary>
    internal PendingAlarmClear? AlarmClear => !NotificationDeletePending ? null : new(
        NotificationId,
        AlarmId ?? (LandUntil is null && MobPath.NamesOneMob(NotificationId) ? NotificationId : null),
        LandUntil, AlarmMessage, AlarmCreatedAt, AlarmSource);

    internal PendingPinDeactivate? PinDeactivate =>
        WaypointDeactivatePending && this is { WaypointId: { Length: > 0 } id, WaypointLat: { } lat, WaypointLon: { } lon }
            ? new(id, WaypointName, lat, lon, WaypointMobAlarmId, WaypointCreatedAt, WaypointCheckServerFirst)
            : null;
}

/// <summary>Persistable record of the pin of a MOB raised here, kept
/// until the MOB ends. A session after a reload writes under the same
/// <see cref="WaypointId"/>. <see cref="RaisedAtUtc"/> is the instant the
/// helm pressed MOB: the pin carries it as <c>createdAt</c> on every PUT, so
/// the elapsed time on every plotter runs from the raise and not from when
/// the PUT got through. <see cref="Created"/>: the server has the pin.
/// <see cref="Rewritten"/>: it carries <see cref="ServerId"/> there.
/// Outlives the <see cref="PendingRaise"/>,
/// which the echo of the alarm retires while the pin may still be on its
/// way.</summary>
public sealed record PendingPin(
    string LocalId,
    string WaypointId,
    string Name,
    double Latitude,
    double Longitude,
    DateTime RaisedAtUtc,
    string? ServerId = null,
    bool Created = false,
    bool Rewritten = false);

/// <summary>Persistable record of a MOB the server holds, by its key
/// (<see cref="MobPath"/>). A page opened without a link shows it until the server
/// answers.</summary>
public sealed record KnownMob(
    string Id,
    string? Message,
    double? Latitude,
    double? Longitude,
    DateTime? CreatedAt,
    string? AlarmId = null,
    string? State = null,
    string? Source = null,
    string? Location = null);
