using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using OnaPlotter.Components.Shared;
using OnaPlotter.Services;
using OnaPlotter.Services.State;

namespace OnaPlotter.Tests.Components;

public class ConfirmationDialogTests
{
    private const string Viewport = "./js/platform/viewport.js";

    private sealed class Rig : IDisposable
    {
        public Bunit.BunitContext Ctx { get; } = new();
        public ConfirmationService Confirmations { get; } = new();
        public ChartHold Chart { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public BunitJSModuleInterop Module { get; }
        public IRenderedComponent<ConfirmationDialog> Cut { get; }

        /// <param name="runtime">Stands before the page's runtime.</param>
        public Rig(Func<IJSRuntime, IJSRuntime>? runtime = null)
        {
            if (runtime is not null) Ctx.Services.AddSingleton(runtime(Ctx.JSInterop.JSRuntime));
            Ctx.Services.AddSingleton<IPendingQuestion>(Confirmations);
            Ctx.Services.AddSingleton(Chart);
            Ctx.Services.AddSingleton<TimeProvider>(Time);
            Ctx.JSInterop.Mode = JSRuntimeMode.Loose;
            Module = Ctx.JSInterop.SetupModule(Viewport);
            Module.Mode = JSRuntimeMode.Loose;
            Ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("map");
            Cut = Ctx.Render<ConfirmationDialog>();
        }

        // By element reference id. The markup carries one only when the
        // element is new, so each question's are noted as it opens.
        private readonly Dictionary<string, string> _controls = [];

        /// <summary>Asks on the renderer, as a component does.</summary>
        public async Task<T> AskAsync<T>(Func<ConfirmationService, T> ask)
        {
            T asked = default!;
            await Cut.InvokeAsync(() => asked = ask(Confirmations));
            foreach (var element in Cut.FindAll("button, input"))
            {
                if (element.Attributes.FirstOrDefault(a => a.Name.EndsWith("elementreference", StringComparison.OrdinalIgnoreCase))
                    is { Value.Length: > 0 } reference)
                {
                    _controls[reference.Value] = element.TagName == "INPUT" ? "input" : element.TextContent.Trim();
                }
            }
            return asked;
        }

        /// <summary>Which of the dialog's controls the last focus call named.</summary>
        public string Focused()
            => _controls[((ElementReference)Ctx.JSInterop.Invocations["Blazor._internal.domWrapper.focus"][^1].Arguments[0]!).Id];

        public int FocusCalls => Ctx.JSInterop.Invocations["Blazor._internal.domWrapper.focus"].Count;

        public Task ClickAsync(string selector)
            => Cut.InvokeAsync(() => Cut.Find(selector).ClickAsync(new()));

        public Task PressOnDialogAsync(string key)
            => Cut.InvokeAsync(() => Cut.Find(".confirm-dialog").KeyDownAsync(new KeyboardEventArgs { Key = key }));

        /// <summary>A key on the focused control, which bubbles to the dialog.
        /// A button answers Enter with a click of its own.</summary>
        public Task PressAsync(string selector, string key)
            => Cut.InvokeAsync(() => Cut.Find(selector).KeyDownAsync(new KeyboardEventArgs { Key = key }));

        public void Dispose() => Ctx.Dispose();
    }

    [Test]
    public async Task Enter_On_Cancel_Refuses_The_Question()
    {
        using var rig = new Rig();
        var asked = await rig.AskAsync(c => c.ConfirmAsync("Delete waypoint 'A'?", "Delete"));

        // The browser turns Enter on a button into the key press, then the click.
        await rig.PressAsync(".confirm-actions .map-btn:not(.map-btn-main)", "Enter");
        await Assert.That(asked.IsCompleted).IsFalse();
        await rig.Cut.InvokeAsync(() => rig.Cut.Find(".confirm-actions .map-btn:not(.map-btn-main)").ClickAsync(new()));

        await Assert.That(await asked).IsFalse();
    }

