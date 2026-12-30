using System.Globalization;

namespace OnaPlotter.Utilities;

/// <summary>A polar as a radial diagram about (0, 0): true wind angle 0 at the
/// top, starboard to the right and mirrored to port, one curve for each of a
/// few wind speeds.</summary>
public sealed class PolarPlot
{
    /// <summary>The radius of the outermost ring, in SVG units.</summary>
    public const double Radius = 150;

    /// <summary>A cool-to-warm ramp, lightest wind first: one colour for each
    /// curve the plot can tell apart.</summary>
    private static readonly string[] Colors = ["#4a7ca1", "#5a9aa8", "#7ea888", "#c08e4f", "#b05b45"];

    /// <summary>One wind speed's curve; the two sides as SVG polyline points.</summary>
    public readonly record struct Curve(double TwsKn, string Color, string Starboard, string Port);

    private PolarPlot(double maxKn, Curve[] curves)
    {
        MaxKn = maxKn;
        Curves = curves;
    }

    /// <summary>Boat speed on the outermost ring: an even number of knots.</summary>
    public double MaxKn { get; }

    public IReadOnlyList<Curve> Curves { get; }

    public double RadiusOf(double speedKn) => speedKn / MaxKn * Radius;

    public (double X, double Y) Point(double twaDeg, double speedKn) =>
        Dial.Point(0, 0, twaDeg, RadiusOf(speedKn));

    /// <summary>Null without a polar. <paramref name="curveAt"/> gives the boat
    /// speeds in a wind speed.</summary>
    public static PolarPlot? From(double[] twsKn, Func<double, (double Twa, double Speed)[]> curveAt)
    {
        if (twsKn.Length == 0) return null;

        // The rings hold every wind speed, also one without a curve of its own.
        var all = new (double Twa, double Speed)[twsKn.Length][];
        double fastest = 0;
        for (int i = 0; i < twsKn.Length; i++)
        {
            all[i] = curveAt(twsKn[i]);
            foreach (var (_, speed) in all[i]) fastest = Math.Max(fastest, speed);
        }

        var curves = new Curve[Math.Min(twsKn.Length, Colors.Length)];
        var plot = new PolarPlot(Math.Max(2, Math.Ceiling(fastest / 2) * 2), curves);
        for (int i = 0; i < curves.Length; i++)
        {
            // Evenly spread, the lightest and the strongest wind always among them.
            int at = curves.Length == 1 ? 0 : (int)Math.Round(i * (twsKn.Length - 1) / (double)(curves.Length - 1));
            curves[i] = new Curve(twsKn[at], Colors[i], plot.Polyline(all[at], side: 1), plot.Polyline(all[at], side: -1));
        }
        return plot;
    }

    private string Polyline((double Twa, double Speed)[] curve, int side) =>
        string.Join(' ', curve.Select(p =>
        {
            var (x, y) = Point(side * p.Twa, p.Speed);
            return string.Create(CultureInfo.InvariantCulture, $"{x:F1},{y:F1}");
        }));
}
