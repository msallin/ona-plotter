using System.Diagnostics.CodeAnalysis;
using Microsoft.JSInterop;

namespace OnaPlotter.Services.Js;

/// <summary>What the tabs of the app hold, so that one tab does not offer
/// what is open in another. <see cref="TabHolds"/> is the browser's.</summary>
public interface ITabHolds
{
    /// <summary>Has the other tabs told that this one holds
    /// <paramref name="ids"/>, in the place of what it held before. Best
    /// effort, and never throws.</summary>
    Task SetHeldAsync(string[] ids);

    /// <summary>The ids that other tabs hold; asking them takes half a second.
    /// Empty when they cannot be asked. A tab the browser has suspended does
    /// not answer.</summary>
    Task<string[]> HeldElsewhereAsync();
}

/// <summary><see cref="ITabHolds"/> through <c>js/tabHolds.js</c>.</summary>
/// <param name="js">Imports the module.</param>
/// <param name="logger">Where a failure is reported; the tabs then do not know
/// of each other.</param>
public sealed class TabHolds(IJSRuntime js, ILogger<TabHolds> logger) : ITabHolds
{
    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/tabHolds.js";

    /// <summary>What the ids are of: every tab has to use the same.</summary>
    public const string Name = "ona.routeEdits";

    /// <summary>How long the other tabs have to answer. A tab that is busy
    /// drawing answers late.</summary>
    public const int WaitMs = 500;

    private Task<IJSObjectReference>? _module;

    public Task SetHeldAsync(string[] ids) => CallAsync<object?>("setHeld", null, Name, ids);

    public Task<string[]> HeldElsewhereAsync() => CallAsync<string[]>("heldElsewhere", [], Name, WaitMs);

    private async Task<T> CallAsync<[DynamicallyAccessedMembers(JsAnswer.ResultMembers)] T>(
        string identifier, T whenFailed, params object?[] args)
    {
        try
        {
            // One that failed is tried again: the server may be back.
            if (_module is null or { IsFaulted: true } or { IsCanceled: true })
                _module = js.ImportModuleAsync(ModulePath);
            return await (await _module).InvokeAsync<T>(identifier, args);
        }
        catch (JSDisconnectedException) { return whenFailed; }
        catch (Exception ex)
        {
            logger.LogHandledError("[tabs] the other tabs could not be asked or told what is open", ex);
            return whenFailed;
        }
    }
}
