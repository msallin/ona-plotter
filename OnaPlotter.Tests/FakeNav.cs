using Microsoft.AspNetCore.Components;

namespace OnaPlotter.Tests;

/// <summary>The address of a page: the app's base address, and where below it
/// the page is.</summary>
internal sealed class FakeNav : NavigationManager
{
    public FakeNav(string baseUri, string? uri = null) => Initialize(baseUri, uri ?? baseUri);
}
