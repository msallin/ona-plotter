using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;

namespace OnaPlotter.Tests.Components;

/// <summary>The segmented controls of a rendered page, as the helm sees them:
/// by what a segment says.</summary>
internal static class SegmentedControls
{
    /// <summary>Taps the segment that says <paramref name="label"/>.</summary>
    public static Task ChooseAsync<T>(this IRenderedComponent<T> cut, string label, string within = "")
        where T : IComponent
        => cut.InvokeAsync(() => cut.Find("#" + cut.Segment(label, within).GetAttribute("for")).ChangeAsync(new() { Value = true }));

    /// <summary>The segment that says <paramref name="label"/>.</summary>
    public static IElement Segment<T>(this IRenderedComponent<T> cut, string label, string within = "")
        where T : IComponent
        => cut.FindAll($"{within} .segmented label".Trim()).Single(l => l.TextContent.Trim() == label);

    /// <summary>What every segment says, and whether it is the chosen
    /// one.</summary>
    public static (string Label, bool Chosen)[] Segments<T>(this IRenderedComponent<T> cut, string within = "")
        where T : IComponent
        => [.. cut.FindAll($"{within} .segmented label".Trim())
            .Select(l => (l.TextContent.Trim(), cut.Find("#" + l.GetAttribute("for")).HasAttribute("checked")))];
}