    [Test]
    public async Task Enter_On_Cancel_Picks_No_Fields()
    {
        using var rig = new Rig();
        var asked = await rig.AskAsync(c => c.MultiChooseAsync("Export with:", ["Speed"], ["Speed"], "Export"));

        await rig.PressAsync(".confirm-actions .map-btn:not(.map-btn-main)", "Enter");
        await Assert.That(asked.IsCompleted).IsFalse();
        await rig.Cut.InvokeAsync(() => rig.Cut.Find(".confirm-actions .map-btn:not(.map-btn-main)").ClickAsync(new()));

        await Assert.That(await asked).IsNull();
    }

    [Test]
    public async Task Enter_In_The_Input_Answers_With_The_Text()
    {
        using var rig = new Rig();
        var asked = await rig.AskAsync(c => c.PromptAsync("Rename to?", "Rename", "old"));
        await rig.Cut.InvokeAsync(() => rig.Cut.Find(".confirm-input").InputAsync(new() { Value = "new" }));

        await rig.PressAsync(".confirm-input", "Enter");

        await Assert.That(await asked).IsEqualTo("new");
    }

    [Test]
    [Arguments("confirm")]
    [Arguments("prompt")]
    [Arguments("choose")]
    [Arguments("multi")]
    public async Task Escape_Cancels(string kind)
    {
        using var rig = new Rig();
        Task asked = await rig.AskAsync<Task>(c => kind switch
        {
            "confirm" => c.ConfirmAsync("?", "Delete"),
            "prompt" => c.PromptAsync("?", "Rename"),
            "choose" => c.ChooseAsync("?", ["A"]),
            _ => c.MultiChooseAsync("?", ["A"], ["A"], "Export"),
        });

        await rig.PressOnDialogAsync("Escape");

        await asked;
        await Assert.That(rig.Confirmations.IsPending).IsFalse();
        await Assert.That(asked switch
        {
            Task<bool> yesNo => !yesNo.Result,
            Task<string?> text => text.Result is null,
            Task<IReadOnlySet<string>?> set => set.Result is null,
            _ => false,
        }).IsTrue();
    }

    [Test]
    public async Task Every_Question_Takes_The_Focus_And_Holds_It()
    {
        using var rig = new Rig();

        _ = await rig.AskAsync(c => c.ConfirmAsync("Delete?", "Delete"));
        await Assert.That(rig.Focused()).IsEqualTo("Cancel");
        await Assert.That(rig.Module.Invocations["attachFocusTrap"].Count).IsEqualTo(1);

        // One question in place of another, the dialog staying up.
        _ = await rig.AskAsync(c => c.PromptAsync("Rename to?", "Rename"));
        await Assert.That(rig.Focused()).IsEqualTo("input");

        var fields = await rig.AskAsync(c => c.MultiChooseAsync("Export with:", ["Speed"], [], "Export"));
        await Assert.That(rig.Focused()).IsEqualTo("Cancel");

        // Ticking a box leaves the focus where the helm put it.
        int calls = rig.FocusCalls;
        await rig.Cut.InvokeAsync(() => rig.Cut.Find("input[type=checkbox]").ChangeAsync(new() { Value = true }));
        await Assert.That(rig.FocusCalls).IsEqualTo(calls);
        await Assert.That(fields.IsCompleted).IsFalse();
    }

