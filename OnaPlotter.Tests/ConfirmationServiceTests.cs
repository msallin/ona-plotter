using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Coverage for <see cref="ConfirmationService"/>:
/// ConfirmAsync (yes/no), PromptAsync (text input), ChooseAsync and
/// MultiChooseAsync share the same modal host but resolve different
/// return types and have to cancel one another
/// cleanly. These tests pin the contract the dialog and call sites
/// depend on.
/// </summary>
public class ConfirmationServiceTests
{
    [Test]
    public async Task ConfirmAsync_Resolve_True()
    {
        var svc = new ConfirmationService();
        var task = svc.ConfirmAsync("Delete file?");
        await Assert.That(svc.IsPending).IsTrue();
        await Assert.That(svc.Pending).IsTypeOf<YesNoQuestion>();
        await Assert.That(svc.Pending!.Message).IsEqualTo("Delete file?");

        svc.Resolve(true);

        await Assert.That(await task).IsTrue();
        await Assert.That(svc.IsPending).IsFalse();
    }

    [Test]
    public async Task ConfirmAsync_Resolve_False()
    {
        var svc = new ConfirmationService();
        var task = svc.ConfirmAsync("Discard?");
        svc.Resolve(false);
        await Assert.That(await task).IsFalse();
    }

    [Test]
    public async Task PromptAsync_OK_ReturnsTrimmedText()
    {
        var svc = new ConfirmationService();
        var task = svc.PromptAsync("Rename to?", initialValue: "old");
        var question = (TextQuestion)svc.Pending!;
        await Assert.That(question.Text).IsEqualTo("old");

        // Simulate the dialog binding the user's edit through.
        question.Text = "  new name  ";
        svc.Resolve(true);

        await Assert.That(await task).IsEqualTo("new name");
    }

    [Test]
    public async Task PromptAsync_Cancel_ReturnsNull()
    {
        var svc = new ConfirmationService();
        var task = svc.PromptAsync("Rename to?", "old");
        ((TextQuestion)svc.Pending!).Text = "anything";
        svc.Resolve(false);
        await Assert.That(await task).IsNull();
    }

    [Test]
    [Arguments("   ")]
    [Arguments("")]
    public async Task PromptAsync_OK_BlankText_ReturnsNull(string text)
    {
        // Blank input should NOT round-trip as an empty
        // rename. Service strips it and returns null so callers can
        // use `is null` to mean "no valid answer". Regression check
        // for the rename dialog where blank trimmed input must not
        // clobber the existing name.
        var svc = new ConfirmationService();
        var task = svc.PromptAsync("Rename to?", "old");
        ((TextQuestion)svc.Pending!).Text = text;
        svc.Resolve(true);
        await Assert.That(await task).IsNull();
    }

    [Test]
    public async Task NewPrompt_While_Confirm_Pending_Cancels_Confirm()
    {
        // Cross-flavour cancellation contract: starting a new prompt
        // while a different one is pending must resolve the prior
        // task with the safer answer (false / null), never leave it
        // dangling and never deliver someone else's value.
        var svc = new ConfirmationService();
        var firstTask = svc.ConfirmAsync("first?");
        var secondTask = svc.PromptAsync("second?", "x");

        // First confirm should now have resolved to false.
        await Assert.That(firstTask.IsCompleted).IsTrue();
        await Assert.That(await firstTask).IsFalse();

        ((TextQuestion)svc.Pending!).Text = "y";
        svc.Resolve(true);
        await Assert.That(await secondTask).IsEqualTo("y");
    }

    [Test]
    public async Task NewConfirm_While_Prompt_Pending_Cancels_Prompt()
    {
        var svc = new ConfirmationService();
        var firstTask = svc.PromptAsync("rename?", "x");
        var secondTask = svc.ConfirmAsync("delete?");

        await Assert.That(firstTask.IsCompleted).IsTrue();
        await Assert.That(await firstTask).IsNull();

        svc.Resolve(true);
        await Assert.That(await secondTask).IsTrue();
    }

