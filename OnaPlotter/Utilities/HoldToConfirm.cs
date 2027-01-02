namespace OnaPlotter.Utilities;

/// <summary>
/// The press-and-hold that guards a dangerous tap: dismissing a danger alarm,
/// engaging the autopilot.
/// </summary>
public static class HoldToConfirm
{
    /// <summary>Long enough that a brush against the screen does nothing,
    /// short enough that a meant press feels quick.</summary>
    public const int Ms = 600;

    /// <summary>For the <c>style</c> of an element that is held: controls.css
    /// fills its bar in this time.</summary>
    public static string Style { get; } = $"--hold-ms: {Ms}ms";
}
