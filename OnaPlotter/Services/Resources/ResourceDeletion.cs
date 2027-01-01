using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Resources;

/// <summary>Deletes a resource for the helm: asks, deletes and tells, on every
/// page in the same words.</summary>
internal static class ResourceDeletion
{
    /// <summary>What is asked before a resource is deleted.</summary>
    public static string Question(ResourceKind kind, string label) => $"Delete {kind.Names().Word} '{label}'?";

    /// <summary>Says that the resource the helm meant is not there.</summary>
    public static void NotFound(this IToastService toasts, ResourceKind kind) => toasts.Warning($"{kind} not found");

    /// <summary>Asks, and deletes what the helm agreed to, as it is by then: the
    /// resource is read again once the question is answered, and asked about
    /// again if the question for it is another by then. True when it is
    /// gone.</summary>
    /// <param name="toasts">Tells the helm.</param>
    /// <param name="confirmations">Asks the helm.</param>
    /// <param name="kind">What it is.</param>
    /// <param name="read">The resource as the store has it; null when it is
    /// gone.</param>
    /// <param name="labelOf">Its name, or its id.</param>
    /// <param name="delete">The delete.</param>
    /// <param name="refuses">Whether it must not be deleted; tells the helm why
    /// not. Looked at before the question and after it.</param>
    /// <param name="questionOf">A question of its own for a resource that needs
    /// one; null for <see cref="Question"/>.</param>
    public static async Task<bool> ConfirmDeleteAsync<T>(this IToastService toasts, IConfirmationService confirmations,
        ResourceKind kind, Func<T?> read, Func<T, string> labelOf, Func<Task<ApiResult>> delete,
        Func<T, string, bool>? refuses = null, Func<T, string, string?>? questionOf = null) where T : class
    {
        if (read() is not { } now)
        {
            toasts.NotFound(kind);
            return false;
        }
        string QuestionFor(T item) => questionOf?.Invoke(item, labelOf(item)) ?? Question(kind, labelOf(item));
        bool IsRefused(T item) => refuses?.Invoke(item, labelOf(item)) == true;
        string question;
        do
        {
            if (IsRefused(now)) return false;
            question = QuestionFor(now);
            if (!await confirmations.ConfirmAsync(question, "Delete")) return false;
            if (read() is not { } answered)
            {
                toasts.NotFound(kind);
                return false;
            }
            now = answered;
        }
        // A yes to one question is none to another.
        while (QuestionFor(now) != question);
        return !IsRefused(now) && await toasts.DeleteAsync(kind.Names().Word, labelOf(now), delete);
    }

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
