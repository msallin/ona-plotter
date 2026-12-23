using System.Globalization;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Editing;

/// <summary>What the edit tools' labels say, as the Leaflet chart's
/// <c>routeEditLayer.js</c>, <c>dragGhost.js</c> and <c>format.js</c> write
/// it.</summary>
internal static class EditTexts
{
    /// <summary>A leg of a route: "850 m", "1.23 nm".</summary>
    public static string Distance(ShownDistance d) => d.InNm
        ? string.Create(CultureInfo.InvariantCulture, $"{d.Figure / 100.0:F2} nm")
        : string.Create(CultureInfo.InvariantCulture, $"{d.Figure} m");

    /// <summary>How far a vertex was dragged: "Δ 850 m".</summary>
    public static string Delta(ShownDistance d) => "Δ " + Distance(d);

    /// <summary>The number in a handle, from 1.</summary>
    public static string Number(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>A leg of the ruler: "83°M / 0.27 nm / 500 m" over
    /// "total 0.27 nm / 500 m"; dashes for what is not known.</summary>
    public static string Leg(ShownLeg l) =>
        $"{l.Bearing} / {Measured(l.Length) ?? "-- nm / -- m"}\ntotal {Measured(l.Total) ?? "--"}";

    private static string? Measured(ShownLength? length) => length is { } l
        ? string.Create(CultureInfo.InvariantCulture, $"{l.NmHundredths / 100.0:F2} nm / {l.Meters} m")
        : null;
}

/// <summary>A distance as <see cref="EditTexts.Distance"/> shows it: whole
/// metres below a kilometre, hundredths of a nautical mile from there on. Two
/// distances that read the same are equal, so that their label is written
/// once.</summary>
internal readonly record struct ShownDistance(bool InNm, long Figure)
{
    public static ShownDistance Of(double meters) => meters < 1000
        ? new(false, Round(meters))
        : new(true, Round(meters / Format.MetersPerNm * 100));

    public static long Round(double value) => (long)Math.Round(value, MidpointRounding.AwayFromZero);
}

/// <summary>A length as the ruler shows it, in both units.</summary>
internal readonly record struct ShownLength(long NmHundredths, long Meters)
{
    /// <summary>Null for one that is not known (NaN).</summary>
    public static ShownLength? Of(double meters) => double.IsNaN(meters)
        ? null
        : new(ShownDistance.Round(meters / Format.MetersPerNm * 100), ShownDistance.Round(meters));
}

/// <summary>A ruler leg as <see cref="EditTexts.Leg"/> shows it.</summary>
internal readonly record struct ShownLeg(string Bearing, ShownLength? Length, ShownLength? Total)
{
    public static ShownLeg Of(in MeasureLeg leg, ShownReference north) =>
        new(north.Text(leg.BearingDeg * GeoMath.DegToRad), ShownLength.Of(leg.Meters), ShownLength.Of(leg.TotalMeters));
}

/// <summary>The text of each numbered value of a list (a leg's length),
/// written again only when the value changed: a value as it is shown, so that
/// a change too small to read writes nothing.</summary>
internal sealed class TextCache<T>(Func<T, string> write) where T : struct, IEquatable<T>
{
    private readonly List<(T Value, string Text)> _texts = [];

    public string Of(int index, T value)
    {
        while (_texts.Count <= index) _texts.Add((default, ""));
        var (held, text) = _texts[index];
        if (text.Length > 0 && held.Equals(value)) return text;
        text = write(value);
        _texts[index] = (value, text);
        return text;
    }
}
