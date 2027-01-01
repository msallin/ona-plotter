namespace OnaPlotter.Services;

/// <summary>
/// What the modal host <c>ConfirmationDialog.razor</c> shows and answers.
/// Callers ask through <see cref="IConfirmationService"/> and see none of it.
/// </summary>
public interface IPendingQuestion
{
    /// <summary>The question that waits for an answer; null when none
    /// does.</summary>
    Question? Pending { get; }

    /// <summary>Fires when <see cref="Pending"/> changes.</summary>
    event Action? OnChanged;

    /// <summary>Answers the pending question with its primary button
    /// (<paramref name="ok"/>) or with Cancel.</summary>
    void Resolve(bool ok);

    /// <summary>Answers a pending <see cref="ChoiceQuestion"/> with one of
    /// its options.</summary>
    void Pick(string option);
}

/// <summary>One question: its texts and the answer its asker awaits.</summary>
public abstract class Question(string message, string cancelLabel)
{
    public string Message { get; } = message;

    public string CancelLabel { get; } = cancelLabel;

    /// <summary>Ends the wait, with the answer of the primary button or, for
    /// false, of Cancel.</summary>
    internal abstract void Answer(bool ok);

    // The asker goes on only after the dialog's own work is done.
    private protected static TaskCompletionSource<T> NewAnswer<T>()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>A question with a primary button beside Cancel.</summary>
public abstract class OkQuestion(string message, string confirmLabel, string cancelLabel)
    : Question(message, cancelLabel)
{
    public string ConfirmLabel { get; } = confirmLabel;

    /// <summary>Whether the primary button takes the danger palette.</summary>
    public virtual bool Destructive => false;
}

/// <summary>Yes or no.</summary>
public sealed class YesNoQuestion(string message, bool destructive, string confirmLabel, string cancelLabel)
    : OkQuestion(message, confirmLabel, cancelLabel)
{
    private readonly TaskCompletionSource<bool> _answer = NewAnswer<bool>();

    public override bool Destructive => destructive;

    internal Task<bool> Answered => _answer.Task;

    internal override void Answer(bool ok) => _answer.TrySetResult(ok);
}

/// <summary>A line of text. Answered trimmed; null for Cancel and for
/// nothing but white space.</summary>
public sealed class TextQuestion(string message, string initialValue, string confirmLabel, string cancelLabel)
    : OkQuestion(message, confirmLabel, cancelLabel)
{
    private readonly TaskCompletionSource<string?> _answer = NewAnswer<string?>();

    /// <summary>What the input holds.</summary>
    public string Text { get; set; } = initialValue;

    internal Task<string?> Answered => _answer.Task;

    internal override void Answer(bool ok)
        => _answer.TrySetResult(ok && !string.IsNullOrWhiteSpace(Text) ? Text.Trim() : null);
}

/// <summary>One of several options, each with a button of its own.</summary>
public sealed class ChoiceQuestion(string message, IReadOnlyList<string> options, string? destructive, string cancelLabel)
    : Question(message, cancelLabel)
{
    private readonly TaskCompletionSource<string?> _answer = NewAnswer<string?>();

    public IReadOnlyList<string> Options { get; } = options;

    /// <summary>The option that destroys something; null when none does.</summary>
    public string? Destructive { get; } = destructive;

    internal Task<string?> Answered => _answer.Task;

    internal void Picked(string option) => _answer.TrySetResult(option);

    // Without a primary button only Cancel ends here.
    internal override void Answer(bool ok) => _answer.TrySetResult(null);
}

/// <summary>Any number of options, ticked and then confirmed.</summary>
public sealed class MultiChoiceQuestion(string message, IReadOnlyList<string> options,
    IReadOnlyCollection<string> defaults, string confirmLabel, string cancelLabel)
    : OkQuestion(message, confirmLabel, cancelLabel)
{
    private readonly TaskCompletionSource<IReadOnlySet<string>?> _answer = NewAnswer<IReadOnlySet<string>?>();
    private readonly HashSet<string> _selected = new(options.Where(defaults.Contains), StringComparer.Ordinal);

    public IReadOnlyList<string> Options { get; } = options;

    public IReadOnlySet<string> Selected => _selected;

    public void Select(string option, bool selected)
    {
        if (selected) _selected.Add(option);
        else _selected.Remove(option);
    }

    internal Task<IReadOnlySet<string>?> Answered => _answer.Task;

    internal override void Answer(bool ok) => _answer.TrySetResult(ok ? _selected : null);
}
