using OnaPlotter.Services.Api;

namespace OnaPlotter.Services;

/// <summary>Runs server commands for the helm and tells how they went, on
/// every page in the same words.</summary>
public static class ToastCommands
{
    /// <summary>Runs a server command; a refused, unreachable or timed-out
    /// request becomes one error toast. Returns whether it succeeded.</summary>
    /// <param name="toasts">Tells the helm.</param>
    /// <param name="what">The command as the helm knows it; the error toast
    /// starts with it.</param>
    /// <param name="send">The request.</param>
    /// <param name="success">What to tell when it succeeded; null for
    /// nothing.</param>
    public static async Task<bool> CommandAsync(this IToastService toasts, string what,
        Func<Task<ApiResult>> send, string? success = null)
    {
        var r = await send();
        if (!r.Success)
        {
            toasts.Error($"{what} failed: {r.Error ?? "server rejected"}");
            return false;
        }
        if (success is not null) toasts.Success(success);
        return true;
    }
}
