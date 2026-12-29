using OnaPlotter.Components.Map;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>What the anchor panel shows, per step and with or without an Auto
/// radius.</summary>
public class AnchorPanelReadoutTests
{
    private static readonly AnchorRadiusHeuristic.AutoParts Swing = new(38, 4, AnchorRadiusHeuristic.SwingSource.Peak);

    private const string Sum = "swing 38 m + tide drop 4 m + 5 m margin";

    [Test]
    [Arguments(AnchorPanelStep.FirstArm, Sum)]
    [Arguments(AnchorPanelStep.Adjust, Sum)]
    [Arguments(AnchorPanelStep.Drop, "Drop Anchor, let out chain, then set radius.")]
    public async Task With_An_Auto_Radius(AnchorPanelStep step, string eyebrow) =>
        await Assert.That(AnchorPanelReadout.Of(step, Swing, 5, 6, UnitSystem.NauticalMetric, isAnchorDrawn: true))
            .IsEqualTo(new AnchorPanelReadout(50, Sum, eyebrow, true));

    [Test]
    [Arguments(6.0, "5x 6.0 m depth")]
    [Arguments(null, null)]
    public async Task Without_One_The_Depth_Gives_A_Hint(double? depth, string? eyebrow) =>
        await Assert.That(AnchorPanelReadout.Of(AnchorPanelStep.FirstArm, null, 5, depth, UnitSystem.NauticalMetric, isAnchorDrawn: false))
            .IsEqualTo(new AnchorPanelReadout(null, null, eyebrow, false));
}
