namespace OnaPlotter.Services.Resources;

/// <summary>A resource that the server changed to data Ona cannot use
/// (<see cref="ResourceStore.Unusable"/>), named as it was before.</summary>
/// <param name="Kind">"route", "waypoint" or "note".</param>
/// <param name="IsShown">Whether its earlier version is still in the store,
/// and so on the chart.</param>
public readonly record struct UnusableResource(string Kind, string Id, string Name, bool IsShown);
