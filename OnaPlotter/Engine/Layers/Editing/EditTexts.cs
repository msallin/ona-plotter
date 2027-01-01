using System.Globalization;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Editing;

/// <summary>What the edit tools' labels say.</summary>
internal static class EditTexts
{
    /// <summary>A leg of a route: "850 m", "1.23 nm".</summary>
    public static string Distance(ShownDistance d) => d.IsNear
        ? string.Create(CultureInfo.InvariantCulture, $"{d.Figure} {d.Unit.Symbol}")
        : string.Create(CultureInfo.InvariantCulture, $"{d.Figure / 100.0:F2} {d.Unit.Symbol}");

    /// <summary>How far a vertex was dragged: "Δ 850 m".</summary>
    public static string Delta(ShownDistance d) => "Δ " + Distance(d);

    /// <summary>The number in a handle, from 1.</summary>
    public static string Number(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>A leg of the ruler: "083°M / 0.27 nm / 500 m" over
    /// "total 0.27 nm / 500 m"; dashes for what is not known.</summary>
    public static string Leg(ShownLeg l) =>
        $"{l.Bearing} / {Measured(l.Length, l.Units) ?? $"-- {l.Units.Distance.Symbol} / -- {l.Units.Length.Symbol}"}\ntotal {Measured(l.Total, l.Units) ?? "--"}";

    private static string? Measured(ShownLength? length, UnitSystem units) => length is { } l
        ? string.Create(CultureInfo.InvariantCulture,
            $"{l.FarHundredths / 100.0:F2} {units.Distance.Symbol} / {l.Near} {units.Length.Symbol}")
        : null;
}

/// <summary>A distance as <see cref="EditTexts.Distance"/> shows it: whole
/// <see cref="UnitSystem.Length"/> units below a kilometre, hundredths of a
/// <see cref="UnitSystem.Distance"/> unit from there on
/// (<see cref="UnitSystem.IsNear"/>). Two distances that read the same are
/// equal, so that their label is written once.</summary>
internal readonly record struct ShownDistance(bool IsNear, long Figure, Unit Unit)
{
    public static ShownDistance Of(double meters, UnitSystem units) => UnitSystem.IsNear(meters)
        ? new(true, Round(units.Length.FromSi(meters)), units.Length)
        : new(false, Round(units.Distance.FromSi(meters) * 100), units.Distance);

    public static long Round(double value) => (long)Math.Round(value, MidpointRounding.AwayFromZero);
}

/// <summary>A length as the ruler shows it, as a distance and as a
/// length.</summary>
internal readonly record struct ShownLength(long FarHundredths, long Near)
{
    /// <summary>Null for one that is not known (NaN).</summary>
    public static ShownLength? Of(double meters, UnitSystem units) => double.IsNaN(meters)
        ? null
        : new(ShownDistance.Round(units.Distance.FromSi(meters) * 100), ShownDistance.Round(units.Length.FromSi(meters)));
}

/// <summary>A ruler leg as <see cref="EditTexts.Leg"/> shows it.</summary>
internal readonly record struct ShownLeg(string Bearing, ShownLength? Length, ShownLength? Total, UnitSystem Units)
{
    public static ShownLeg Of(in MeasureLeg leg, ShownReference north, UnitSystem units) =>
        new(north.Text(leg.BearingDeg * GeoMath.DegToRad), ShownLength.Of(leg.Meters, units),
            ShownLength.Of(leg.TotalMeters, units), units);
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
