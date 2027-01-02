using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The anchor panel's two layouts: a drop without a radius, and the radius,
/// where a chip only previews and Set alone sends.
/// </summary>
public class AnchorEditPanelTests
{
    private static AngleSharp.Dom.IElement CloseButton(IRenderedComponent<AnchorEditPanel> cut) =>
        cut.FindAll("button.map-btn").First(b => b.TextContent.Trim() == "Close");

    private static AngleSharp.Dom.IElement NumericChip(IRenderedComponent<AnchorEditPanel> cut, string radius) =>
        cut.FindAll(".anchor-edit-chips .map-btn:not(.anchor-edit-auto)").First(b => b.TextContent.Contains(radius));

    private static IRenderedComponent<AnchorEditPanel> RenderDrop(
        Bunit.BunitContext ctx,
        bool busy = false,
        Action? onDrop = null,
        Action? onCancel = null,
        string suggestion = "")
    {
        return ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Step, AnchorPanelStep.Drop)
            .Add(x => x.Busy, busy)
            .Add(x => x.SuggestionLabel, suggestion)
            .Add(x => x.OnDrop, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create(p, () => onDrop?.Invoke()))
            .Add(x => x.OnCancel, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create(p, () => onCancel?.Invoke())));
    }

    private static IRenderedComponent<AnchorEditPanel> RenderSetRadius(
        Bunit.BunitContext ctx,
        double? initial = 30,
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
            .Add(x => x.Step, AnchorPanelStep.Adjust)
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
    public async Task Close_Comes_Before_The_Action()
    {
        using var ctx = new Bunit.BunitContext();
        static string Buttons(IRenderedComponent<AnchorEditPanel> cut) => string.Join("|",
            cut.FindAll(".anchor-edit-bar > button").Select(b => b.TextContent.Trim()));

        await Assert.That(Buttons(RenderDrop(ctx))).IsEqualTo("Close|Drop");
        var radius = RenderSetRadius(ctx, canMove: true);
        radius.Render(p => p.Add(x => x.ShowCloseButton, true));
        await Assert.That(Buttons(radius)).IsEqualTo("Close|Move|Set");
    }

    [Test]
    public async Task DropMode_ShowsOnlyDropAndClose_AndReportsTheTaps()
    {
        using var ctx = new Bunit.BunitContext();
        int drops = 0, cancels = 0;
        var cut = RenderDrop(ctx, onDrop: () => drops++, onCancel: () => cancels++);

        await Assert.That(cut.Find(".anchor-edit-title").TextContent).IsEqualTo("Drop anchor");
        await Assert.That(cut.FindAll(".anchor-edit-chips, .anchor-edit-set, .anchor-edit-chain-input")).IsEmpty();

        cut.Find(".anchor-edit-drop").Click();
        CloseButton(cut).Click();

        await Assert.That(drops).IsEqualTo(1);
        await Assert.That(cancels).IsEqualTo(1);
    }

    [Test]
    public async Task DropMode_Busy_DisablesTheButtons_AndReportsNothing()
    {
        // bUnit clicks a disabled button too, so this covers the handlers' own guard.
        using var ctx = new Bunit.BunitContext();
        int taps = 0;
        var cut = RenderDrop(ctx, busy: true, onDrop: () => taps++, onCancel: () => taps++);

        var drop = cut.Find(".anchor-edit-drop");
        await Assert.That(drop.HasAttribute("disabled")).IsTrue();
        await Assert.That(drop.TextContent.Trim()).IsEqualTo("Dropping...");
        await Assert.That(CloseButton(cut).HasAttribute("disabled")).IsTrue();

        drop.Click();
        CloseButton(cut).Click();

        await Assert.That(taps).IsEqualTo(0);
    }

    // ---- SetRadius mode: layout ----

    [Test]
    public async Task AfterTheDrop_ThePanelOffersAutoFiveRadiiAndSet_WithNoCloseButton()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Step, AnchorPanelStep.Drop)
            .Add(x => x.InitialRadiusMeters, 30));

        cut.Render(p => p.Add(x => x.Step, AnchorPanelStep.Adjust));

        await Assert.That(cut.Find(".anchor-edit-title").TextContent).IsEqualTo("Set alarm radius");
        await Assert.That(cut.FindAll(".anchor-edit-chips .map-btn").Count).IsEqualTo(6);
        await Assert.That(cut.FindAll(".anchor-edit-auto").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".anchor-edit-set").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".anchor-edit-drop")).IsEmpty();
        // After a drop a "Close" reads as if it took the anchor back.
        await Assert.That(cut.FindAll("button.map-btn")
            .Where(b => b.TextContent.Trim() is "Close" or "Cancel")).IsEmpty();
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
    [Arguments(null, null, false)]
    // Set through Auto at 47 m, adjusted later: its own chip is there, but the
    // choice was Auto.
    [Arguments(47, 47, true)]
    public async Task SetRadiusMode_AutoIsTheOnlyActiveChip(double? initial, int? autoPreview, bool initialPickIsAuto)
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

    // ---- SetRadius mode: chip taps only preview ----

    [Test]
    public async Task SetRadiusMode_NumericChipTap_PreviewsAndDoesNotSet()
    {
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var commits = new List<double>();
        var cut = RenderSetRadius(ctx,
            initial: null,
            onPreviewRadius: preview.Add,
            onSetRadius: commits.Add);

        NumericChip(cut, "75").Click();

        await Assert.That(preview).IsEquivalentTo(new double[] { 75 });
        await Assert.That(commits).IsEmpty();
    }

    [Test]
    public async Task SetRadiusMode_AutoWithNothingPreviewed_PreviewsAndSetsNothing()
    {
        using var ctx = new Bunit.BunitContext();
        var sent = new List<double>();
        var cut = RenderSetRadius(ctx,
            initial: null,
            onPreviewRadius: sent.Add,
            onSetRadius: sent.Add);

        cut.Find(".anchor-edit-auto").Click();
        var set = cut.Find(".anchor-edit-set");
        await Assert.That(set.HasAttribute("disabled")).IsTrue();
        set.Click();

        await Assert.That(sent).IsEmpty();
    }

    [Test]
    public async Task SetRadiusMode_NumericThenAuto_PreviewSwitchesToAutoValue()
    {
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var cut = RenderSetRadius(ctx,
            initial: null,
            autoPreview: 47,
            onPreviewRadius: preview.Add);

        NumericChip(cut, "75").Click();
        cut.Find(".anchor-edit-auto").Click();

        // The first is Auto's own, sent as the panel opens.
        await Assert.That(preview).IsEquivalentTo(new double[] { 47, 75, 47 });
    }

    // ---- SetRadius mode: Set commits ----

    [Test]
    public async Task SetRadiusMode_Busy_DisablesTheControls_AndReportsNothing()
    {
        // bUnit clicks a disabled button too, so this covers the handlers' own guard.
        using var ctx = new Bunit.BunitContext();
        int taps = 0;
        var cut = RenderSetRadius(ctx, initial: 30, busy: true, autoPreview: 47, canMove: true,
            onPreviewRadius: _ => taps++, onSetRadius: _ => taps++, onToggleMove: _ => taps++);

        foreach (var control in cut.FindAll(".anchor-edit-chips .map-btn, .anchor-edit-set, .anchor-edit-chain-input"))
        {
            await Assert.That(control.HasAttribute("disabled")).IsTrue();
        }

        cut.Find(".anchor-edit-auto").Click();
        NumericChip(cut, "75").Click();
        cut.Find(".anchor-edit-set").Click();
        cut.Find(".anchor-edit-move").Click();

        await Assert.That(taps).IsEqualTo(0);
    }

    // ---- SetRadius mode: live Auto-preview tracking (boat drift) ----

    [Test]
    public async Task SetRadiusMode_AutoPreviewChange_RefiresPreview_WhenAutoIsPicked()
    {
        // The on-map ring follows Auto as the boat drifts.
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var cut = ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Step, AnchorPanelStep.Adjust)
            .Add(x => x.AutoPreviewRadius, 30)
            .Add(x => x.OnPreviewRadius, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<double>(this, r => preview.Add(r))));

        await Assert.That(preview).IsEquivalentTo(new double[] { 30 });

        cut.Render(p => p.Add(x => x.AutoPreviewRadius, 35));
        await Assert.That(preview).IsEquivalentTo(new double[] { 30, 35 });

        cut.Render(p => p.Add(x => x.AutoPreviewRadius, 40));
        await Assert.That(preview).IsEquivalentTo(new double[] { 30, 35, 40 });
    }

    [Test]
    public async Task SetRadiusMode_AutoPreviewChange_DoesNotFire_WhenNumericIsPicked()
    {
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var cut = ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Step, AnchorPanelStep.Adjust)
            .Add(x => x.AutoPreviewRadius, 30)
            .Add(x => x.OnPreviewRadius, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<double>(this, r => preview.Add(r))));

        cut.FindAll(".anchor-edit-chips .map-btn")
            .First(b => b.TextContent.Contains("75") && !b.ClassList.Contains("anchor-edit-auto"))
            .Click();
        await Assert.That(preview[^1]).IsEqualTo(75);
        int firesAfterPick = preview.Count;

        cut.Render(p => p.Add(x => x.AutoPreviewRadius, 35));
        cut.Render(p => p.Add(x => x.AutoPreviewRadius, 40));

        await Assert.That(preview.Count).IsEqualTo(firesAfterPick);
    }

    [Test]
    public async Task SetRadiusMode_SamePreviewValue_DoesNotDoubleFire()
    {
        // Sending it again could loop with the parent's render.
        using var ctx = new Bunit.BunitContext();
        var preview = new List<double>();
        var cut = ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Step, AnchorPanelStep.Adjust)
            .Add(x => x.AutoPreviewRadius, 30)
            .Add(x => x.OnPreviewRadius, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<double>(this, r => preview.Add(r))));

        await Assert.That(preview).IsEquivalentTo(new double[] { 30 });

        cut.Render(p => p.Add(x => x.SuggestionLabel, "5x 6m depth"));

        await Assert.That(preview).IsEquivalentTo(new double[] { 30 });
    }

    // ---- SetRadius mode: chip face rendering ----

    [Test]
    public async Task SetRadiusMode_AutoChip_WithNoPreview_IsPlainAndItsTooltipGivesTheFormula()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30);

        var auto = cut.Find(".anchor-edit-auto");
        await Assert.That(auto.TextContent.Trim()).IsEqualTo("Auto");
        await Assert.That(auto.GetAttribute("title"))
            .IsEqualTo("Auto = swing + tide drop + 5 m margin (waiting for anchor pin / GPS)");
    }

    [Test]
    public async Task SetRadiusMode_AutoChip_TooltipGivesTheRadiusAndItsBreakdown()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx,
            initial: 30,
            autoPreview: 47,
            autoBreakdown: "swing 38 m + tide drop 4 m + 5 m margin");

        await Assert.That(cut.Find(".anchor-edit-auto").GetAttribute("title"))
            .IsEqualTo("Auto: 47 m = swing 38 m + tide drop 4 m + 5 m margin");
    }

    [Test]
    public async Task SetRadiusMode_AutoChip_LivePreviewUpdatesOnReRender()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, autoPreview: 40);

        await Assert.That(cut.Find(".anchor-edit-auto").TextContent).Contains("Auto:");
        await Assert.That(cut.Find(".anchor-edit-auto").TextContent).Contains("40");

        cut.Render(p => p.Add(x => x.AutoPreviewRadius, 55));

        await Assert.That(cut.Find(".anchor-edit-auto").TextContent).Contains("55");
        await Assert.That(cut.Find(".anchor-edit-auto").TextContent).DoesNotContain("40");
    }

    // ---- Suggestion label ----

    [Test]
    [Arguments("5x 6.0 m depth", new[] { "5x 6.0 m depth" })]
    [Arguments("", new string[0])]
    public async Task SuggestionLabel_IsShownUnlessEmpty(string label, string[] lines)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30, suggestion: label);

        await Assert.That(cut.FindAll(".anchor-edit-sub").Select(e => e.TextContent)).IsEquivalentTo(lines);
    }

    // ---- Auto or a number ----

    [Test]
    [Arguments(null, 47, true)]
    [Arguments("75", 75, false)]
    public async Task SetRadiusMode_Set_SaysWhetherAutoWasThePick(string? tapped, double radius, bool fromAuto)
    {
        using var ctx = new Bunit.BunitContext();
        var commits = new List<AnchorEditPanel.AnchorSetCommit>();
        var cut = RenderSetRadius(ctx, initial: null, autoPreview: 47, onSetCommit: commits.Add);

        if (tapped is not null) NumericChip(cut, tapped).Click();
        cut.Find(".anchor-edit-set").Click();

        await Assert.That(commits.Count).IsEqualTo(1);
        await Assert.That(commits[0].RadiusMeters).IsEqualTo(radius);
        await Assert.That(commits[0].FromAuto).IsEqualTo(fromAuto);
    }

    // ---- Move (manual reposition) ----

    [Test]
    public async Task SetRadiusMode_MoveButton_HiddenWhenCannotMove()
    {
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
    public async Task SetRadiusMode_ChainInput_PlaceholderIsDashes()
    {
        // Razor does not decode entities in attribute values, so the
        // placeholder must hold the character itself, not "&ndash;".
        using var ctx = new Bunit.BunitContext();
        var cut = RenderSetRadius(ctx, initial: 30);

        await Assert.That(cut.Find(".anchor-edit-chain-input").GetAttribute("placeholder"))
            .IsEqualTo("--");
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

    // ---- External InitialRadiusMeters changes (server delta echo) ----

    [Test]
    public async Task SetRadiusMode_InitialChange_ReSeedsActiveChip()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<AnchorEditPanel>(p => p
            .Add(x => x.Step, AnchorPanelStep.Adjust)
            .Add(x => x.InitialRadiusMeters, 30));

        var actives = cut.FindAll(".anchor-edit-chips .map-btn.active");
        await Assert.That(actives.Count).IsEqualTo(1);
        await Assert.That(actives[0].TextContent).Contains("30");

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

    /// <summary>A mode that is on is tinted; the button that does the thing is filled.</summary>
    [Test]
    [Arguments(false, ".anchor-edit-drop")]
    [Arguments(true, ".anchor-edit-set")]
    public async Task The_Main_Action_Is_Filled_And_Not_A_Toggle(bool anchorDown, string action)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = anchorDown ? RenderSetRadius(ctx) : RenderDrop(ctx);

        var button = cut.Find(action);
        await Assert.That(button.ClassList).Contains("map-btn-main");
        await Assert.That(button.ClassList).DoesNotContain("active");
    }
}
