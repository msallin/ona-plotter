namespace OnaPlotter.Utilities;

/// <summary>Whose units this device shows: the server's, or a set of its
/// own.</summary>
public enum UnitChoice
{
    /// <summary>The Signal K server's preference, and the default.</summary>
    Server,
    NauticalMetric,
    NauticalImperialUs,
    NauticalImperialUk,
    Metric,
    ImperialUs,
    ImperialUk,
}

/// <summary>The choices as a setting and in the list on the Settings page.
/// The sets are the server's own presets, by the same names.</summary>
/// <remarks>A new choice needs a value above and a line in the table.</remarks>
public static class UnitChoices
{
    private static readonly (UnitChoice Choice, string Setting, string Label, UnitSystem? Units)[] Table =
    [
        (UnitChoice.Server, "server", "As the server", null),
        (UnitChoice.NauticalMetric, "nautical-metric", "Nautical, metric", UnitSystem.NauticalMetric),
        (UnitChoice.NauticalImperialUs, "nautical-imperial-us", "Nautical, feet (US)", UnitSystem.NauticalImperialUs),
        (UnitChoice.NauticalImperialUk, "nautical-imperial-uk", "Nautical, feet (UK)", UnitSystem.NauticalImperialUk),
        (UnitChoice.Metric, "metric", "Metric", UnitSystem.Metric),
        (UnitChoice.ImperialUs, "imperial-us", "Imperial (US)", UnitSystem.ImperialUs),
        (UnitChoice.ImperialUk, "imperial-uk", "Imperial (UK)", UnitSystem.ImperialUk),
    ];

    /// <summary>Every choice with its label, in the order of the list.</summary>
    public static readonly IReadOnlyList<(UnitChoice Choice, string Label)> All =
        [.. Table.Select(row => (row.Choice, row.Label))];

    /// <summary>The units of a set of its own; null for the server's.</summary>
    public static UnitSystem? Units(this UnitChoice choice) => Row(choice).Units;

    /// <summary>The stored text: "server", "nautical-metric".</summary>
    public static string ToSetting(UnitChoice choice) => Row(choice).Setting;

    /// <summary>The choice of a stored text; the server's for any other.</summary>
    public static UnitChoice Parse(string? setting)
    {
        foreach (var row in Table)
        {
            if (row.Setting == setting) return row.Choice;
        }
        return UnitChoice.Server;
    }

    private static (UnitChoice Choice, string Setting, string Label, UnitSystem? Units) Row(UnitChoice choice)
    {
        foreach (var row in Table)
        {
            if (row.Choice == choice) return row;
        }
        throw new ArgumentOutOfRangeException(nameof(choice), choice, null);
    }
}
