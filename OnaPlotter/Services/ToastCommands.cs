using OnaPlotter.Services.Api;

namespace OnaPlotter.Services;

/// <summary>Runs server commands for the helm and tells how they went. For
/// a command whose failure needs no more than the server's reason; one that
/// also has to say what state things are in now tells that itself.</summary>
public static class ToastCommands
{
    /// <summary>Runs a server command; one that is refused, gets no answer,
    /// is cancelled or throws becomes one error toast. Returns whether it
    /// succeeded.</summary>
    /// <param name="toasts">Tells the helm.</param>
    /// <param name="what">The command as the helm knows it; the error toast
    /// starts with it.</param>
    /// <param name="send">The request.</param>
    /// <param name="success">What to tell when it succeeded; null for
    /// nothing.</param>
    public static async Task<bool> CommandAsync(this IToastService toasts, string what,
        Func<Task<ApiResult>> send, string? success = null)
    {
        ApiResult r;
        try { r = await send(); }
        catch (Exception ex)
        {
            toasts.LogException(ex, what);
            return false;
        }
        if (!r.Success)
        {
            toasts.Error($"{what} failed: {r.Error ?? "server rejected"}");
            return false;
        }
        if (success is not null) toasts.Success(success);
        return true;
    }

    /// <summary>The same for a write of one resource.</summary>
    public static Task<bool> CommandAsync<T>(this IToastService toasts, string what,
        Func<Task<ResourceWriteResult<T>>> send, string? success = null) where T : class =>
        toasts.CommandAsync(what, async () =>
        {
            var r = await send();
            return new ApiResult(r.Success, r.Error);
        }, success);
}
