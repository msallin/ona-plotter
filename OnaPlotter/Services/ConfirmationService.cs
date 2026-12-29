namespace OnaPlotter.Services;

/// <summary>
/// Default <see cref="IConfirmationService"/>: renders through the
/// Blazor modal host component <c>ConfirmationDialog.razor</c> instead
/// of the browser's native <c>window.confirm</c> / <c>window.prompt</c>.
///
/// Why: the native dialogs ignore theme (jarring white box on a
/// red-shifted night-mode helm), can't reason about keyboard focus
/// trap, and on iPad Safari actually block the whole page thread
/// during the prompt which stalls incoming SignalK deltas. They
/// are also suppressed entirely in some MDM / PWA-standalone
/// configurations. The modal is a plain <c>&lt;div role="dialog"&gt;</c>;
/// the pending question is just state on this singleton service.
///
/// Only one question at a time: the newest wins, and one left open is
/// answered as if cancelled.
/// </summary>
public sealed class ConfirmationService : IConfirmationService, IPendingQuestion
{
    public event Action? OnChanged;

    public Question? Pending { get; private set; }

    public bool IsPending => Pending is not null;

    public Task<bool> ConfirmAsync(string message, bool destructive = true,
        string? confirmLabel = null, string? cancelLabel = null)
    {
        var question = new YesNoQuestion(message, destructive,
            confirmLabel ?? (destructive ? "Confirm" : "OK"), cancelLabel ?? "Cancel");
        Ask(question);
        return question.Answered;
    }

    public Task<string?> PromptAsync(string message, string initialValue = "",
        string? confirmLabel = null, string? cancelLabel = null)
    {
        var question = new TextQuestion(message, initialValue, confirmLabel ?? "OK", cancelLabel ?? "Cancel");
        Ask(question);
        return question.Answered;
    }

    public Task<string?> ChooseAsync(string message, IReadOnlyList<string> options)
    {
        if (options.Count == 0)
        {
            // Nothing to pick: no empty dialog the helm has to dismiss.
            Resolve(false);
            return Task.FromResult<string?>(null);
        }
        var question = new ChoiceQuestion(message, options, "Cancel");
        Ask(question);
        return question.Answered;
    }

    public Task<IReadOnlySet<string>?> MultiChooseAsync(string message,
        IReadOnlyList<string> options,
        IReadOnlyCollection<string> defaults,
        string? confirmLabel = null)
    {
        if (options.Count == 0)
        {
            Resolve(false);
            return Task.FromResult<IReadOnlySet<string>?>(new HashSet<string>(StringComparer.Ordinal));
        }
        var question = new MultiChoiceQuestion(message, options, defaults, confirmLabel ?? "Export", "Cancel");
        Ask(question);
        return question.Answered;
    }

    public void Resolve(bool ok) => Close()?.Answer(ok);

    public void Pick(string option)
    {
        if (Pending is not ChoiceQuestion question) return;
        Close();
        question.Picked(option);
    }

    private void Ask(Question question)
    {
        var replaced = Pending;
        Pending = question;
        replaced?.Answer(false);
        OnChanged?.Invoke();
    }

    // The dialog hears of it before the asker goes on.
    private Question? Close()
    {
        var question = Pending;
        if (question is null) return null;
        Pending = null;
        OnChanged?.Invoke();
        return question;
    }
}
