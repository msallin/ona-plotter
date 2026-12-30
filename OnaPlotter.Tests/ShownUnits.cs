using System.Text.RegularExpressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Renders components in the units of the helm.</summary>
internal static partial class ShownUnits
{
    /// <summary>Gives every component of the context the units the way
    /// AddOnaServices does; the result changes them.</summary>
    public static FakeUnitPreferences ShowIn(this BunitContext ctx, UnitSystem units)
    {
        var preferences = new FakeUnitPreferences(units);
        ctx.Services.AddCascadingValue(_ => CascadingUnits.Of(preferences));
        return preferences;
    }

    /// <summary>The figures of a markup or a text that are in one of Ona's own
    /// units; a time ("1h05m") is none.
    /// <code>"5.2&lt;span&gt;kn&lt;/span&gt;, 3.0m, alarm &lt;9.8ft" -> "2kn", "0m"</code></summary>
    public static string[] InOnasOwnUnits(string markup) =>
        [.. OwnUnit().Matches(Tag().Replace(markup, "")).Select(m => m.Value)];

    [GeneratedRegex(@"(?<!h\d)\d\s*(?:kn|knots|nm|km|m|m/min|hPa)(?![\w/²])")]
    private static partial Regex OwnUnit();

    [GeneratedRegex("</?[a-zA-Z][^>]*>")]
    private static partial Regex Tag();
}
