using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Test double for <see cref="IConfirmationService"/>. Defaults to
/// "always confirm" (the production native <c>confirm()</c> can't
/// be exercised from bUnit anyway); tests that need the "declined"
/// path flip <see cref="AutoConfirm"/> to false.
///
/// Captures the last message so tests can assert on the prompt
/// text without having to stub JSInterop.
/// </summary>
internal sealed class FakeConfirmationService : IConfirmationService
{
    public bool AutoConfirm { get; set; } = true;
    public string? LastMessage { get; private set; }
    public int CallCount { get; private set; }
    /// <summary>What happens while a question of <see cref="ConfirmAsync"/> or
    /// <see cref="ChooseAsync"/> is open.</summary>
    public Action? WhileAsked { get; set; }

    public string? ConfirmLabel { get; private set; }
    public string? CancelLabel { get; private set; }
    /// <summary>A yes / no question stays open until <see cref="Resolve"/>,
    /// instead of answering itself.</summary>
    public bool Holds { get; set; }
    private TaskCompletionSource<bool>? _held;
    public bool IsPending => _held is not null;
    public void Resolve(bool ok)
    {
        var held = _held;
        _held = null;
        held?.SetResult(ok);
    }

    public Task<bool> ConfirmAsync(string message, string confirmLabel,
        bool destructive = true, string? cancelLabel = null)
    {
        CallCount++;
        LastMessage = message;
        ConfirmLabel = confirmLabel;
        CancelLabel = cancelLabel;
        WhileAsked?.Invoke();
        if (!Holds) return Task.FromResult(AutoConfirm);
        _held = new TaskCompletionSource<bool>();
        return _held.Task;
    }

    /// <summary>Auto-answer for <see cref="PromptAsync"/>. Defaults
    /// to null (simulates a Cancel). Tests that exercise the rename
    /// flow set this to the desired string; AutoConfirm also gates
    /// this - false means return null regardless.</summary>
    public string? AutoPromptValue { get; set; }

    /// <summary>What the last prompt's field held.</summary>
    public string? PromptedWith { get; private set; }

    public Task<string?> PromptAsync(string message, string confirmLabel,
        string initialValue = "", string? cancelLabel = null)
    {
        CallCount++;
        LastMessage = message;
        PromptedWith = initialValue;
        ConfirmLabel = confirmLabel;
        CancelLabel = cancelLabel;
        return Task.FromResult(AutoConfirm ? AutoPromptValue : null);
    }

    /// <summary>Auto-answer for <see cref="ChooseAsync"/>. Tests that
    /// exercise the chooser flow set this to one of the offered
    /// option labels; any other answers as Cancel, as does AutoConfirm
    /// false.</summary>
    public string? AutoChooseValue { get; set; }

    /// <summary>The option of the last chooser that destroys, and the order
    /// of all of them.</summary>
    public string? Destructive { get; private set; }
    public IReadOnlyList<string>? Options { get; private set; }

    public Task<string?> ChooseAsync(string message, IReadOnlyList<string> options, string? destructive = null)
    {
        (Options, Destructive) = (options, destructive);
        CallCount++;
        LastMessage = message;
        ConfirmLabel = null;
        CancelLabel = "Cancel";
        WhileAsked?.Invoke();
        return Task.FromResult(AutoConfirm ? options.FirstOrDefault(o => o == AutoChooseValue) : null);
    }

    /// <summary>Auto-answer for <see cref="MultiChooseAsync"/>. Tests
    /// that exercise the multi-select flow set this to the set of
    /// option labels that should come back as checked; AutoConfirm
    /// gates this - false means return null (simulates Cancel)
    /// regardless. Null defaults to the empty set (helm un-checked
    /// everything before clicking Export).</summary>
    public IReadOnlySet<string>? AutoMultiChooseValue { get; set; }

    public Task<IReadOnlySet<string>?> MultiChooseAsync(string message,
        IReadOnlyList<string> options,
        IReadOnlyCollection<string> defaults,
        string confirmLabel)
    {
        CallCount++;
        LastMessage = message;
        ConfirmLabel = confirmLabel;
        CancelLabel = "Cancel";
        return Task.FromResult(AutoConfirm
            ? AutoMultiChooseValue ?? new HashSet<string>(defaults ?? [], StringComparer.Ordinal)
            : null);
    }
}
