using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services.Mob;

/// <summary>Who raised a MOB: the server's alarm id, one per device and path,
/// and the delta's <c>$source</c>. The id is new after a server restart; the
/// REST list has no source, and older servers have no id. A device whose
/// source changes while its MOB is up counts as another raiser: the old entry
/// stays until the helm cancels.</summary>
internal readonly record struct MobRaiser(string? Id, string? Source)
{
    /// <summary>The source, unless it stands for many: whoever raises
    /// through the notifications API has the same.</summary>
    public string? Device => Source == ClosestApproachPublishers.NotificationsApiSource ? null : Source;

    public bool IsKnown => Id is not null || Source is not null;

    /// <summary>Whether both are the same. When in doubt they are not, so
    /// that neither hides or ends the other; only one of whom nothing is
    /// known may be anybody.</summary>
    public bool Is(MobRaiser other)
    {
        if (!IsKnown || !other.IsKnown) return true;
        if (Id is not null && Id == other.Id) return true;
        if (Source is null || Source != other.Source) return false;
        return Device is not null || Id is null || other.Id is null;
    }
}

/// <summary>What the server says of a MOB that tells it from another one at
/// the same path: a plugin's path and alarm id stay the same from one person
/// to the next.</summary>
internal readonly record struct MobAlarm(string? Id, string? Message, DateTime? CreatedAt, string? Source)
{
    public MobRaiser Raiser => new(Id, Source);

    /// <summary>An id or a source only one of the two has says
    /// nothing.</summary>
    public bool Is(MobAlarm other) =>
        Message == other.Message && CreatedAt == other.CreatedAt
        && (Id is not null && other.Id is not null
            ? Id == other.Id
            : Source is null || other.Source is null || Source == other.Source);
}
