namespace OnaPlotter.Services;

/// <summary>
/// Shared confirmation prompt for destructive actions (delete
/// waypoint / stop navigation / clear route / raise anchor / ...).
/// One implementation behind every confirmation call so the modal
/// styling, accessibility, and theme-awareness stay consistent
/// without 8+ call sites needing to touch the native
/// <c>window.confirm</c> dialog.
/// </summary>
public interface IConfirmationService
{
    /// <summary>Shows a prompt and resolves to <c>true</c> when the user
    /// confirms, <c>false</c> when they cancel or the prompt can't
    /// render. <paramref name="confirmLabel"/> names the action ("Delete",
    /// "Replace", "Discard"): a generic button invites "user cancels the
    /// cancellation" traps. <paramref name="cancelLabel"/> defaults to
    /// "Cancel".</summary>
    Task<bool> ConfirmAsync(string message, string confirmLabel,
        bool destructive = true, string? cancelLabel = null);

    /// <summary>Text-input variant. Shows the modal with an input
    /// field pre-filled with <paramref name="initialValue"/>; resolves
    /// to the trimmed user-entered string on OK with non-empty input,
    /// or <c>null</c> on Cancel / Escape OR when OK is tapped on
    /// whitespace-only input (so callers can use <c>is null</c> to
    /// mean "no usable answer"). Prefer this over <c>window.prompt</c>
    /// - the native dialog is blocked in some iOS PWA / MDM profiles
    /// and ignores the app theme, while this one reuses the themed
    /// modal host. Destructive is forced to false so the OK button
    /// uses the primary palette (text-rename is rarely destructive).</summary>
    Task<string?> PromptAsync(string message, string confirmLabel,
        string initialValue = "", string? cancelLabel = null);

    /// <summary>N-option chooser. Shows the modal with one button per
    /// entry in <paramref name="options"/> plus a Cancel; resolves to
    /// the picked option string, or <c>null</c> on Cancel / Escape /
    /// backdrop click. Used for "Export as GPX or GeoJSON?" - where
    /// a yes/no Confirm would force misleading "Cancel = GeoJSON"
    /// labelling and a free-text Prompt would be slower than two
    /// taps. Caller can <c>switch</c> on the returned string; null
    /// means "no usable answer", same convention as
    /// <see cref="PromptAsync"/>. <paramref name="destructive"/> names the
    /// option that destroys something, which is shown and pressed as such.</summary>
    Task<string?> ChooseAsync(string message, IReadOnlyList<string> options, string? destructive = null);

    /// <summary>Multi-select variant of <see cref="ChooseAsync"/>.
    /// Shows the modal with a checkbox per entry in
    /// <paramref name="options"/>, pre-checked per
    /// <paramref name="defaults"/>, plus a confirm + Cancel button.
    /// Resolves to the set of picked option strings on OK, or
    /// <c>null</c> on Cancel / Escape / backdrop click.
    /// <para>Used for the GPX export field picker (speed / course /
    /// depth) where the helm wants to opt in / out per export. An
    /// empty default set is honoured (everything starts unchecked);
    /// passing options without a defaults entry treats that option
    /// as unchecked.</para></summary>
    Task<IReadOnlySet<string>?> MultiChooseAsync(string message,
        IReadOnlyList<string> options,
        IReadOnlyCollection<string> defaults,
        string confirmLabel);

    /// <summary>Whether a question waits for its answer.</summary>
    bool IsPending { get; }

    /// <summary>Answers a pending question as its primary button
    /// (<paramref name="ok"/>) or Cancel would; nothing without one.</summary>
    void Resolve(bool ok);
}
