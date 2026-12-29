using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>States a notification in one line.</summary>
internal static class ServerNotificationStoreArguments
{
    public static bool Apply(this ServerNotificationStore store, string path, string? state, string? message,
        string? id = null, NotificationStatus? status = null,
        double? latitude = null, double? longitude = null,
        DateTime? createdAt = null, bool? methodIncludesSound = null,
        CollisionAlertData? collision = null, string? targetRef = null, string? source = null,
        string? location = null) =>
        store.Apply(path, new NotificationValue
        {
            State = state, Message = message, Id = id, Status = status,
            Latitude = latitude, Longitude = longitude, CreatedAt = createdAt,
            MethodIncludesSound = methodIncludesSound, Collision = collision, TargetRef = targetRef,
            Source = source, Location = location,
        });
}
