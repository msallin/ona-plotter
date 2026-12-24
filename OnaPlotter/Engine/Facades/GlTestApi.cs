using OnaPlotter.Engine.Interop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// <see cref="IMapTestApi"/> on the engine: drops and restores the WebGL
/// context through <c>WEBGL_lose_context</c>, so the restore path runs as
/// it does when the browser takes the GPU away. Each call completes when
/// the engine has reported the event (<see cref="IMapEngineHealth"/>), or at once when the browser
/// has no such extension, or after <paramref name="eventTimeout"/>
/// (<see cref="DefaultEventTimeout"/>) on <paramref name="time"/> (the
/// system clock when null) if the browser never answers. Without a renderer
/// (<paramref name="bridge"/> null) there is nothing to lose: both do nothing.
/// </summary>
public sealed class GlTestApi(IGlBridge? bridge, IMapEngineHealth health, TimeSpan? eventTimeout = null, TimeProvider? time = null)
    : IMapTestApi
{
    /// <summary>Longest wait for the browser's context event.</summary>
    public static readonly TimeSpan DefaultEventTimeout = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _timeout = eventTimeout ?? DefaultEventTimeout;

    public Task LoseContextAsync() => Await(static b => b.LoseContext(), lost: true);

    public Task RestoreContextAsync() => Await(static b => b.RestoreContext(), lost: false);

    private async Task Await(Func<IGlBridge, bool> act, bool lost)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnEvent() => done.TrySetResult();
        if (lost) health.ContextLost += OnEvent;
        else health.ContextRestored += OnEvent;
        // A restore that cannot rebuild ends in Failed, not Restored.
        health.Failed += OnEvent;
        try
        {
            if (bridge is null || !act(bridge)) return;
            using var timeout = new CancellationTokenSource(_timeout, time ?? TimeProvider.System);
            using var _ = timeout.Token.Register(() => done.TrySetResult());
            await done.Task;
        }
        finally
        {
            if (lost) health.ContextLost -= OnEvent;
            else health.ContextRestored -= OnEvent;
            health.Failed -= OnEvent;
        }
    }
}
