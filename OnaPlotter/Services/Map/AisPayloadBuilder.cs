using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// What the chart gets of one AIS target: colour roles, staleness opacity,
/// label, CPA overlay and the popup's figures and texts
/// (<see cref="AisVesselPresentation"/>), from the vessel and its rating.
/// </summary>
internal static class AisPayloadBuilder
{
    /// <summary>What is the same for every vessel of a push.</summary>
    /// <param name="CpaFrom">Own position and true course, for own ship's CPA
    /// point; null without a true course or a speed.</param>
    /// <param name="CpaOwn">Own state the targets were judged with
    /// (<see cref="TargetThreats.Tick.Own"/>).</param>
    /// <param name="OwnFix">Where ranges and bearings are from; null without a
    /// live fix.</param>
    /// <param name="Shown">The reference the popup's COG / HDG / BRG are
    /// printed in (the helm's course reference).</param>
    /// <param name="Units">The helm's units, for the texts and what the numbers
    /// are rounded to.</param>
    public readonly record struct Tick(
        (double Lat, double Lon, double Cog)? CpaFrom, CpaOwnState? CpaOwn, (double Lat, double Lon)? OwnFix,
        DateTime NowUtc, double CogVectorMinutes, double InactiveSeconds,
        ShownReference Shown, UnitSystem Units)
    {
        public static Tick Of(NavigationData own, CpaOwnState? cpaOwn, IAppSettings settings, UnitSystem units, DateTime nowUtc)
        {
            (double Lat, double Lon)? fix = own.Latitude is { } lat && own.Longitude is { } lon
                && double.IsFinite(lat) && double.IsFinite(lon) ? (lat, lon) : null;
            return new Tick(
                CpaFromOf(own, fix), cpaOwn, own.IsPositionStale ? null : fix,
                nowUtc, settings.AisCogVectorMinutes, settings.AisInactiveMinutes * 60.0,
                own.ShownReference, units);
        }

        // True-north COG: the own CPA point is drawn from it, whatever the
        // HUD displays. Without a true (or corrected) COG none is drawn; the
        // alarm band still comes from CpaOwnState's approximate course. Last
        // known through a short GPS gap, as the alarm.
        private static (double, double, double)? CpaFromOf(NavigationData own, (double Lat, double Lon)? fix) =>
            fix is var (lat, lon) && own.SpeedOverGroundLastKnown is not null
                && own.CourseOverGroundTrueStrictLastKnown is { } cog
                ? (lat, lon, cog)
                : null;
    }

    /// <summary>Inputs to <see cref="AisVesselStatic"/>.</summary>
    public readonly record struct StaticKey(
        string? Name, string? Mmsi, string? Callsign, string? ShipType,
        double? LoaM, double? BeamM, bool Buddy, bool Radar, string Context, Unit Length);

    public static StaticKey KeyOf(AisVessel v, Unit length) => new(
        v.Name, v.Mmsi, v.Callsign, v.ShipType,
        v.LengthOverallMeters, v.BeamMeters,
        v.IsBuddy, AisVesselPresentation.IsRadar(v), v.Context, length);

    /// <summary>The identity fields of one vessel.</summary>
    public static AisVesselStatic BuildStatic(AisVessel v, StaticKey key) => new()
    {
        Name = v.Name,
        Mmsi = v.Mmsi,
        Buddy = key.Buddy,
        Radar = key.Radar,
        Beacon = AisSart.CategoryFromAny(v.Mmsi, v.Context),
        GlyphCategory = key.Radar ? ShipCategory.None : AisPalette.ShipTypeCategory(v.ShipType),
        ShipColor = AisPalette.ShipTypeColor(v.ShipType),
        DisplayName = AisVesselPresentation.DisplayName(v.Name, v.Mmsi, key.Buddy),
        Title = AisVesselPresentation.Title(v.Name, v.Callsign, v.Mmsi, key.Buddy),
        Subtitle = AisVesselPresentation.Subtitle(v.Mmsi, v.Callsign, v.ShipType,
            v.LengthOverallMeters, v.BeamMeters, key.Length),
    };

