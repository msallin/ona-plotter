using System.Text;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// The text of a trip for a chat, in the units of the helm, with the figures of
/// the trip panel. A line without a figure is left out, and so is a part of
/// one.
/// </summary>
public static class TripSummary
{
    public static string Build(string name, TrackSegment s, CoordinateFormat positions, UnitSystem units)
    {
        Unit speed = units.Speed, depth = units.Depth, distance = units.Distance;
        var sb = new StringBuilder();
        sb.AppendLine(name);
        sb.AppendLine();
        sb.Append("From: ").AppendLine(CoordinateText.Position(s.StartLat, s.StartLon, positions));
        sb.Append("To: ").AppendLine(CoordinateText.Position(s.EndLat, s.EndLon, positions));
        sb.Append("Distance: ").Append(distance.Text(s.DistanceMetres)).Append(' ').AppendLine(distance.Symbol);
        sb.Append("Duration: ").AppendLine(Format.TimeToGo(s.Duration.TotalSeconds));

        var sogParts = new List<string>(3);
        if (s.SogAvgMs is not null) sogParts.Add($"avg {speed.Text(s.SogAvgMs)} {speed.Symbol}");
        if (s.SogMinMs is not null) sogParts.Add($"min {speed.Text(s.SogMinMs)} {speed.Symbol}");
        if (s.SogMaxMs is not null) sogParts.Add($"max {speed.Text(s.SogMaxMs)} {speed.Symbol}");
        if (sogParts.Count > 0)
        {
            sb.Append("SOG: ").AppendLine(string.Join(", ", sogParts));
        }

        // Of the depths only the least: how close it was to grounding.
        if (s.DepthMinM is not null)
        {
            sb.Append("Min depth: ").Append(depth.Text(s.DepthMinM)).Append(' ').AppendLine(depth.Symbol);
        }

        // The direction stands after the true wind, which it belongs to.
        var twsParts = new List<string>(2);
        if (s.WindSpeedAvgMs is not null) twsParts.Add($"avg {speed.Text(s.WindSpeedAvgMs)} {speed.Symbol}");
        if (s.WindSpeedTrueMaxMs is not null) twsParts.Add($"max {speed.Text(s.WindSpeedTrueMaxMs)} {speed.Symbol}");
        if (twsParts.Count > 0)
        {
            sb.Append("TWS: ").AppendLine(string.Join(", ", twsParts));
        }
        if (s.WindDirectionTrueAvgRad is not null)
        {
            sb.Append("Avg TWD: ").AppendLine(Directions.Text(Directions.AsTrue(s.WindDirectionTrueAvgRad)));
        }
        var awsParts = new List<string>(2);
        if (s.WindSpeedApparentAvgMs is not null) awsParts.Add($"avg {speed.Text(s.WindSpeedApparentAvgMs)} {speed.Symbol}");
        if (s.WindSpeedApparentMaxMs is not null) awsParts.Add($"max {speed.Text(s.WindSpeedApparentMaxMs)} {speed.Symbol}");
        if (awsParts.Count > 0)
        {
            sb.Append("AWS: ").AppendLine(string.Join(", ", awsParts));
        }

        // Some chat apps show an empty line at the end.
        return sb.ToString().TrimEnd();
    }
}
