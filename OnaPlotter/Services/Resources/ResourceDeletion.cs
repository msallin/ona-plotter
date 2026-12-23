using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Resources;

/// <summary>Deletes a resource for the helm, on every page in the same
/// words.</summary>
internal static class ResourceDeletion
{
    /// <summary>Runs <paramref name="delete"/> and tells the helm what became of
    /// it. True when the resource is gone.</summary>
    /// <param name="toasts">Tells the helm.</param>
    /// <param name="kind">"waypoint", "note", "route" or "region".</param>
    /// <param name="label">Its name, or its id.</param>
    /// <param name="delete">The delete.</param>
    public static async Task<bool> DeleteAsync(this IToastService toasts, string kind, string label, Func<Task<ApiResult>> delete)
    {
        ApiResult r;
        try { r = await delete(); }
        catch (Exception ex)
        {
            toasts.LogException(ex, $"Delete {kind} '{label}'");
            return false;
        }
        if (r.Success) toasts.Info($"{char.ToUpperInvariant(kind[0])}{kind[1..]} '{label}' deleted");
        else if (r.IsOutcomeUnknown) toasts.Error($"No answer to the delete of {kind} '{label}'. It may have been deleted");
        else toasts.Error($"Delete {kind} '{label}' failed: {r.Error ?? "server rejected"}");
        return r.Success;
    }
}
