using System.Globalization;
using System.Text;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// The totals of a time window as text to share, in the helm's units: a
/// headline and a list, which WhatsApp, iMessage and Mail show as such. A line
/// whose figure is unknown is left out, so a boat without wind instruments
/// sends no empty wind lines.
/// </summary>
public static class StatsSummary
{
    public static string Build(StatsTotals t, UnitSystem units)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"*Voyage stats* {Local(t.From)} → {Local(t.To)}");
        sb.AppendLine();
        sb.AppendLine($"- Trips: {t.TripCount}");
        Line(sb, "Distance underway", t.TotalDistanceMetres, units.Distance);
        sb.AppendLine($"- Time underway: {Format.HoursOrDays(t.MovingDurationSeconds)}");
        sb.AppendLine($"- Time at anchor / berth: {Format.HoursOrDays(t.StationaryDurationSeconds)}");
        Line(sb, "Avg speed", t.AvgSogMs, units.Speed);
        Line(sb, "Peak speed", t.MaxSogMs, units.Speed);
        Line(sb, "Best 24 h", t.Best24hMetres, units.Distance);
        Line(sb, "Longest trip", t.MaxTripDistanceMetres, units.Distance);
        Line(sb, "Avg TWS", t.AvgTwsMs, units.Speed);
        Line(sb, "Max TWS", t.MaxTwsMs, units.Speed);
        Line(sb, "Avg AWS", t.AvgAwsMs, units.Speed);
        Line(sb, "Max AWS", t.MaxAwsMs, units.Speed);
        sb.AppendLine();
        sb.Append("Coverage: ").Append(t.CoveragePercent.ToString("F0", CultureInfo.InvariantCulture)).Append('%');
        return sb.ToString();
    }

    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);

    private static void Line(StringBuilder sb, string label, double? si, Unit unit)
    {
        if (si is not null) sb.AppendLine($"- {label}: {Format.WithUnit(si, unit)}");
    }
}
