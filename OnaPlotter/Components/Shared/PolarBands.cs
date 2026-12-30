using OnaPlotter.Services;

namespace OnaPlotter.Components.Shared;

/// <summary>The colour of a <see cref="PolarBand"/>, the same on every page.</summary>
public static class PolarBands
{
    public static string CssClass(PolarBand? band) => band is { } rated
        ? rated switch
        {
            PolarBand.Good => "depth-ok",
            PolarBand.Fair => "depth-warn",
            PolarBand.Poor => "depth-danger",
        }
        : "";
}
