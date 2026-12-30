using System.Diagnostics.CodeAnalysis;
using Microsoft.JSInterop;

namespace OnaPlotter.Services.Js;

/// <summary>What the tabs of the app hold, so that one tab leaves alone what
/// is another's. Each topic is apart; all who use one take the same ids for the
/// same thing. <see cref="TabHolds"/> is the browser's.</summary>
public interface ITabHolds
{
    /// <summary>Has the other tabs told that this one holds
    /// <paramref name="ids"/> of <paramref name="topic"/>, in the place of what
    /// it held before. Best effort, and never throws.</summary>
    Task SetHeldAsync(string topic, string[] ids);

    /// <summary>The ids of <paramref name="topic"/> that other tabs hold;
    /// asking them takes half a second. Empty when they cannot be asked. A tab
    /// the browser has suspended does not answer.</summary>
    Task<string[]> HeldElsewhereAsync(string topic);
}

/// <summary><see cref="ITabHolds"/> through <c>js/tabHolds.js</c>.</summary>
/// <param name="js">Imports the module.</param>
/// <param name="logger">Where a failure is reported; the tabs then do not know
/// of each other.</param>
public sealed class TabHolds(IJSRuntime js, ILogger<TabHolds> logger) : ITabHolds
{
    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/tabHolds.js";

    /// <summary>How long the other tabs have to answer. A tab that is busy
    /// drawing answers late.</summary>
    public const int WaitMs = 500;

    private readonly JsModule _module = new(js, ModulePath);

    public Task SetHeldAsync(string topic, string[] ids) => CallAsync<object?>("setHeld", null, topic, ids);

    public Task<string[]> HeldElsewhereAsync(string topic) => CallAsync<string[]>("heldElsewhere", [], topic, WaitMs);

    private async Task<T> CallAsync<[DynamicallyAccessedMembers(JsAnswer.ResultMembers)] T>(
        string identifier, T whenFailed, params object?[] args)
    {
        try
        {
            var module = await _module.GetAsync();
            return await module.InvokeAsync<T>(identifier, args);
        }
        catch (JSDisconnectedException) { return whenFailed; }
        catch (Exception ex)
        {
            logger.LogHandledError("[tabs] the other tabs could not be asked or told what is open", ex);
            return whenFailed;
        }
    }
}