    /// <summary>Every rendered field of one vessel at a position that is
    /// finite. Static and trail fields are left unset.</summary>
    public static AisVesselPayload Build(
        AisVessel v, double vLat, double vLon, in TargetThreat threat, in Tick tick)
    {
        bool radar = AisVesselPresentation.IsRadar(v);
        bool beacon = v.IsDistressBeacon;
        bool alarm = threat.Band == Cpa.Threat.Alarm;
        double ageSec = (tick.NowUtc - v.LastAisSeen).TotalSeconds;
        // Whether DisplayName has one, without building it.
        bool hasName = !string.IsNullOrEmpty(v.Name) || !string.IsNullOrEmpty(v.Mmsi);

        var vec = Finite(GeoMath.VectorEnd(vLat, vLon, v.CourseOverGround, v.SpeedOverGround, tick.CogVectorMinutes));

        double? tcpaMin = threat.Passage?.TcpaMin;
        var (cpa, ownCpa) = PointsAtCpa(v, in threat, in tick);
        // The passage while the closest approach is still ahead.
        Cpa.Passage? closing = threat.Passage is { TcpaMin: > 0 } ahead ? ahead : null;

        Figure? range = null;
        double? bearingRad = null;
        if (tick.OwnFix is var (oLat, oLon))
        {
            range = Figure.Of(GeoMath.HaversineMeters(oLat, oLon, vLat, vLon), Unit.Meters, tick.Units.Distance, 2);
            bearingRad = GeoMath.BearingDeg(oLat, oLon, vLat, vLon) * GeoMath.DegToRad;
        }

        return new AisVesselPayload
        {
            Context = v.Context,
            Lat = vLat,
            Lon = vLon,
            RotationRad = AisVesselPresentation.RotationRad(beacon, v.CourseOverGround, v.Heading),
            MarkerTone = AisVesselPresentation.MarkerTone(radar, v.IsBuddy, alarm),
            VectorTone = AisVesselPresentation.VectorTone(radar, v.IsBuddy),
            Pulse = alarm && !beacon,
            // SART beacons and buddies keep full opacity: life-safety
            // transmitters drop out briefly and still matter, and the
            // "where's my friend" workflow tolerates lateness.
            Opacity = beacon || v.IsBuddy ? 1 : StalenessOpacity.Compute(ageSec, tick.InactiveSeconds),
            Label = AisVesselPresentation.Label(
                hasName, ageSec, tick.InactiveSeconds, beacon, v.IsBuddy),
            VectorEndLat = vec?.Lat,
            VectorEndLon = vec?.Lon,
            CpaThreat = threat.Band,
            CpaOverlay = AisVesselPresentation.CpaOverlay(threat.Band, tcpaMin, cpa is not null),
            Cpa = Figure.Of(closing?.CpaNm, Unit.NauticalMiles, tick.Units.Distance, 2),
            TcpaMin = AisVesselPresentation.Round(closing?.TcpaMin, 0),
            CpaPointLat = cpa?.Lat,
            CpaPointLon = cpa?.Lon,
            OwnCpaPointLat = ownCpa?.Lat,
            OwnCpaPointLon = ownCpa?.Lon,
            ColregsLabel = threat.Colregs is { } cl ? Colregs.ShortLabel(cl.Category) : null,
            ColregsRole = threat.Colregs is { } cr ? Colregs.RoleLabel(cr.Role) : null,
            ColregsGiveWay = threat.Colregs is { Role: Colregs.Role.GiveWay },
            Snoozable = threat.Snoozable,
            SnoozedUntil = threat.SnoozedUntil is { } until ? WholeSeconds(until) : null,
            Sog = Figure.Of(v.SpeedOverGround, Unit.MetersPerSecond, tick.Units.Speed, 1),
            // AIS courses and the bearing are true; printed in the helm's
            // course reference with its T / M (Directions).
            CogText = tick.Shown.Text(v.CourseOverGround),
            HeadingText = tick.Shown.Text(v.Heading),
            Range = range,
            BearingText = bearingRad is null ? null : tick.Shown.Text(bearingRad),
            // No AIS evidence of a known age is DateTime.MinValue: no row to show.
            LastAisSeen = v.LastAisSeen == DateTime.MinValue ? null : WholeSeconds(v.LastAisSeen),
        };
    }

    /// <summary>Where the target and own ship are at the closest approach; the
    /// overlay draws the line between them. None for a target in no band, or
    /// that can't be projected; own ship's alone is never given. A boat the CPA
    /// math counts as stopped (below <see cref="Cpa.StationaryMs"/>, or own ship
    /// at anchor) stays where it is.</summary>
    private static ((double Lat, double Lon)? Target, (double Lat, double Lon)? Own) PointsAtCpa(
        AisVessel v, in TargetThreat threat, in Tick tick)
    {
        if (threat.Band == Cpa.Threat.None || threat.Passage is not { TcpaMin: > 0 and var minutes })
            return default;

        // A passage is only computed from a position, a speed and a course,
        // all finite, so the points are too.
        var from = threat.From!.Value;
        double sog = v.SpeedOverGround!.Value, cog = CpaThreatEvaluator.CourseOf(v)!.Value;
        double seconds = minutes * 60.0;
        double targetSog = sog < Cpa.StationaryMs ? 0 : sog;
        var target = GeoMath.DestPoint(from.Latitude, from.Longitude, cog, targetSog * seconds);
        if (tick.CpaFrom is not var (ownLat, ownLon, ownCog)) return (target, null);
        double ownSog = tick.CpaOwn is { } own && own.Snap.SogMs >= Cpa.StationaryMs ? own.Snap.SogMs : 0;
        return (target, GeoMath.DestPoint(ownLat, ownLon, ownCog, ownSog * seconds));
    }

    /// <summary>A UTC instant without its fraction of a second.</summary>
    private static DateTime WholeSeconds(DateTime utc) =>
        new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    /// <summary>The point, or none when a coordinate is not finite: a finite
    /// but absurd Signal K speed can project to one.</summary>
    private static (double Lat, double Lon)? Finite((double Lat, double Lon)? point) =>
        point is { } p && double.IsFinite(p.Lat) && double.IsFinite(p.Lon) ? p : null;
}
