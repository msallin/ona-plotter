using OnaPlotter.Engine.Radar;

namespace OnaPlotter.Tests.Engine.Radar;

internal static class RadarPolarImageTestExtensions
{
    /// <summary>One row of <see cref="RadarPolarImage.Cells"/>.</summary>
    public static ReadOnlySpan<byte> Row(this RadarPolarImage image, int spoke) =>
        image.Cells.Slice(spoke * image.CellsPerSpoke, image.CellsPerSpoke);
}
