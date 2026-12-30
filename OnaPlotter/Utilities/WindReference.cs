namespace OnaPlotter.Utilities;

/// <summary>Which wind the Wind page reads.</summary>
public enum WindReference
{
    /// <summary>The wind felt on board, by its angle off the bow.</summary>
    Apparent,

    /// <summary>The wind over the ground, by the direction it comes from.</summary>
    True,
}

/// <summary>The references as a setting.</summary>
/// <remarks>A new one needs a value above and a line in each switch
/// here.</remarks>
public static class WindReferences
{
    /// <summary>The stored text: "apparent", "true".</summary>
    public static string ToSetting(WindReference reference) => reference switch
    {
        WindReference.Apparent => "apparent",
        WindReference.True => "true",
        _ => throw new ArgumentOutOfRangeException(nameof(reference), reference, null),
    };

    /// <summary>The reference of a stored text; apparent for any other.</summary>
    public static WindReference Parse(string? setting) => setting == "true" ? WindReference.True : WindReference.Apparent;
}
