using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map;

/// <summary>What the anchor panel shows of the boat and its anchor. By value, so
/// the page can tell whether data changed any of it.</summary>
/// <param name="AutoRadius">The radius Auto stands for, in metres; null without
/// anything to work it out from.</param>
/// <param name="AutoBreakdown">How that adds up.</param>
/// <param name="Eyebrow">The line under the panel's title.</param>
/// <param name="IsAnchorDrawn">The anchor is on the chart, to be dragged.</param>
public readonly record struct AnchorPanelReadout(int? AutoRadius, string? AutoBreakdown, string? Eyebrow, bool IsAnchorDrawn)
{
    /// <param name="step">What the panel is for.</param>
    /// <param name="parts">What Auto adds up now, but for the margin.</param>
    /// <param name="marginMeters">Auto's margin.</param>
    /// <param name="depthMeters">The depth now.</param>
    /// <param name="units">The helm's units.</param>
    /// <param name="isAnchorDrawn">The anchor is on the chart.</param>
    public static AnchorPanelReadout Of(AnchorPanelStep step, AnchorRadiusHeuristic.AutoParts? parts, double marginMeters,
        double? depthMeters, UnitSystem units, bool isAnchorDrawn)
    {
        int? radius = null;
        string? breakdown = null;
        if (parts is { } p)
        {
            radius = AnchorRadiusHeuristic.AutoRadiusMeters(p, marginMeters);
            breakdown = AnchorRadiusHeuristic.DescribeAuto(p, marginMeters, units);
        }
        // For the radius the same sum as the chip's, and until there is one the
        // rule of thumb for the depth.
        string? eyebrow = step == AnchorPanelStep.Drop
            ? "Drop anchor, let out chain, then set radius."
            : breakdown ?? AnchorRadiusHeuristic.DescribeDepth(depthMeters, units);
        return new(radius, breakdown, eyebrow, isAnchorDrawn);
    }
}
