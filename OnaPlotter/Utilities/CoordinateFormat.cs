namespace OnaPlotter.Utilities;

/// <summary>How a position is written.</summary>
public enum CoordinateFormat
{
    /// <summary>Degrees and decimal minutes, the notation of the paper chart
    /// and the VHF, and the default: <c>47°38.250'N</c>.</summary>
    Ddm,

    /// <summary>Decimal degrees: <c>47.63750°N</c>.</summary>
    Dd,

    /// <summary>Degrees, minutes and seconds: <c>47°38'15.0"N</c>.</summary>
    Dms,
}

/// <summary>The formats as a setting and on a button.</summary>
/// <remarks>A new format needs a value above, a line in each switch here, and
/// its units and digits in <see cref="CoordinateText"/>.</remarks>
public static class CoordinateFormats
{
    public const CoordinateFormat Default = CoordinateFormat.Ddm;

    public static readonly IReadOnlyList<CoordinateFormat> All =
        [CoordinateFormat.Dd, CoordinateFormat.Ddm, CoordinateFormat.Dms];

    /// <summary>The short name on a button: "DD", "DDM", "DMS".</summary>
    public static string Label(this CoordinateFormat format) => format switch
    {
        CoordinateFormat.Dd => "DD",
        CoordinateFormat.Ddm => "DDM",
        CoordinateFormat.Dms => "DMS",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>The format after this one, the first after the last.</summary>
    public static CoordinateFormat Next(this CoordinateFormat format) => format switch
    {
        CoordinateFormat.Dd => CoordinateFormat.Ddm,
        CoordinateFormat.Ddm => CoordinateFormat.Dms,
        CoordinateFormat.Dms => CoordinateFormat.Dd,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>The stored text: "dd", "ddm", "dms".</summary>
    public static string ToSetting(CoordinateFormat format) => format switch
    {
        CoordinateFormat.Dd => "dd",
        CoordinateFormat.Ddm => "ddm",
        CoordinateFormat.Dms => "dms",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    /// <summary>The format of a stored text; the default for any other.</summary>
    public static CoordinateFormat Parse(string? setting) => setting switch
    {
        "dd" => CoordinateFormat.Dd,
        "dms" => CoordinateFormat.Dms,
        _ => Default,
    };
}
