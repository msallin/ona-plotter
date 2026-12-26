using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the v2.0.0+ two-state anchor panel.
///
/// State A (Drop): no anchor active; only a Drop button + Close.
/// Tapping Drop fires <c>OnDrop</c> (no radius arg - step 2 carries
/// that).
///
/// State B (SetRadius): position pinned server-side; the helm picks
/// the radius. Pick-then-Set UX:
///   - Chip taps (numeric OR Auto) update the panel's internal pick
///     and fire <c>OnPreviewRadius(N)</c>. The parent uses that to
///     resize the on-map alarm ring as a visual preview - NO PUT.
///   - The Set button fires <c>OnSetRadius(effective)</c>; that's
///     where the parent does the PUT and closes the panel.
///   - SetRadius mode has NO Close button (helm exits without
///     committing by raising via the bottom-bar Anchor button).
///   - Auto chip + boat drift: when AutoPreviewRadius changes while
///     Auto is the pick, the panel re-emits OnPreviewRadius with the
///     new value - the on-map ring follows the boat in 5 m steps.
///
/// Pinning the contracts here so a future refactor that re-couples
/// the preview/commit pair (e.g. live-commit chips that also fire
/// PUT on tap) breaks the test, not the helm trying to anchor at
/// sundown.
/// </summary>
public class AnchorEditPanelTests
{
    private static IRenderedComponent<AnchorEditPanel> RenderDrop(
        Bunit.BunitContext ctx,
        bool busy = false,
        Action? onDrop = null,
        Action? onCancel = null,
        string suggestion = "")
    {
        return ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Mode, AnchorEditPanel.AnchorPanelMode.Drop)
            .Add(x => x.InitialRadiusMeters, 0)
            .Add(x => x.Busy, busy)
            .Add(x => x.SuggestionLabel, suggestion)
            .Add(x => x.OnDrop, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create(p, () => onDrop?.Invoke()))
            .Add(x => x.OnCancel, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create(p, () => onCancel?.Invoke())));
    }

    private static IRenderedComponent<AnchorEditPanel> RenderSetRadius(
        Bunit.BunitContext ctx,
        double initial = 30,
        bool busy = false,
        Action<double>? onPreviewRadius = null,
        Action<double>? onSetRadius = null,
        Action<AnchorEditPanel.AnchorSetCommit>? onSetCommit = null,
        Action? onCancel = null,
        string suggestion = "",
        int? autoPreview = null,
        string? autoBreakdown = null,
        double autoMargin = 5,
        bool initialPickIsAuto = false,
        bool canMove = false,
        bool moveActive = false,
        Action<bool>? onToggleMove = null,
        double chainLengthMeters = 0,
        Action<double>? onChainLengthChanged = null)
    {
        return ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Mode, AnchorEditPanel.AnchorPanelMode.SetRadius)
            .Add(x => x.InitialRadiusMeters, initial)
            .Add(x => x.InitialPickIsAuto, initialPickIsAuto)
            .Add(x => x.Busy, busy)
            .Add(x => x.SuggestionLabel, suggestion)
            .Add(x => x.AutoPreviewRadius, autoPreview)
            .Add(x => x.AutoBreakdown, autoBreakdown)
            .Add(x => x.AutoMarginMeters, autoMargin)
            .Add(x => x.CanMove, canMove)
            .Add(x => x.MoveActive, moveActive)
            .Add(x => x.ChainLengthMeters, chainLengthMeters)
            .Add(x => x.OnToggleMove, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<bool>(p, v => onToggleMove?.Invoke(v)))
            .Add(x => x.OnChainLengthChanged, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<double>(p, v => onChainLengthChanged?.Invoke(v)))
            .Add(x => x.OnPreviewRadius, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<double>(p, r => onPreviewRadius?.Invoke(r)))
            // Most existing tests only care about the radius value; surface
            // it as `onSetRadius` to keep their call sites unchanged. The
            // separate `onSetCommit` overload exposes the full payload
            // (radius + FromAuto flag) for the tests that pin the new
            // intent-tracking contract.
            .Add(x => x.OnSetRadius, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<AnchorEditPanel.AnchorSetCommit>(p, c =>
                {
                    onSetRadius?.Invoke(c.RadiusMeters);
                    onSetCommit?.Invoke(c);
                }))
            .Add(x => x.OnCancel, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create(p, () => onCancel?.Invoke())));
    }

    // ---- Drop mode ----

    [Test]
    public async Task DropMode_Renders_DropButton_NoChips()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderDrop(ctx);

        await Assert.That(cut.FindAll(".anchor-edit-drop").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".anchor-edit-chips").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".anchor-edit-set").Count).IsEqualTo(0);
    }

    [Test]
    public async Task DropButton_FiresOnDrop_NoArguments()
    {
        using var ctx = new Bunit.BunitContext();
        bool fired = false;
        var cut = RenderDrop(ctx, onDrop: () => fired = true);

        cut.Find(".anchor-edit-drop").Click();
        await Assert.That(fired).IsTrue();
    }

    [Test]
    public async Task DropMode_BusyDisablesButtons()
    {
        // While the PUT round-trip is in flight, both buttons disable
        // so a double-tap doesn't fire two PUTs.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderDrop(ctx, busy: true);

        var drop = cut.Find(".anchor-edit-drop");
        await Assert.That(drop.HasAttribute("disabled")).IsTrue();
        await Assert.That(drop.TextContent.Trim()).IsEqualTo("Dropping...");

        var close = cut.FindAll("button.map-btn")
            .First(b => b.TextContent.Trim() == "Close");
        await Assert.That(close.HasAttribute("disabled")).IsTrue();
    }

    [Test]
    public async Task DropMode_BusyGate_BlocksOnDropFiring()
    {
        // bUnit's .Click() ignores disabled, so the in-handler
        // `if (Busy) return;` gate is the real defence.
        using var ctx = new Bunit.BunitContext();
        bool fired = false;
        var cut = RenderDrop(ctx, busy: true, onDrop: () => fired = true);

        cut.Find(".anchor-edit-drop").Click();
        await Assert.That(fired).IsFalse();
    }

    [Test]
    public async Task DropMode_Close_FiresOnCancel()
    {
        using var ctx = new Bunit.BunitContext();
        bool fired = false;
        var cut = RenderDrop(ctx, onCancel: () => fired = true);

        cut.FindAll("button.map-btn")
            .First(b => b.TextContent.Trim() == "Close").Click();
        await Assert.That(fired).IsTrue();
    }

    [Test]
    public async Task DropMode_TitleReadsDropAnchor()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderDrop(ctx);
        await Assert.That(cut.Find(".anchor-edit-title").TextContent).IsEqualTo("Drop anchor");
    }

    // ---- SetRadius mode: layout ----

    [Test]
    public async Task SetRadiusMode_Renders_AutoChip_NumericChips_AndSetButton()
    {
        // Pick-then-Set: the row has 5 numeric chips + Auto, plus
        // a dedicated Set button. Pin so a regression that goes
        // back to live-commit (Set button gone) fails here.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx);

        await Assert.That(cut.FindAll(".anchor-edit-auto").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".anchor-edit-set").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".anchor-edit-drop").Count).IsEqualTo(0);

        var chips = cut.FindAll(".anchor-edit-chips .map-btn");
        await Assert.That(chips.Count).IsEqualTo(6);
    }

    [Test]
    public async Task SetRadiusMode_NoCloseButton()
    {
        // Field-study: "Cancel" / "Close" misled both sailors into
        // thinking the dropped pin would be aborted. SetRadius
        // mode has no escape button - helm raises via the Anchor
        // button if they don't want to set a radius.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx);

        var closeButtons = cut.FindAll("button.map-btn")
            .Where(b => b.TextContent.Trim() is "Close" or "Cancel")
            .ToList();
        await Assert.That(closeButtons.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SetRadiusMode_TitleReadsSetAlarmRadius()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx);
        await Assert.That(cut.Find(".anchor-edit-title").TextContent).IsEqualTo("Set alarm radius");
    }

    [Test]
    [Arguments(30, null, "30")]
    [Arguments(50, 47, "50")] // set by number: Auto's value does not matter
    public async Task SetRadiusMode_InitialRadius_LandsOnAPresetChip(double initial, int? autoPreview, string chip)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: initial, autoPreview: autoPreview);

        var actives = cut.FindAll(".anchor-edit-chips .map-btn.active");
        await Assert.That(actives.Count).IsEqualTo(1);
        await Assert.That(actives[0].TextContent).Contains(chip);
        await Assert.That(cut.Find(".anchor-edit-auto").ClassList.Contains("active")).IsFalse();
    }

    [Test]
    [Arguments(AnchorEditPanel.UnseededInitialRadius, null, false)]
    // Set through Auto at 47 m, adjusted later: its own chip is there, but the
    // choice was Auto.
    [Arguments(47, 47, true)]
    public async Task SetRadiusMode_AutoIsTheOnlyActiveChip(double initial, int? autoPreview, bool initialPickIsAuto)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: initial,
            autoPreview: autoPreview, initialPickIsAuto: initialPickIsAuto);

        await Assert.That(cut.Find(".anchor-edit-auto").ClassList.Contains("active")).IsTrue();
        var numericActives = cut.FindAll(".anchor-edit-chips .map-btn.active")
            .Where(b => !b.ClassList.Contains("anchor-edit-auto"))
            .ToList();
        await Assert.That(numericActives.Count).IsEqualTo(0);
    }

    // ---- SetRadius mode: chip taps fire preview, NOT commit ----

    [Test]
    public async Task SetRadiusMode_NumericChipTap_FiresOnPreviewRadius_NotOnSetRadius()
    {
        // Pick-then-Set core contract: a chip tap is a preview, not
        // a commit. OnPreviewRadius fires with the picked value;
        // OnSetRadius stays silent until the explicit Set tap.
        // (The initial-mount preview emit is verified separately in
        // SetRadiusMode_AutoPreviewChange_RefiresPreview_WhenAutoIsPicked
        // and InitialRadiusMeters seeding tests; here we render with
        // Unseeded + null AutoPreviewRadius so no initial emit fires
        // and the chip click is the only preview event.)
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var commits = new List<double>();
        var cut = RenderSetRadius(ctx,
            initial: AnchorEditPanel.UnseededInitialRadius,
            autoPreview: null,
            onPreviewRadius: r => preview.Add(r),
            onSetRadius: r => commits.Add(r));

        cut.FindAll(".anchor-edit-chips .map-btn")
            .First(b => b.TextContent.Contains("75") && !b.ClassList.Contains("anchor-edit-auto"))
            .Click();

        await Assert.That(preview).IsEquivalentTo(new double[] { 75 });
        await Assert.That(commits).IsEmpty();
    }

    [Test]
    public async Task SetRadiusMode_AutoChipTap_NoPreview_DoesNotFire()
    {
        // Auto picked + AutoPreviewRadius=null (no GPS, no anchor
        // delta). Tap is panel-internal only; OnPreviewRadius stays
        // silent because there's nothing to preview. The chip face
        // remains plain "Auto" and Set stays disabled.
        // (initial=Unseeded keeps Auto active from the start so
        // there's no initial-mount emit either.)
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var cut = RenderSetRadius(ctx,
            initial: AnchorEditPanel.UnseededInitialRadius,
            autoPreview: null,
            onPreviewRadius: r => preview.Add(r));

        cut.Find(".anchor-edit-auto").Click();

        await Assert.That(preview).IsEmpty();
    }

    [Test]
    public async Task SetRadiusMode_NumericThenAuto_PreviewSwitchesToAutoValue()
    {
        // Helm picks 75, then switches to Auto. Preview should follow
        // the active pick: 75 -> AutoPreviewRadius. Pin so a refactor
        // that caches the last numeric value across an Auto pick
        // (and thereby ships the wrong preview) breaks the test.
        // (initial=Unseeded with autoPreview=47 fires preview(47) on
        // mount; the click sequence then adds 75 and 47.)
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var cut = RenderSetRadius(ctx,
            initial: AnchorEditPanel.UnseededInitialRadius,
            autoPreview: 47,
            onPreviewRadius: r => preview.Add(r));

        cut.FindAll(".anchor-edit-chips .map-btn")
            .First(b => b.TextContent.Contains("75") && !b.ClassList.Contains("anchor-edit-auto"))
            .Click();
        cut.Find(".anchor-edit-auto").Click();

        await Assert.That(preview).IsEquivalentTo(new double[] { 47, 75, 47 });
    }

    // ---- SetRadius mode: Set commits ----

    [Test]
    public async Task SetRadiusMode_Set_NoEffective_DoesNotFire()
    {
        // Auto picked (default) AND no AutoPreviewRadius landed yet
        // -> Set is disabled and the in-handler guard suppresses
        // any attempted commit. Pin: Set tap with nothing to commit
        // is a no-op rather than a PUT of zero / null.
        using var ctx = new Bunit.BunitContext();
        var commits = new List<double>();
        var cut = RenderSetRadius(ctx,
            initial: AnchorEditPanel.UnseededInitialRadius,
            autoPreview: null,
            onSetRadius: r => commits.Add(r));

        var setBtn = cut.Find(".anchor-edit-set");
        await Assert.That(setBtn.HasAttribute("disabled")).IsTrue();
        setBtn.Click();
        await Assert.That(commits).IsEmpty();
    }

    [Test]
    public async Task SetRadiusMode_Set_Busy_DoesNotFire()
    {
        // bUnit's .Click() ignores disabled; the in-handler Busy
        // guard is what actually stops the second PUT mid-flight.
        using var ctx = new Bunit.BunitContext();
        var commits = new List<double>();
        var cut = RenderSetRadius(ctx, initial: 50, busy: true,
            onSetRadius: r => commits.Add(r));

        cut.Find(".anchor-edit-set").Click();

        await Assert.That(commits).IsEmpty();
    }

    [Test]
    public async Task SetRadiusMode_Busy_DisablesEverything()
    {
        // While a PUT is in flight: every chip + Set disabled.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, busy: true);

        foreach (var chip in cut.FindAll(".anchor-edit-chips .map-btn"))
        {
            await Assert.That(chip.HasAttribute("disabled")).IsTrue();
        }
        await Assert.That(cut.Find(".anchor-edit-set").HasAttribute("disabled")).IsTrue();
    }

    [Test]
    public async Task SetRadiusMode_Busy_BlocksChipPreviewToo()
    {
        // The Busy gate also covers the preview path - a preview
        // PUT would race the in-flight Set PUT and confuse the helm
        // about which value committed.
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var cut = RenderSetRadius(ctx, initial: 30, busy: true,
            autoPreview: 47,
            onPreviewRadius: r => preview.Add(r));

        cut.Find(".anchor-edit-auto").Click();
        cut.FindAll(".anchor-edit-chips .map-btn")
            .First(b => b.TextContent.Contains("75") && !b.ClassList.Contains("anchor-edit-auto"))
            .Click();

        await Assert.That(preview).IsEmpty();
    }

    // ---- SetRadius mode: live Auto-preview tracking (boat drift) ----

    [Test]
    public async Task SetRadiusMode_AutoPreviewChange_RefiresPreview_WhenAutoIsPicked()
    {
        // Boat drifts; parent recomputes AutoRadiusPreview() each
        // tick. As long as Auto is the active pick, the panel must
        // re-emit OnPreviewRadius with the new value so the on-map
        // ring follows. This is the "Auto means whatever Auto says
        // right now" contract.
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var cut = ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Mode, AnchorEditPanel.AnchorPanelMode.SetRadius)
            .Add(x => x.InitialRadiusMeters, AnchorEditPanel.UnseededInitialRadius)
            .Add(x => x.AutoPreviewRadius, 30)
            .Add(x => x.OnPreviewRadius, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<double>(this, r => preview.Add(r))));

        // Initial render fires preview(30).
        await Assert.That(preview).IsEquivalentTo(new double[] { 30 });

        // Boat drifts: parent passes new AutoPreviewRadius.
        cut.Render(p => p.Add(x => x.AutoPreviewRadius, 35));
        await Assert.That(preview).IsEquivalentTo(new double[] { 30, 35 });

        // Drifts again.
        cut.Render(p => p.Add(x => x.AutoPreviewRadius, 40));
        await Assert.That(preview).IsEquivalentTo(new double[] { 30, 35, 40 });
    }

    [Test]
    public async Task SetRadiusMode_AutoPreviewChange_DoesNotFire_WhenNumericIsPicked()
    {
        // Helm picked 75; AutoPreviewRadius then changes. The on-
        // map ring should stay at 75 (the helm's pick), not jump
        // to the new Auto value. Numeric pick is a sticky decision.
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var cut = ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Mode, AnchorEditPanel.AnchorPanelMode.SetRadius)
            .Add(x => x.InitialRadiusMeters, AnchorEditPanel.UnseededInitialRadius)
            .Add(x => x.AutoPreviewRadius, 30)
            .Add(x => x.OnPreviewRadius, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<double>(this, r => preview.Add(r))));

        // Helm picks 75.
        cut.FindAll(".anchor-edit-chips .map-btn")
            .First(b => b.TextContent.Contains("75") && !b.ClassList.Contains("anchor-edit-auto"))
            .Click();
        await Assert.That(preview[^1]).IsEqualTo(75);
        int firesAfterPick = preview.Count;

        // Boat drifts - AutoPreviewRadius bumps but should NOT
        // re-fire because numeric is the pick.
        cut.Render(p => p.Add(x => x.AutoPreviewRadius, 35));
        cut.Render(p => p.Add(x => x.AutoPreviewRadius, 40));

        await Assert.That(preview.Count).IsEqualTo(firesAfterPick);
    }

    [Test]
    public async Task SetRadiusMode_SamePreviewValue_DoesNotDoubleFire()
    {
        // OnParametersSet runs on every render; we must not fire
        // the same preview value twice in a row (parent's render
        // could trigger our re-render → loop). Pin: AutoPreviewRadius
        // unchanged across re-render = no extra fire.
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var cut = ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Mode, AnchorEditPanel.AnchorPanelMode.SetRadius)
            .Add(x => x.InitialRadiusMeters, AnchorEditPanel.UnseededInitialRadius)
            .Add(x => x.AutoPreviewRadius, 30)
            .Add(x => x.OnPreviewRadius, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<double>(this, r => preview.Add(r))));

        await Assert.That(preview).IsEquivalentTo(new double[] { 30 });

        // Same value pushed again - e.g., parent re-rendered for
        // an unrelated reason.
        cut.Render(p => p.Add(x => x.SuggestionLabel, "5x 6m depth"));

        await Assert.That(preview).IsEquivalentTo(new double[] { 30 });
    }

    // ---- SetRadius mode: chip face rendering ----

    [Test]
    public async Task SetRadiusMode_AutoChip_RendersPlainAuto_WhenNoPreview()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, autoPreview: null);

        await Assert.That(cut.Find(".anchor-edit-auto").TextContent.Trim())
            .IsEqualTo("Auto");
    }

    [Test]
    public async Task SetRadiusMode_AutoChip_RendersPreviewedRadius_WhenSet()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, autoPreview: 47);

        var auto = cut.Find(".anchor-edit-auto");
        await Assert.That(auto.TextContent).Contains("Auto:");
        await Assert.That(auto.TextContent).Contains("47");
    }

    [Test]
    public async Task SetRadiusMode_AutoChip_TooltipIncludesParentBreakdown()
    {
        // Pin the new tooltip shape: when the parent passes the live
        // breakdown alongside the rounded preview, the chip's title
        // surfaces both so a long-press reveals the formula -- helm
        // can sanity-check "47 m = swing 38 + tide 4 + 5 margin"
        // without opening Settings or scrolling the eyebrow text.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx,
            initial: 30,
            autoPreview: 47,
            autoBreakdown: "swing 38 m + tide drop 4 m + 5 m margin");

        var title = cut.Find(".anchor-edit-auto").GetAttribute("title")!;
        await Assert.That(title).Contains("47");
        await Assert.That(title).Contains("swing 38 m");
        await Assert.That(title).Contains("tide drop 4 m");
        await Assert.That(title).Contains("5 m margin");
    }

    [Test]
    public async Task SetRadiusMode_AutoChip_TooltipFallsBackWhenNoBreakdown()
    {
        // Pre-load race: AutoPreviewRadius lands before AutoBreakdown
        // (or the parent simply doesn't compute the breakdown for this
        // path). Tooltip still surfaces the rounded value so the helm
        // gets the same number on the chip face and on hover.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, autoPreview: 47, autoBreakdown: null);

        var title = cut.Find(".anchor-edit-auto").GetAttribute("title")!;
        await Assert.That(title).Contains("47");
    }

    [Test]
    public async Task SetRadiusMode_AutoChip_TooltipExplainsFormula_WhenNoPreview()
    {
        // No anchor pin / no GPS -> no preview -> chip face is plain
        // "Auto" and the tooltip describes the formula in words so the
        // helm understands what Auto would do once the inputs land.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, autoPreview: null, autoBreakdown: null);

        var title = cut.Find(".anchor-edit-auto").GetAttribute("title")!;
        await Assert.That(title).IsEqualTo("Auto = swing + tide drop + 5 m margin (waiting for anchor pin / GPS)");
    }

    [Test]
    public async Task SetRadiusMode_AutoChip_LivePreviewUpdatesOnReRender()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, autoPreview: 40);

        await Assert.That(cut.Find(".anchor-edit-auto").TextContent).Contains("40");

        cut.Render(p => p.Add(x => x.AutoPreviewRadius, 55));

        await Assert.That(cut.Find(".anchor-edit-auto").TextContent).Contains("55");
        await Assert.That(cut.Find(".anchor-edit-auto").TextContent).DoesNotContain("40");
    }

    // ---- Mode switching ----

    [Test]
    public async Task ModeSwitch_DropToSetRadius_RendersChipRowAndSet()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Mode, AnchorEditPanel.AnchorPanelMode.Drop)
            .Add(x => x.InitialRadiusMeters, 30));

        await Assert.That(cut.FindAll(".anchor-edit-chips").Count).IsEqualTo(0);

        cut.Render(p => p
            .Add(x => x.Mode, AnchorEditPanel.AnchorPanelMode.SetRadius));

        await Assert.That(cut.FindAll(".anchor-edit-chips").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".anchor-edit-set").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".anchor-edit-drop").Count).IsEqualTo(0);
    }

    // ---- Suggestion label ----

    [Test]
    public async Task SuggestionLabel_RendersWhenProvided()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, suggestion: "5x 6.0 m depth");
        await Assert.That(cut.FindAll(".anchor-edit-sub").Count).IsEqualTo(1);
        await Assert.That(cut.Find(".anchor-edit-sub").TextContent).IsEqualTo("5x 6.0 m depth");
    }

    [Test]
    public async Task SuggestionLabel_Empty_HidesSubline()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, suggestion: "");
        await Assert.That(cut.FindAll(".anchor-edit-sub").Count).IsEqualTo(0);
    }

    // ---- Auto-intent carry-forward (Adjust reopen) ----

    [Test]
    public async Task SetRadiusMode_Set_FromAuto_CommitPayloadCarriesFromAutoTrue()
    {
        // Set tap with Auto picked emits FromAuto=true so the parent
        // can stash intent for the next Adjust open.
        using var ctx = new Bunit.BunitContext();
        var commits = new List<AnchorEditPanel.AnchorSetCommit>();
        var cut = RenderSetRadius(ctx,
            initial: AnchorEditPanel.UnseededInitialRadius,
            autoPreview: 47,
            onSetCommit: c => commits.Add(c));

        cut.Find(".anchor-edit-set").Click();

        await Assert.That(commits.Count).IsEqualTo(1);
        await Assert.That(commits[0].RadiusMeters).IsEqualTo(47);
        await Assert.That(commits[0].FromAuto).IsTrue();
    }

    [Test]
    public async Task SetRadiusMode_Set_FromNumericChip_CommitPayloadCarriesFromAutoFalse()
    {
        // Set tap with a numeric chip picked emits FromAuto=false.
        // The matching contract to the Auto case so the parent's
        // intent tracker can't drift.
        using var ctx = new Bunit.BunitContext();
        var commits = new List<AnchorEditPanel.AnchorSetCommit>();
        var cut = RenderSetRadius(ctx,
            initial: AnchorEditPanel.UnseededInitialRadius,
            autoPreview: 47,
            onSetCommit: c => commits.Add(c));

        cut.FindAll(".anchor-edit-chips .map-btn")
            .First(b => b.TextContent.Contains("75") && !b.ClassList.Contains("anchor-edit-auto"))
            .Click();
        cut.Find(".anchor-edit-set").Click();

        await Assert.That(commits.Count).IsEqualTo(1);
        await Assert.That(commits[0].RadiusMeters).IsEqualTo(75);
        await Assert.That(commits[0].FromAuto).IsFalse();
    }

    // ---- Move (manual reposition) ----

    [Test]
    public async Task SetRadiusMode_MoveButton_HiddenWhenCannotMove()
    {
        // No on-map anchor to grab -> no Move affordance (a button
        // that does nothing is worse than no button).
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, canMove: false);

        await Assert.That(cut.FindAll(".anchor-edit-move").Count).IsEqualTo(0);
    }

    [Test]
    public async Task SetRadiusMode_MoveButton_RendersWhenCanMove()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, canMove: true);

        var move = cut.FindAll(".anchor-edit-move");
        await Assert.That(move.Count).IsEqualTo(1);
        await Assert.That(move[0].TextContent.Trim()).IsEqualTo("Move");
        await Assert.That(move[0].GetAttribute("aria-pressed")).IsEqualTo("false");
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task SetRadiusMode_MoveButton_Tap_AsksForTheOtherState(bool active, bool requested)
    {
        using var ctx = new Bunit.BunitContext();
        var toggles = new List<bool>();
        var cut = RenderSetRadius(ctx, initial: 30, canMove: true,
            moveActive: active, onToggleMove: v => toggles.Add(v));

        cut.Find(".anchor-edit-move").Click();

        await Assert.That(toggles).IsEquivalentTo([requested]);
    }

    [Test]
    public async Task SetRadiusMode_MoveActive_RendersPressedAndDragHint()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, canMove: true, moveActive: true);

        var move = cut.Find(".anchor-edit-move");
        await Assert.That(move.ClassList.Contains("active")).IsTrue();
        await Assert.That(move.GetAttribute("aria-pressed")).IsEqualTo("true");
        await Assert.That(move.TextContent.Trim()).IsEqualTo("Moving");

        // Drag instruction replaces the suggestion sub-line while moving.
        await Assert.That(cut.FindAll(".anchor-edit-moving").Count).IsEqualTo(1);
    }

    [Test]
    public async Task SetRadiusMode_MoveButton_Busy_DoesNotToggle()
    {
        // In-flight PUT: the in-handler Busy guard blocks a move
        // toggle so it can't race the commit.
        using var ctx = new Bunit.BunitContext();
        var toggles = new List<bool>();
        var cut = RenderSetRadius(ctx, initial: 30, canMove: true, busy: true,
            onToggleMove: v => toggles.Add(v));

        cut.Find(".anchor-edit-move").Click();

        await Assert.That(toggles).IsEmpty();
    }

    // ---- Chain / rode length input ----

    [Test]
    public async Task SetRadiusMode_ChainInput_ShowsValueWhenSet_BlankWhenZero()
    {
        using var ctx = new Bunit.BunitContext();

        var withChain = RenderSetRadius(ctx, initial: 30, chainLengthMeters: 40);
        await Assert.That(withChain.Find(".anchor-edit-chain-input").GetAttribute("value"))
            .IsEqualTo("40");

        var noChain = RenderSetRadius(ctx, initial: 30, chainLengthMeters: 0);
        await Assert.That(noChain.Find(".anchor-edit-chain-input").GetAttribute("value"))
            .IsEqualTo("");
    }

    [Test]
    public async Task SetRadiusMode_ChainInput_PlaceholderIsEnDash()
    {
        // Razor does not decode entities in attribute values, so the
        // placeholder must hold the character itself, not "&ndash;".
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30);

        await Assert.That(cut.Find(".anchor-edit-chain-input").GetAttribute("placeholder"))
            .IsEqualTo("–");
    }

    [Test]
    public async Task SetRadiusMode_ChainInput_Change_FiresParsedValue()
    {
        using var ctx = new Bunit.BunitContext();
        var changes = new List<double>();
        var cut = RenderSetRadius(ctx, initial: 30, onChainLengthChanged: v => changes.Add(v));

        cut.Find(".anchor-edit-chain-input").Change("45");

        await Assert.That(changes).IsEquivalentTo(new double[] { 45 });
    }

    [Test]
    public async Task SetRadiusMode_ChainInput_Emptied_FiresZero_WhatIsNoNumberKeepsTheLength()
    {
        // An empty field is "not entered"; a slip must not take the
        // chain out of the Auto radius.
        using var ctx = new Bunit.BunitContext();
        var changes = new List<double>();
        var cut = RenderSetRadius(ctx, initial: 30, chainLengthMeters: 40,
            onChainLengthChanged: v => changes.Add(v));

        cut.Find(".anchor-edit-chain-input").Change("40x");
        cut.Find(".anchor-edit-chain-input").Change("");
        await Assert.That(changes).IsEquivalentTo(new double[] { 0 });
    }

    [Test]
    public async Task SetRadiusMode_ChainInput_Busy_Disabled()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, busy: true);

        await Assert.That(cut.Find(".anchor-edit-chain-input").HasAttribute("disabled")).IsTrue();
    }

    [Test]
    public async Task DropMode_NoChainInput()
    {
        // Chain entry only makes sense once the radius decision is in
        // play; Drop mode stays minimal.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderDrop(ctx);

        await Assert.That(cut.FindAll(".anchor-edit-chain-input").Count).IsEqualTo(0);
    }

    // ---- External InitialRadiusMeters changes (server delta echo) ----

    [Test]
    public async Task SetRadiusMode_InitialChange_ReSeedsActiveChip()
    {
        // Helm picks via the Anchor button -> panel opens with the
        // current MaxRadius as InitialRadiusMeters. After Set, the
        // parent re-renders with a fresh InitialRadiusMeters from
        // the server delta. The active chip should track that.
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Mode, AnchorEditPanel.AnchorPanelMode.SetRadius)
            .Add(x => x.InitialRadiusMeters, 30));

        var actives = cut.FindAll(".anchor-edit-chips .map-btn.active");
        await Assert.That(actives.Count).IsEqualTo(1);
        await Assert.That(actives[0].TextContent).Contains("30");

        // Server delta arrives, parent passes the new radius down.
        cut.Render(p => p.Add(x => x.InitialRadiusMeters, 75));

        actives = cut.FindAll(".anchor-edit-chips .map-btn.active");
        await Assert.That(actives.Count).IsEqualTo(1);
        await Assert.That(actives[0].TextContent).Contains("75");
    }

    [Test]
    public async Task InFeet_TheChipsAreRoundInFeet_AndSentInMetresToTheLastDigit()
    {
        using var ctx = new Bunit.BunitContext();
        ctx.ShowIn(UnitSystem.NauticalImperialUs);
        var sent = new List<double>();
        var cut = RenderSetRadius(ctx, initial: 30.48, autoPreview: 45, chainLengthMeters: 45.72, onSetRadius: r => sent.Add(r));
        await Assert.That(cut.FindAll(".anchor-edit-chips button").Select(b => b.TextContent.Trim()))
            .IsEquivalentTo(["Auto:\u00A0148ft", "75ft", "100ft", "150ft", "250ft", "350ft"],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(cut.Find(".anchor-edit-chain-input").GetAttribute("value")).IsEqualTo("150");

        foreach (int chip in Enumerable.Range(1, 5))
        {
            cut.FindAll(".anchor-edit-chips button")[chip].Click();
            cut.Find(".anchor-edit-set").Click();
        }
        await Assert.That(sent).IsEquivalentTo(new[] { 75, 100, 150, 250, 350 }.Select(ft => ft * 0.3048),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(30.48, "100")] // as this chip set it
    [Arguments(30.479999, "100")] // the server's rounding
    public async Task InFeet_ARadiusOfAChipIsThatChip(double initial, string chip)
    {
        using var ctx = new Bunit.BunitContext();
        ctx.ShowIn(UnitSystem.NauticalImperialUs);
        var cut = RenderSetRadius(ctx, initial: initial);
        await Assert.That(ActiveChip(cut)).IsEqualTo(chip + "ft");
        await Assert.That(Chips(cut)).Count().IsEqualTo(6);
    }

    private static string[] Chips(IRenderedComponent<AnchorEditPanel> cut) =>
        [.. cut.FindAll(".anchor-edit-chips button").Select(b => b.TextContent.Trim())];

    private static string ActiveChip(IRenderedComponent<AnchorEditPanel> cut) =>
        cut.FindAll(".anchor-edit-chips .map-btn.active").Single().TextContent.Trim();

    [Test]
    [Arguments(60, false, new[] { "Auto", "20m", "30m", "50m", "60m", "75m", "100m" }, "60m")]
    [Arguments(12.345, false, new[] { "Auto", "12m", "20m", "30m", "50m", "75m", "100m" }, "12m")]
    [Arguments(150, false, new[] { "Auto", "20m", "30m", "50m", "75m", "100m", "150m" }, "150m")]
    [Arguments(50.5, false, new[] { "Auto", "20m", "30m", "50m", "75m", "100m" }, "50m")] // reads as one
    [Arguments(0.4, false, new[] { "Auto", "0.4m", "20m", "30m", "50m", "75m", "100m" }, "0.4m")]
    [Arguments(2.5, true, new[] { "Auto", "8.2ft", "75ft", "100ft", "150ft", "250ft", "350ft" }, "8.2ft")]
    [Arguments(50, true, new[] { "Auto", "75ft", "100ft", "150ft", "164ft", "250ft", "350ft" }, "164ft")]
    public async Task ARadiusThatIsNoneOfTheChips_HasItsOwn_AndSetSendsItAsItWas(
        double radius, bool isInFeet, string[] chips, string active)
    {
        using var ctx = new Bunit.BunitContext();
        if (isInFeet) ctx.ShowIn(UnitSystem.NauticalImperialUs);
        var sent = new List<double>();
        var cut = RenderSetRadius(ctx, initial: radius, onSetRadius: r => sent.Add(r));
        await Assert.That(Chips(cut)).IsEquivalentTo(chips, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ActiveChip(cut)).IsEqualTo(active);

        cut.Find(".anchor-edit-set").Click();
        // Another chip, and back.
        cut.FindAll(".anchor-edit-chips button")[^1].Click();
        cut.FindAll(".anchor-edit-chips button").Single(b => b.TextContent.Trim() == active).Click();
        cut.Find(".anchor-edit-set").Click();
        await Assert.That(sent).IsEquivalentTo(new[] { radius, radius });
    }

    [Test]
    [Arguments(null, new[] { "Auto", "20m", "30m", "50m", "65m", "75m", "100m" }, "65m", 65)] // follows
    [Arguments("60m", new[] { "Auto", "20m", "30m", "50m", "60m", "65m", "75m", "100m" }, "60m", 60.25)] // the anchor's own then
    [Arguments("75m", new[] { "Auto", "20m", "30m", "50m", "65m", "75m", "100m" }, "75m", 75)]
    [Arguments("Auto", new[] { "Auto:\u00A045m", "20m", "30m", "50m", "65m", "75m", "100m" }, "Auto:\u00A045m", 45)]
    public async Task ARadiusThatChangesOnTheServer_MovesItsChip_ButNeverWhatTheHelmTapped(
        string? tapped, string[] chips, string active, double set)
    {
        using var ctx = new Bunit.BunitContext();
        double? sent = null;
        var cut = RenderSetRadius(ctx, initial: 60.25, autoPreview: tapped == "Auto" ? 45 : null, onSetRadius: r => sent = r);
        if (tapped is not null) cut.FindAll(".anchor-edit-chips button").Single(b => b.TextContent.Trim().StartsWith(tapped)).Click();

        cut.Render(p => p.Add(x => x.InitialRadiusMeters, 65));

        await Assert.That(Chips(cut)).IsEquivalentTo(chips, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ActiveChip(cut)).IsEqualTo(active);
        cut.Find(".anchor-edit-set").Click();
        await Assert.That(sent).IsEqualTo(set);
    }

    [Test]
    public async Task UnitsThatChangeWhileThePanelIsOpen_LeaveThePick()
    {
        using var ctx = new Bunit.BunitContext();
        var units = ctx.ShowIn(UnitSystem.NauticalMetric);
        var sent = new List<double>();
        var cut = RenderSetRadius(ctx, initial: 50, onSetRadius: r => sent.Add(r));
        units.Set(UnitSystem.NauticalImperialUs);
        await Assert.That(cut.Find(".anchor-edit-set").GetAttribute("title")).IsEqualTo("Set alarm radius to 164 ft");
        await Assert.That(ActiveChip(cut)).IsEqualTo("164ft");
        cut.Find(".anchor-edit-set").Click();
        await Assert.That(sent.Single()).IsEqualTo(50);
    }
}
