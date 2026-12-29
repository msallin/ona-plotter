using System.Globalization;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests;

/// <summary>The two common kinds of red-green colour blindness.</summary>
internal enum Dichromacy
{
    Protanopia,
    Deuteranopia,
}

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

    /// <summary>A colour as CSS writes it with literals: <c>#rgb</c>,
    /// <c>#rrggbb</c>, <c>rgb()</c>, <c>rgba()</c> or <c>transparent</c>.</summary>
    public static Rgba Css(string value)
    {
        if (value == "transparent") return Rgba.Transparent;
        if (value.StartsWith('#'))
        {
            string hex = value.Length == 4 ? string.Concat(value.Skip(1).SelectMany(c => new[] { c, c })) : value[1..];
            int rgb = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new Rgba((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
        }
        var parts = value[(value.IndexOf('(') + 1)..^1].Split(',')
            .Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        return new Rgba((byte)parts[0], (byte)parts[1], (byte)parts[2], (byte)Math.Round(255 * (parts.Length > 3 ? parts[3] : 1)));
    }

    /// <summary>A linear-light value of an sRGB channel.</summary>
    public static double Linear(byte channel)
    {
        double s = channel / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    /// <summary>How different two colours look: their distance in OKLab,
    /// times 100.</summary>
    public static double Difference(Rgba a, Rgba b)
    {
        var (l1, a1, b1) = OkLab(a);
        var (l2, a2, b2) = OkLab(b);
        return 100 * Math.Sqrt((l1 - l2) * (l1 - l2) + (a1 - a2) * (a1 - a2) + (b1 - b2) * (b1 - b2));
    }

    /// <summary>A colour as a dichromat sees it (Machado et al. 2009, full
    /// severity).</summary>
    public static Rgba Seen(Rgba c, Dichromacy eyes)
    {
        double r = Linear(c.R), g = Linear(c.G), b = Linear(c.B);
        double[] m = eyes == Dichromacy.Protanopia
            ? [0.152286, 1.052583, -0.204868, 0.114503, 0.786281, 0.099216, -0.003882, -0.048116, 1.051998]
            : [0.367322, 0.860646, -0.227968, 0.280085, 0.672501, 0.047413, -0.011820, 0.042940, 0.968881];
        static byte Channel(double v)
        {
            v = Math.Clamp(v, 0, 1);
            return (byte)Math.Round(255 * (v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055));
        }
        return new Rgba(Channel(m[0] * r + m[1] * g + m[2] * b), Channel(m[3] * r + m[4] * g + m[5] * b),
            Channel(m[6] * r + m[7] * g + m[8] * b), c.A);
    }

    /// <summary><paramref name="top"/> drawn over <paramref name="ground"/>
    /// at its own alpha times <paramref name="opacity"/>.</summary>
    public static Rgba Over(Rgba top, double opacity, Rgba ground)
    {
        double a = top.A / 255.0 * opacity;
        byte Mix(byte t, byte g) => (byte)Math.Round(t * a + g * (1 - a));
        return new Rgba(Mix(top.R, ground.R), Mix(top.G, ground.G), Mix(top.B, ground.B), 255);
    }

    private static (double L, double A, double B) OkLab(Rgba c)
    {
        double r = Linear(c.R), g = Linear(c.G), b = Linear(c.B);
        double l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        double m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        double s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        return (0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
            1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
            0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s);
    }
}