    [Test]
    public async Task The_Buttons_And_Fields_Answer_The_Question_Shown()
    {
        using var rig = new Rig();
        var yes = await rig.AskAsync(c => c.ConfirmAsync("Delete?", "Delete"));
        await Assert.That(rig.Cut.Find(".confirm-actions .map-btn-danger").TextContent.Trim()).IsEqualTo("Delete");
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Cut.InvokeAsync(() => rig.Cut.Find(".confirm-actions .map-btn-danger").ClickAsync(new()));
        await Assert.That(await yes).IsTrue();

        var picked = await rig.AskAsync(c => c.ChooseAsync("Export as:", ["GPX", "GeoJSON"]));
        await rig.Cut.InvokeAsync(() => rig.Cut.FindAll(".confirm-actions .map-btn-main:not(.map-btn-danger)")[1].ClickAsync(new()));
        await Assert.That(await picked).IsEqualTo("GeoJSON");

        var fields = await rig.AskAsync(c => c.MultiChooseAsync("Export with:", ["Speed", "Depth"], ["Speed"], "Export"));
        var group = rig.Cut.Find("[role=group]");
        await Assert.That(rig.Cut.Find($"#{group.GetAttribute("aria-labelledby")}").TextContent).IsEqualTo("Export with:");
        await rig.Cut.InvokeAsync(() => rig.Cut.FindAll("input[type=checkbox]")[0].ChangeAsync(new() { Value = false }));
        await rig.Cut.InvokeAsync(() => rig.Cut.FindAll("input[type=checkbox]")[1].ChangeAsync(new() { Value = true }));
        await rig.Cut.InvokeAsync(() => rig.Cut.Find(".confirm-actions .map-btn-main:not(.map-btn-danger)").ClickAsync(new()));
        await Assert.That(await fields).IsEquivalentTo(["Depth"]);
        await Assert.That(rig.Cut.FindAll(".confirm-dialog")).IsEmpty();
    }

    // The second tap of a double tap lands where the dialog just came up.
    [Test]
    public async Task The_Red_Button_Takes_No_Press_For_Half_A_Second()
    {
        using var rig = new Rig();
        var asked = await rig.AskAsync(c => c.ConfirmAsync("Delete?", "Delete"));

        await rig.ClickAsync(".confirm-actions .map-btn-danger");
        rig.Time.Advance(TimeSpan.FromMilliseconds(499));
        await rig.ClickAsync(".confirm-actions .map-btn-danger");
        await Assert.That(asked.IsCompleted).IsFalse();

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await rig.ClickAsync(".confirm-actions .map-btn-danger");
        await Assert.That(await asked).IsTrue();
    }

    [Test]
    public async Task A_Question_That_Takes_Anothers_Place_Starts_Its_Own_Half_Second()
    {
        using var rig = new Rig();
        _ = await rig.AskAsync(c => c.ConfirmAsync("Delete A?", "Delete"));
        rig.Time.Advance(TimeSpan.FromSeconds(1));

        var second = await rig.AskAsync(c => c.ConfirmAsync("Delete B?", "Delete"));
        await rig.ClickAsync(".confirm-actions .map-btn-danger");

        await Assert.That(second.IsCompleted).IsFalse();
    }

    // Two drafts are asked about one after the other, in the same place.
    [Test]
    public async Task An_Option_That_Destroys_Is_Red_And_Takes_No_Press_For_Half_A_Second()
    {
        using var rig = new Rig();
        var first = await rig.AskAsync(c => c.ChooseAsync("Restore A?", ["Discard", "Restore"], destructive: "Discard"));
        await Assert.That(rig.Cut.Find(".confirm-actions .map-btn-danger").TextContent.Trim()).IsEqualTo("Discard");
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.ClickAsync(".confirm-actions .map-btn-danger");
        await Assert.That(await first).IsEqualTo("Discard");

        var second = await rig.AskAsync(c => c.ChooseAsync("Restore B?", ["Discard", "Restore"], destructive: "Discard"));
        await rig.ClickAsync(".confirm-actions .map-btn-danger");
        rig.Time.Advance(TimeSpan.FromMilliseconds(499));
        await rig.ClickAsync(".confirm-actions .map-btn-danger");
        await Assert.That(second.IsCompleted).IsFalse();

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await rig.ClickAsync(".confirm-actions .map-btn-danger");
        await Assert.That(await second).IsEqualTo("Discard");
    }

