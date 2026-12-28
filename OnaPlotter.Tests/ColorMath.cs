using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests;

/// <summary>How colours compare to the eye.</summary>
internal static class ColorMath
{
    /// <summary>How bright a colour is, 0 to 1, as WCAG has it.</summary>
    public static double Luminance(Rgba c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

    /// <summary>The contrast ratio of WCAG, 1 for two colours as bright.</summary>
    public static double Contrast(Rgba a, Rgba b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>A linear-light value of an sRGB channel.</summary>
    public static double Linear(byte channel)
    {
        double s = channel / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }
}
