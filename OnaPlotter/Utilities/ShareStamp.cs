using System.Globalization;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Utilities;

/// <summary>
/// Who hands a point out of this plotter, and when: the <c>sharedBy</c> and
/// <c>sharedAt</c> properties of a shared or exported GeoJSON point.
/// <code>
///   "sharedBy": { "name": "Ona", "mmsi": "269123456", "callSign": "HE1234" },
///   "sharedAt": "2026-12-26T14:05:00.0000000Z"
/// </code>
/// <c>createdAt</c> stays when the point was made, a MOB's time.
/// </summary>
public sealed record ShareStamp(VesselIdentity By, DateTimeOffset At)
{
    public static ShareStamp Now(ISignalkClient boat, TimeProvider time) => new(boat.OwnIdentity, time.GetUtcNow());

    /// <summary>Null when nothing is known of the vessel, so that the
    /// property is left out.</summary>
    internal GeoJsonSharedBy? SharedBy
    {
        get
        {
            string? name = Known(By.Name), mmsi = Known(By.Mmsi), callSign = Known(By.CallSign);
            return name is null && mmsi is null && callSign is null ? null : new(name, mmsi, callSign);
        }
    }

    internal string SharedAt => At.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);

    private static string? Known(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