    [Test]
    public async Task A_Second_Question_Of_The_Same_Kind_Cancels_The_First()
    {
        var svc = new ConfirmationService();
        var yesNo = svc.ConfirmAsync("a?");
        _ = svc.ConfirmAsync("a?");
        await Assert.That(await yesNo).IsFalse();

        var text = svc.PromptAsync("a?", "x");
        _ = svc.PromptAsync("a?", "x");
        await Assert.That(await text).IsNull();

        var choice = svc.ChooseAsync("a?", ["A"]);
        _ = svc.ChooseAsync("a?", ["A"]);
        await Assert.That(await choice).IsNull();

        var multi = svc.MultiChooseAsync("a?", ["A"], ["A"]);
        _ = svc.MultiChooseAsync("a?", ["A"], ["A"]);
        await Assert.That(await multi).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Question_Without_Options_Ends_The_Pending_One(bool multi)
    {
        var svc = new ConfirmationService();
        var first = svc.ConfirmAsync("first?");
        int changes = 0;
        svc.OnChanged += () => changes++;

        if (multi) await svc.MultiChooseAsync("none", [], []);
        else await svc.ChooseAsync("none", []);

        await Assert.That(await first).IsFalse();
        await Assert.That((svc.IsPending, changes)).IsEqualTo((false, 1));
    }

    [Test]
    public async Task OnChanged_Fires_On_Open_And_Resolve()
    {
        var svc = new ConfirmationService();
        int calls = 0;
        svc.OnChanged += () => calls++;

        var task = svc.ConfirmAsync("?");
        svc.Resolve(true);
        await task;

        // Open + resolve = 2 notifications. The dialog host re-renders
        // on each so the modal mounts and unmounts cleanly.
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task ConfirmAsync_Destructive_Default_True()
    {
        // Destructive defaulting to true matches the historical
        // "every confirm is a delete" usage; explicit false is for
        // non-destructive prompts ("Save changes?" etc.).
        var svc = new ConfirmationService();
        _ = svc.ConfirmAsync("delete?");
        var delete = (YesNoQuestion)svc.Pending!;
        _ = svc.ConfirmAsync("save?", destructive: false);
        var save = (YesNoQuestion)svc.Pending!;

        await Assert.That((delete.Destructive, delete.ConfirmLabel, delete.CancelLabel))
            .IsEqualTo((true, "Confirm", "Cancel"));
        await Assert.That((save.Destructive, save.ConfirmLabel)).IsEqualTo((false, "OK"));
    }

    [Test]
    public async Task PromptAsync_Always_NonDestructive()
    {
        // A rename never takes the danger palette.
        var svc = new ConfirmationService();
        _ = svc.PromptAsync("rename?", "x");
        var question = (TextQuestion)svc.Pending!;
        await Assert.That((question.Destructive, question.ConfirmLabel)).IsEqualTo((false, "OK"));
    }

    [Test]
    public async Task ConfirmAsync_Custom_Labels_Surface_To_UI()
    {
        var svc = new ConfirmationService();
        _ = svc.ConfirmAsync("Discard?", confirmLabel: "Discard", cancelLabel: "Keep editing");
        var question = (YesNoQuestion)svc.Pending!;
        await Assert.That((question.ConfirmLabel, question.CancelLabel)).IsEqualTo(("Discard", "Keep editing"));
    }

    // ---------------- ChooseAsync ----------------------------------

    [Test]
    public async Task ChooseAsync_Pick_Returns_Selected_Option()
    {
        var svc = new ConfirmationService();
        var task = svc.ChooseAsync("Export as:", ["GPX", "GeoJSON"]);
        var question = (ChoiceQuestion)svc.Pending!;
        await Assert.That(question.Options).IsEquivalentTo(["GPX", "GeoJSON"]);
        await Assert.That(question.CancelLabel).IsEqualTo("Cancel");

        svc.Pick("GeoJSON");

        await Assert.That(await task).IsEqualTo("GeoJSON");
        await Assert.That(svc.IsPending).IsFalse();
    }

    [Test]
    public async Task ChooseAsync_Resolve_False_Returns_Null()
    {
        // Cancel button + Esc both go through Resolve(false). Helm
        // gets a null return so the caller can `is null` short-circuit
        // out, same convention as PromptAsync.
        var svc = new ConfirmationService();
        var task = svc.ChooseAsync("Export as:", ["GPX", "GeoJSON"]);
        svc.Resolve(false);
        await Assert.That(await task).IsNull();
    }

    [Test]
    public async Task ChooseAsync_EmptyOptions_Returns_Null_Synchronously()
    {
        // Degenerate caller: opens a chooser with zero options. The
        // service refuses rather than show an empty dialog the helm
        // has to dismiss. Returns null synchronously so the awaiting
        // call site continues straight through.
        var svc = new ConfirmationService();
        var result = await svc.ChooseAsync("?", []);
        await Assert.That(result).IsNull();
        await Assert.That(svc.IsPending).IsFalse();
    }

    [Test]
    public async Task NewChoose_While_Confirm_Pending_Cancels_Confirm()
    {
        var svc = new ConfirmationService();
        var firstTask = svc.ConfirmAsync("delete?");
        var secondTask = svc.ChooseAsync("export as:", ["GPX", "GeoJSON"]);

        await Assert.That(firstTask.IsCompleted).IsTrue();
        await Assert.That(await firstTask).IsFalse();

        svc.Pick("GPX");
        await Assert.That(await secondTask).IsEqualTo("GPX");
    }

    [Test]
    public async Task NewConfirm_While_Choose_Pending_Cancels_Choose()
    {
        var svc = new ConfirmationService();
        var firstTask = svc.ChooseAsync("export as:", ["GPX", "GeoJSON"]);
        var secondTask = svc.ConfirmAsync("delete?");

        await Assert.That(firstTask.IsCompleted).IsTrue();
        await Assert.That(await firstTask).IsNull();

        svc.Resolve(true);
        await Assert.That(await secondTask).IsTrue();
    }

    [Test]
    public async Task Pick_When_No_Choose_Pending_IsNoOp()
    {
        // Defensive: a stale dialog double-click after the modal was
        // already dismissed must not throw. Pick on no-pending-choose
        // is silently dropped; nothing observable changes.
        var svc = new ConfirmationService();
        svc.Pick("GPX");
        await Assert.That(svc.IsPending).IsFalse();
    }

    // -----------------------------------------------------------------
    // MultiChooseAsync: a checkbox-style picker for the GPX export
    // field set. The dialog two-way binds checked state through
    // ToggleMultiChoice; Resolve(true) snapshots the current set; null
    // on Cancel. Tests below pin the state machine, the defaults
    // intersect with options behaviour, and the toggle gating.
    // -----------------------------------------------------------------

    [Test]
    public async Task MultiChooseAsync_Resolve_True_Returns_Currently_Checked_Set()
    {
        var svc = new ConfirmationService();
        var task = svc.MultiChooseAsync(
            "Pick fields", ["Speed", "Course", "Depth"],
            defaults: ["Speed", "Course", "Depth"]);

        var question = (MultiChoiceQuestion)svc.Pending!;
        await Assert.That(question.Selected.Count).IsEqualTo(3);
        await Assert.That(question.ConfirmLabel).IsEqualTo("Export");

        svc.Resolve(true);
        var result = await task;
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Count).IsEqualTo(3);
        await Assert.That(result.Contains("Speed")).IsTrue();
        await Assert.That(result.Contains("Course")).IsTrue();
        await Assert.That(result.Contains("Depth")).IsTrue();
        await Assert.That(svc.IsPending).IsFalse();
    }

    [Test]
    public async Task MultiChooseAsync_Resolve_False_Returns_Null()
    {
        var svc = new ConfirmationService();
        var task = svc.MultiChooseAsync(
            "Pick", ["A", "B"], defaults: ["A"]);
        svc.Resolve(false);
        await Assert.That(await task).IsNull();
    }

    [Test]
    public async Task MultiChooseAsync_Toggle_Adds_And_Removes_From_Selected_Set()
    {
        var svc = new ConfirmationService();
        var task = svc.MultiChooseAsync(
            "Pick", ["Speed", "Course", "Depth"],
            defaults: ["Speed"]);

        // Default seeded one option only.
        var question = (MultiChoiceQuestion)svc.Pending!;
        await Assert.That(question.Selected.Contains("Speed")).IsTrue();
        await Assert.That(question.Selected.Contains("Course")).IsFalse();

        question.Select("Course", true);
        await Assert.That(question.Selected.Contains("Course")).IsTrue();

        question.Select("Speed", false);
        await Assert.That(question.Selected.Contains("Speed")).IsFalse();

        svc.Resolve(true);
        var result = await task;
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Count).IsEqualTo(1);
        await Assert.That(result.Contains("Course")).IsTrue();
    }

