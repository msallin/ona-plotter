using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Map.Ais;

/// <summary>
/// Builders for the <see cref="AisUpdatePayload"/> sequences the AIS
/// scene tests replay, and readers that copy scene state out of refs
/// and spans so async tests can assert on it.
/// </summary>
internal static class AisPayloads
{
    public const string NowUtc = "2025-01-01T12:00:00Z";
    public const string A = "vessels.urn:mrn:imo:mmsi:211000001";
    public const string B = "vessels.urn:mrn:imo:mmsi:211000002";
    public const string C = "vessels.urn:mrn:imo:mmsi:211000003";

    /// <summary>The ship colour <see cref="Identity"/> gives by default.</summary>
    public static readonly Rgba ShipBlue = new(0x3b, 0x82, 0xf6, 255);

    public static AisScene NewScene() => new();

    public static AisVesselStatic Identity(string name = "Freya", BeaconKind beacon = BeaconKind.None, bool radar = false,
        Rgba? shipColor = null, string? title = null) => new()
    {
        Name = name,
        // A beacon's MMSI is in its ITU range, as the controller's
        // classification (AisSart) gives.
        Mmsi = beacon switch { BeaconKind.Sart => "970000001", BeaconKind.Mob => "972000001", BeaconKind.Epirb => "974000001", _ => "211000001" },
        Radar = radar,
        Beacon = beacon,
        ShipColor = shipColor ?? ShipBlue,
        DisplayName = name,
        Title = title ?? name,
    };

    /// <summary>A vessel at (<paramref name="lat"/>, <paramref name="lon"/>);
    /// pass <paramref name="identity"/> for a first appearance or a full
    /// snapshot.</summary>
    public static AisVesselUpdate Vessel(string context, double lat = 54.0, double lon = 11.0,
        AisVesselStatic? identity = null, double[]? trail = null, double[]? append = null, int trim = 0) => new()
    {
        Payload = new()
        {
            Context = context,
            Lat = lat,
            Lon = lon,
            RotationRad = 1.0,
            MarkerTone = AisTone.Ship,
            VectorTone = AisTone.Ship,
            Label = AisLabel.Declutter,
        },
        Static = identity,
        Trail = trail,
        TrailAppend = append,
        TrailTrim = trim,
    };

    /// <summary><paramref name="v"/> with its dynamic state changed.</summary>
    public static AisVesselUpdate WithPayload(this AisVesselUpdate v, Func<AisVesselPayload, AisVesselPayload> change) =>
        v with { Payload = change(v.Payload) };

    /// <summary>A vessel in a CPA band with both CPA points.</summary>
    public static AisVesselUpdate Threat(AisVesselUpdate v, AisCpaOverlay overlay,
        double cpaLat = 54.01, double cpaLon = 11.01, double? ownLat = 54.02, double? ownLon = 11.0,
        double cpaNm = 0.12, double tcpaMin = 9) => v.WithPayload(p => p with
    {
        CpaOverlay = overlay,
        CpaThreat = overlay == AisCpaOverlay.Alarm ? Cpa.Threat.Alarm : Cpa.Threat.Warn,
        Cpa = new(cpaNm, Unit.NauticalMiles, 2),
        TcpaMin = tcpaMin,
        CpaPointLat = cpaLat,
        CpaPointLon = cpaLon,
        OwnCpaPointLat = ownLat,
        OwnCpaPointLon = ownLon,
        MarkerTone = overlay == AisCpaOverlay.Alarm ? AisTone.Danger : p.MarkerTone,
        Pulse = overlay == AisCpaOverlay.Alarm,
    });

    public static AisUpdatePayload Full(int seq, params AisVesselUpdate[] vessels) =>
        new(seq, AisUpdatePayload.FullSnapshot, vessels, []);

    public static AisUpdatePayload Delta(int seq, int baseSeq, AisVesselUpdate[] vessels, params string[] removed) =>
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

    public static WorldPoint PositionOf(AisScene scene, string context) => scene[SlotOf(scene, context)].Position;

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
