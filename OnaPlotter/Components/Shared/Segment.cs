namespace OnaPlotter.Components.Shared;

/// <summary>One choice of a <c>SegmentedControl</c>: its value, the id of its
/// radio, what it says and, on a pointer's hover, what it means.</summary>
public sealed record Segment<TValue>(TValue Value, string Id, string Label, string? Title = null, bool Disabled = false);