    [Test]
    public async Task MultiChooseAsync_Defaults_Intersect_With_Options()
    {
        // A defaults entry that's NOT in options must NOT be smuggled
        // into the resolved set. Defensive: a caller-supplied stale
        // default key shouldn't be able to poison the return value.
        var svc = new ConfirmationService();
        var task = svc.MultiChooseAsync(
            "Pick", ["Speed", "Course"],
            defaults: ["Speed", "NotAnOption"]);

        var question = (MultiChoiceQuestion)svc.Pending!;
        await Assert.That(question.Selected).IsEquivalentTo(["Speed"]);

        svc.Resolve(true);
        var result = await task;
        await Assert.That(result!.Count).IsEqualTo(1);
    }

    [Test]
    public async Task MultiChooseAsync_All_Unchecked_OK_Returns_Empty_Set_Not_Null()
    {
        // Empty set after Resolve(true) is distinct from null
        // (= Cancel). A helm explicitly un-checking every option and
        // clicking Export should land an empty set so the caller can
        // proceed with the bare-bones export shape.
        var svc = new ConfirmationService();
        var task = svc.MultiChooseAsync(
            "Pick", ["A", "B"], defaults: []);

        svc.Resolve(true);
        var result = await task;
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Count).IsEqualTo(0);
    }

    [Test]
    public async Task MultiChooseAsync_EmptyOptions_Returns_Empty_Set_Synchronously()
    {
        // Degenerate caller: no options to pick from. Don't open an
        // empty dialog that the helm has to dismiss; resolve to the
        // empty set so the awaiting code short-circuits cleanly.
        var svc = new ConfirmationService();
        var result = await svc.MultiChooseAsync(
            "Pick", [], defaults: []);
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Count).IsEqualTo(0);
        await Assert.That(svc.IsPending).IsFalse();
    }

    [Test]
    public async Task MultiChooseAsync_Cancels_Other_Pending_Prompts()
    {
        var svc = new ConfirmationService();
        var first = svc.ConfirmAsync("Old?");
        var second = svc.MultiChooseAsync(
            "New", ["A"], defaults: ["A"]);
        await Assert.That(first.IsCompleted).IsTrue();
        await Assert.That(await first).IsFalse();
        svc.Resolve(true);
        await Assert.That((await second)!.Count).IsEqualTo(1);
    }
}
