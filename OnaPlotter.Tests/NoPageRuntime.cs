using System.Diagnostics.CodeAnalysis;
using Microsoft.JSInterop;

namespace OnaPlotter.Tests;

/// <summary>A page whose functions do nothing and answer nothing.</summary>
internal sealed class NoPageRuntime : IJSRuntime
{
    private const DynamicallyAccessedMemberTypes JsonMembers = DynamicallyAccessedMemberTypes.PublicConstructors
        | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties;

    public ValueTask<T> InvokeAsync<[DynamicallyAccessedMembers(JsonMembers)] T>(string identifier, object?[]? args) =>
        ValueTask.FromResult<T>(default!);

    public ValueTask<T> InvokeAsync<[DynamicallyAccessedMembers(JsonMembers)] T>(
        string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult<T>(default!);
}
