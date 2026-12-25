using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Map.Ais;

/// <summary>
/// Builders for the <see cref="AisUpdatePayload"/> sequences the AIS
/// scene tests replay, and readers that copy scene state out of spans
/// so async tests can assert on it.
/// </summary>
internal static class AisPayloads
{
    public const string NowUtc = "2025-01-01T12:00:00Z";
    public const string A = "vessels.urn:mrn:imo:mmsi:211000001";
    public const string B = "vessels.urn:mrn:imo:mmsi:211000002";
    public const string C = "vessels.urn:mrn:imo:mmsi:211000003";

    /// <summary>A scene on a fake clock at <see cref="TestClock.FixedUtcNow"/>,
    /// logging nowhere unless a logger is given.</summary>
    public static AisScene NewScene(TimeProvider? time = null, ILogger<AisScene>? logger = null) =>
        new(time ?? new FakeTimeProvider(TestClock.FixedUtcNow), logger ?? NullLogger<AisScene>.Instance);

    public static AisVesselStatic Identity(string name = "Freya", string? sart = null, bool radar = false,
        string shipColor = "#3b82f6", string? title = null) => new()
    {
        Name = name,
        // A beacon's MMSI is in its ITU range, as the controller's
        // classification (AisSart) needs.
        Mmsi = sart switch { "SART" => "970000001", "MOB" => "972000001", "EPIRB" => "974000001", _ => "211000001" },
        Radar = radar,
        SartCategory = sart,
        ShipColor = shipColor,
        DisplayName = name,
        Title = title ?? name,
    };

    /// <summary>A vessel at (<paramref name="lat"/>, <paramref name="lon"/>);
    /// pass <paramref name="identity"/> for a first appearance or a full
    /// snapshot.</summary>
    public static AisVesselPayload Vessel(string context, double lat = 54.0, double lon = 11.0,
        AisVesselStatic? identity = null, double[]? trail = null, double[]? append = null, int trim = 0) => new()
    {
        Context = context,
        Static = identity,
        Lat = lat,
        Lon = lon,
        RotationRad = 1.0,
        MarkerTone = AisTone.Ship,
        VectorTone = AisTone.Ship,
        Label = AisLabel.Declutter,
        Trail = trail,
        TrailAppend = append,
        TrailTrim = trim,
    };

    /// <summary>A vessel in a CPA band with both CPA points.</summary>
    public static AisVesselPayload Threat(AisVesselPayload v, AisCpaOverlay overlay,
        double cpaLat = 54.01, double cpaLon = 11.01, double? ownLat = 54.02, double? ownLon = 11.0,
        double cpaNm = 0.12, double tcpaMin = 9) => v with
    {
        CpaOverlay = overlay,
        CpaThreat = overlay == AisCpaOverlay.Alarm ? Cpa.Threat.Alarm : Cpa.Threat.Warn,
        CpaNm = cpaNm,
        TcpaMin = tcpaMin,
        CpaPointLat = cpaLat,
        CpaPointLon = cpaLon,
        OwnCpaPointLat = ownLat,
        OwnCpaPointLon = ownLon,
        MarkerTone = overlay == AisCpaOverlay.Alarm ? AisTone.Danger : v.MarkerTone,
        Pulse = overlay == AisCpaOverlay.Alarm,
    };

    public static AisUpdatePayload Full(int seq, params AisVesselPayload[] vessels) =>
        new(seq, AisUpdatePayload.FullSnapshot, vessels, []);

    public static AisUpdatePayload Delta(int seq, int baseSeq, AisVesselPayload[] vessels, params string[] removed) =>
        new(seq, baseSeq, vessels, removed);

    /// <summary>Flat wire trail for the given (lat, lon) pairs.</summary>
    public static double[] Wire(params (double Lat, double Lon)[] points)
    {
        var flat = new double[points.Length * 2];
        for (int i = 0; i < points.Length; i++)
        {
            flat[2 * i] = points[i].Lat;
            flat[2 * i + 1] = points[i].Lon;
        }
        return flat;
    }

    public static WorldPoint[] World(params (double Lat, double Lon)[] points) =>
        [.. points.Select(p => Projection.ToWorld(p.Lat, p.Lon))];

    public static int SlotOf(AisScene scene, string context) =>
        scene.TryGetSlot(context, out int slot) ? slot : throw new InvalidOperationException($"{context} is not held");

    /// <summary>The trail of <paramref name="context"/>, oldest first.</summary>
    public static WorldPoint[] TrailOf(AisScene scene, string context) => Points(scene.Trail(SlotOf(scene, context)));

    public static WorldPoint[] Points(AisTrail trail)
    {
        trail.GetHalves(out var head, out var tail);
        return [.. head, .. tail];
    }

    public static WorldPoint PositionOf(AisScene scene, string context) => scene.Positions[SlotOf(scene, context)];

    /// <summary>The contexts held, sorted.</summary>
    public static string[] Contexts(AisScene scene)
    {
        var list = new List<string>();
        for (int slot = 0; slot < scene.SlotCount; slot++)
        {
            if (scene.IsLive(slot)) list.Add(scene.Context(slot));
        }
        list.Sort(StringComparer.Ordinal);
        return [.. list];
    }

    /// <summary>The changes since the last take, copied out of the spans.</summary>
    public static (AisSlotChange[] Changed, AisSlotRemoval[] Removed) Take(AisScene scene)
    {
        var changes = scene.TakeChanges();
        return (changes.Changed.ToArray(), changes.Removed.ToArray());
    }
}
