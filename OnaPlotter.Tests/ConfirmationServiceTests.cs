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
        var task = svc.ConfirmAsync("Delete file?", "Delete");
        await Assert.That(svc.IsPending).IsTrue();
        await Assert.That(svc.Pending).IsTypeOf<YesNoQuestion>();
        await Assert.That(svc.Pending!.Message).IsEqualTo("Delete file?");

        svc.Resolve(true);

        await Assert.That(await task).IsTrue();
        await Assert.That(svc.IsPending).IsFalse();
    }

    [Test]
    public async Task PromptAsync_OK_ReturnsTrimmedText()
    {
        var svc = new ConfirmationService();
        var task = svc.PromptAsync("Rename to?", "Rename", initialValue: "old");
        var question = (TextQuestion)svc.Pending!;
        await Assert.That(question.Text).IsEqualTo("old");

        // Simulate the dialog binding the user's edit through.
        question.Text = "  new name  ";
        svc.Resolve(true);

        await Assert.That(await task).IsEqualTo("new name");
    }

    [Test]
    public async Task ACancel_AnswersNo_OrNothing()
    {
        var svc = new ConfirmationService();

        var yesNo = svc.ConfirmAsync("Discard?", "Discard");
        svc.Resolve(false);
        var text = svc.PromptAsync("Rename to?", "Rename", "old");
        svc.Resolve(false);
        var choice = svc.ChooseAsync("Export as:", ["GPX", "GeoJSON"]);
        svc.Resolve(false);
        var set = svc.MultiChooseAsync("Pick", ["A", "B"], ["A"], "Export");
        svc.Resolve(false);

        await Assert.That(await yesNo).IsFalse();
        await Assert.That(await text).IsNull();
        await Assert.That(await choice).IsNull();
        await Assert.That(await set).IsNull();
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
        var task = svc.PromptAsync("Rename to?", "Rename", "old");
        ((TextQuestion)svc.Pending!).Text = text;
        svc.Resolve(true);
        await Assert.That(await task).IsNull();
    }

    // Nobody is left waiting, and nobody gets the answer to another question.
    [Test]
    public async Task ANewQuestion_EndsThePendingOne_AsCancelled()
    {
        var svc = new ConfirmationService();

        var yesNo = svc.ConfirmAsync("a?", "Delete");
        var text = svc.PromptAsync("b?", "Rename", "x");
        await Assert.That((yesNo.IsCompleted, await yesNo)).IsEqualTo((true, false));

        var choice = svc.ChooseAsync("c?", ["A"]);
        await Assert.That(await text).IsNull();

        var set = svc.MultiChooseAsync("d?", ["A"], ["A"], "Export");
        await Assert.That(await choice).IsNull();

        var last = svc.ConfirmAsync("e?", "Delete");
        await Assert.That(await set).IsNull();

        var again = svc.ConfirmAsync("e?", "Delete");
        await Assert.That(await last).IsFalse();
        svc.Resolve(true);
        await Assert.That(await again).IsTrue();
    }

    // No empty dialog: the caller goes on at once.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Question_Without_Options_Ends_The_Pending_One(bool multi)
    {
        var svc = new ConfirmationService();
        var first = svc.ConfirmAsync("first?", "Delete");
        int changes = 0;
        svc.OnChanged += () => changes++;

        if (multi) await Assert.That((await svc.MultiChooseAsync("none", [], [], "Export"))!).IsEmpty();
        else await Assert.That(await svc.ChooseAsync("none", [])).IsNull();

        await Assert.That(await first).IsFalse();
        await Assert.That((svc.IsPending, changes)).IsEqualTo((false, 1));
    }

    [Test]
    public async Task OnChanged_Fires_On_Open_And_Resolve()
    {
        var svc = new ConfirmationService();
        int calls = 0;
        svc.OnChanged += () => calls++;

        var task = svc.ConfirmAsync("?", "Delete");
        svc.Resolve(true);
        await task;

        // Open + resolve = 2 notifications. The dialog host re-renders
        // on each so the modal mounts and unmounts cleanly.
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task ConfirmAsync_Is_Destructive_Unless_Said_Otherwise()
    {
        // Destructive is the default, as most questions delete; explicit
        // false is for the others ("Save changes?").
        var svc = new ConfirmationService();
        _ = svc.ConfirmAsync("delete?", "Delete");
        var delete = (YesNoQuestion)svc.Pending!;
        _ = svc.ConfirmAsync("save?", "Save", destructive: false);
        var save = (YesNoQuestion)svc.Pending!;

        await Assert.That((delete.Destructive, delete.ConfirmLabel, delete.CancelLabel))
            .IsEqualTo((true, "Delete", "Cancel"));
        await Assert.That((save.Destructive, save.ConfirmLabel)).IsEqualTo((false, "Save"));
    }

    [Test]
    public async Task PromptAsync_Always_NonDestructive()
    {
        // A rename never takes the danger palette.
        var svc = new ConfirmationService();
        _ = svc.PromptAsync("rename?", "Rename", "x");
        var question = (TextQuestion)svc.Pending!;
        await Assert.That((question.Destructive, question.ConfirmLabel, question.CancelLabel)).IsEqualTo((false, "Rename", "Cancel"));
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
            defaults: ["Speed", "Course", "Depth"], "Export");

        var question = (MultiChoiceQuestion)svc.Pending!;
        await Assert.That(question.Selected.Count).IsEqualTo(3);
        await Assert.That((question.ConfirmLabel, question.CancelLabel)).IsEqualTo(("Export", "Cancel"));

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
    public async Task MultiChooseAsync_Toggle_Adds_And_Removes_From_Selected_Set()
    {
        var svc = new ConfirmationService();
        var task = svc.MultiChooseAsync(
            "Pick", ["Speed", "Course", "Depth"],
            defaults: ["Speed"], "Export");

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
            defaults: ["Speed", "NotAnOption"], "Export");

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
            "Pick", ["A", "B"], defaults: [], "Export");

        svc.Resolve(true);
        var result = await task;
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Count).IsEqualTo(0);
    }

}