    [Test]
    public async Task Cancel_Escape_And_What_Destroys_Nothing_Answer_At_Once()
    {
        using var rig = new Rig();
        var cancelled = await rig.AskAsync(c => c.ConfirmAsync("Delete?", "Delete"));
        await rig.ClickAsync(".confirm-actions .map-btn:not(.map-btn-main)");
        await Assert.That(await cancelled).IsFalse();

        var escaped = await rig.AskAsync(c => c.ConfirmAsync("Delete?", "Delete"));
        await rig.PressOnDialogAsync("Escape");
        await Assert.That(await escaped).IsFalse();

        var resumed = await rig.AskAsync(c => c.ConfirmAsync("Resume?", "Resume", destructive: false));
        await rig.ClickAsync(".confirm-actions .map-btn-main:not(.map-btn-danger)");
        await Assert.That(await resumed).IsTrue();

        var restored = await rig.AskAsync(c => c.ChooseAsync("Restore?", ["Discard", "Restore"], destructive: "Discard"));
        await rig.ClickAsync(".confirm-actions .map-btn-main:not(.map-btn-danger)");
        await Assert.That(await restored).IsEqualTo("Restore");
    }

    // A quick Tab, Tab would leave a question that has the focus and not yet the
    // trap.
    [Test]
    public async Task The_Focus_Is_Held_From_The_Moment_The_Question_Has_It()
    {
        using var rig = new Rig();
        var focus = rig.Ctx.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true);

        // The call is still out.
        _ = await rig.AskAsync(c => c.ConfirmAsync("Delete?", "Delete"));

        await Assert.That(focus.Invocations.Count).IsEqualTo(1);
        await Assert.That(rig.Module.Invocations["attachFocusTrap"].Count).IsEqualTo(1);
    }

    [Test]
    public async Task The_Script_Is_Asked_For_Before_The_First_Question()
    {
        var held = new HeldImport(Viewport);
        using var rig = new Rig(held.Around);
        await rig.Cut.InvokeAsync(held.Arrive.SetResult);

        await Assert.That(rig.Ctx.JSInterop.Invocations["import"].Count).IsEqualTo(1);
    }

    public static IEnumerable<Func<Exception>> NoTrap() => [() => new JSException("no element"), () => new JSDisconnectedException("gone")];

    [Test]
    [MethodDataSource(nameof(NoTrap))]
    public async Task A_Failing_Focus_Trap_Leaves_The_Question_Answerable(Exception fault)
    {
        using var rig = new Rig();
        rig.Module.SetupVoid("attachFocusTrap", _ => true).SetException(fault);

        var asked = await rig.AskAsync(c => c.ConfirmAsync("Delete?", "Delete"));
        await rig.PressOnDialogAsync("Escape");

        await Assert.That(await asked).IsFalse();
    }

    [Test]
    public async Task A_Dialog_Left_While_Its_Script_Loads_Holds_No_Focus_And_Raises_Nothing()
    {
        var held = new HeldImport(Viewport);
        using var rig = new Rig(held.Around);
        _ = await rig.AskAsync(c => c.ConfirmAsync("Delete?", "Delete"));

        await rig.Cut.InvokeAsync(async () => await rig.Cut.Instance.DisposeAsync());
        await rig.Cut.InvokeAsync(held.Arrive.SetResult);

        await Assert.That(rig.Ctx.Renderer.UnhandledException.IsCompleted).IsFalse();
        await Assert.That(rig.Module.Invocations["attachFocusTrap"]).IsEmpty();
    }

    [Test]
    public async Task A_Question_Goes_With_The_Page_That_Asked_It()
    {
        using var rig = new Rig();
        var (confirmations, chart) = (rig.Confirmations, rig.Chart);
        var navigation = rig.Ctx.Services.GetRequiredService<NavigationManager>();
        var asked = await rig.AskAsync(c => c.ChooseAsync("Restore?", ["Restore", "Discard"]));

        // The page's own query leaves it open.
        navigation.NavigateTo("map?focus=route:r1");
        await Assert.That(confirmations.IsPending).IsTrue();
        await Assert.That(chart.IsHeld).IsTrue();

        navigation.NavigateTo("resources");
        await Assert.That(await asked).IsNull();
        await Assert.That(confirmations.IsPending).IsFalse();
        await Assert.That(chart.IsHeld).IsFalse();
    }
}
