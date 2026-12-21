namespace OnaPlotter.Models;

/// <summary>
/// The north a direction is measured from. The chart, AIS and every
/// drawn direction are <see cref="True"/>; <see cref="Magnetic"/> exists
/// only for readouts in the helm's preferred reference.
/// </summary>
public enum NorthReference
{
    True,
    Magnetic,
}

/// <summary>
/// A direction as published, with the north it is measured from, so a
/// readout can print the reference of the number it actually shows
/// (the preferred one may be missing and the other one stand in).
/// </summary>
/// <param name="Rad">Radians clockwise from <paramref name="Reference"/> north.</param>
/// <param name="Reference">The north <paramref name="Rad"/> is measured from.</param>
public readonly record struct DirectionReading(double Rad, NorthReference Reference)
{
    /// <summary>The readout suffix: <c>"T"</c> or <c>"M"</c>.</summary>
    public string Suffix => Reference switch
    {
        NorthReference.True => "T",
        NorthReference.Magnetic => "M",
        _ => throw new ArgumentOutOfRangeException(nameof(Reference), Reference, null),
    };
}
