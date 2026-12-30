using OnaPlotter.Engine.Radar;
using Bunit;
using OnaPlotter.Components.Map.Hud;
using OnaPlotter.Models;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the radar HUD card. The component pins three pieces
/// of behaviour the helm relies on:
///   - hidden when no radars are present (no SK plugin == no card,
///     not a permanently-empty card with the user toggle off)
///   - the picker only appears with more than one radar, and the card
///     stays on the radar it shows
///   - the range stepper sources its options from the radar's range
///     control validValues (the actual PUT whitelist) and disables
///     the appropriate end button at the boundaries
///   - power buttons ask for the other state with a plain tap
/// </summary>
public class HudRadarCardTests
{
    private static RadarInfo Radar(string id, string? status = "transmit",
        int? range = 1852, string? name = "R200") =>
        new() { Id = id, Name = name, Brand = "AcmeRadar", Status = status, Range = range };

    private static IRenderedComponent<HudRadarCard> Render(
        Bunit.BunitContext ctx,
        RadarInfo[] radars,
        IReadOnlyDictionary<string, RadarCapabilities?>? caps = null,
        Action<(string, RadarPower)>? onPower = null,
        Action<(string, int)>? onRange = null,
        IReadOnlyDictionary<string, RadarStreamState>? streamStates = null) =>
        ctx.Render<HudRadarCard>(p => p
            .Add(x => x.Radars, radars)
            .Add(x => x.Capabilities, caps ?? new Dictionary<string, RadarCapabilities?>())
            .Add(x => x.StreamStates, streamStates ?? new Dictionary<string, RadarStreamState>())
            .Add(x => x.OnSetPower, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<(string, RadarPower)>(p, t => onPower?.Invoke(t)))
            .Add(x => x.OnSetRange, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<(string, int)>(p, t => onRange?.Invoke(t))));

    [Test]
    public async Task Empty_RendersNothing()
    {
        // Setting on but no radars detected -> the card hides itself
        // so the bottom-right HUD stack collapses cleanly.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, []);
        await Assert.That(cut.FindAll(".radar-hud-panel").Count).IsEqualTo(0);
    }

    [Test]
    public async Task SingleRadar_HidesPicker_ShowsName()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("r1")]);
        await Assert.That(cut.FindAll(".radar-hud-picker").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".radar-hud-name").Count).IsEqualTo(1);
        await Assert.That(cut.Find(".radar-hud-name").TextContent.Trim()).IsEqualTo("R200");
    }

    [Test]
    public async Task MultipleRadars_ShowsPicker()
    {
        // With more than one radar the dropdown appears so the helm can
        // pick which device the controls act on. Picker omits the
        // single-name fallback row.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("r1", name: "R200 24"), Radar("r2", name: "R150 xHD")]);
        await Assert.That(cut.FindAll(".radar-hud-picker").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".radar-hud-name").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".radar-hud-picker option").Count).IsEqualTo(2);
    }

    [Test]
    public async Task DefaultsToTransmittingRadar_NotFirstInList()
    {
        // When more than one radar exists and one is transmitting, the
        // card prefers the live one over array order. Reason: the
        // transmitting radar is the one painting on the chart, so the
        // helm's range tweaks should land on that device by default.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx,
            [Radar("idle", status: "standby", name: "Idle"),
             Radar("live", status: "transmit", name: "Live")]);
        // The picker's value attribute reflects the resolved selection.
        await Assert.That(cut.Find(".radar-hud-picker").GetAttribute("value")!).IsEqualTo("live");
    }

    [Test]
    public async Task RangeStepper_Up_AdvancesToNextSupportedValue()
    {
        using var ctx = new Bunit.BunitContext();
        (string Id, int M)? captured = null;
        var caps = new Dictionary<string, RadarCapabilities?>
        {
            ["r1"] = new RadarCapabilities
            {
                Controls = new()
                {
                    ["range"] = new ControlDefinition { ValidValues = [463, 926, 1852, 3704] },
                },
            },
        };
        var cut = Render(ctx, [Radar("r1", range: 926)], caps,
            onRange: t => captured = t);

        // Second button is +; should report the next validValue (1852).
        cut.FindAll(".radar-hud-range-step")[1].Click();
        await Assert.That(captured).IsNotNull();
        await Assert.That(captured!.Value.Id).IsEqualTo("r1");
        await Assert.That(captured!.Value.M).IsEqualTo(1852);
    }

    [Test]
    public async Task RangeStepper_DisablesAtBoundaries()
    {
        // Bottom of range: the - button is disabled so a tap can't go
        // out of bounds. Top of range: the + button is disabled. Pin
        // both so a refactor of FindIndex that shifts the boundary by
        // one is caught.
        using var ctx = new Bunit.BunitContext();
        var caps = new Dictionary<string, RadarCapabilities?>
        {
            ["r1"] = new RadarCapabilities
            {
                Controls = new()
                {
                    ["range"] = new ControlDefinition { ValidValues = [463, 926, 1852] },
                },
            },
        };

        var atMin = Render(ctx, [Radar("r1", range: 463)], caps);
        var minSteps = atMin.FindAll(".radar-hud-range-step");
        await Assert.That(minSteps[0].HasAttribute("disabled")).IsTrue();
        await Assert.That(minSteps[1].HasAttribute("disabled")).IsFalse();

        using var ctx2 = new Bunit.BunitContext();
        var atMax = Render(ctx2, [Radar("r1", range: 1852)], caps);
        var maxSteps = atMax.FindAll(".radar-hud-range-step");
        await Assert.That(maxSteps[0].HasAttribute("disabled")).IsFalse();
        await Assert.That(maxSteps[1].HasAttribute("disabled")).IsTrue();
    }

    /// <summary>999 is not in the valid values [463, 926, 1852]: it is put between
    /// them, so one tap moves one step. Without that, no step would work.</summary>
    [Test]
    [Arguments(1, 1852)] // up
    [Arguments(0, 926)] // down
    public async Task RangeStepper_OffListRange_StepsToTheImmediateNeighbour(int button, int expected)
    {
        using var ctx = new Bunit.BunitContext();
        (string Id, int M)? captured = null;
        var caps = new Dictionary<string, RadarCapabilities?>
        {
            ["r1"] = new RadarCapabilities
            {
                Controls = new()
                {
                    ["range"] = new ControlDefinition { ValidValues = [463, 926, 1852] },
                },
            },
        };
        var cut = Render(ctx, [Radar("r1", range: 999)], caps,
            onRange: t => captured = t);

        cut.FindAll(".radar-hud-range-step")[button].Click();
        await Assert.That(captured).IsNotNull();
        await Assert.That(captured!.Value.M).IsEqualTo(expected);
    }

    [Test]
    [Arguments("transmit", RadarPower.Standby)] // the safe direction: no hold
    [Arguments("standby", RadarPower.Transmit)] // no hold either: the radar plugin owns the warm-up
    public async Task PowerButton_AsksForTheOtherState(string status, RadarPower expected)
    {
        using var ctx = new Bunit.BunitContext();
        (string Id, RadarPower P)? captured = null;
        var cut = Render(ctx, [Radar("r1", status: status)], onPower: t => captured = t);

        var btns = cut.FindAll(".radar-hud-power .ap-mode-btn");
        await Assert.That(btns.Count).IsEqualTo(1);
        btns[0].Click();

        await Assert.That(captured).IsEqualTo(("r1", expected));
    }

    [Test]
    public async Task PowerToggle_RendersExactlyOneButton()
    {
        // Single-button toggle: one decision surface, label and tap switch by
        // state. The full word "Standby" reads at a glance, "Stby" does not.
        using var ctx = new Bunit.BunitContext();
        var transmitting = Render(ctx, [Radar("r1", status: "transmit")]);
        await Assert.That(transmitting.FindAll(".radar-hud-power .ap-mode-btn").Count).IsEqualTo(1);
        await Assert.That(transmitting.Find(".radar-hud-power .ap-mode-btn").TextContent.Trim()).IsEqualTo("Standby");

        using var ctx2 = new Bunit.BunitContext();
        var standby = Render(ctx2, [Radar("r2", status: "standby")]);
        await Assert.That(standby.FindAll(".radar-hud-power .ap-mode-btn").Count).IsEqualTo(1);
        await Assert.That(standby.Find(".radar-hud-power .ap-mode-btn").TextContent.Trim()).IsEqualTo("Transmit");
    }

    [Test]
    public async Task RangeValue_PrefersDescriptionLabel()
    {
        // The radar's per-value description ("1/4 nm") wins over our
        // metric/nm formatter ("0.2 nm") so the HUD matches the
        // brand-native MFD a helm is muscle-memoried on.
        using var ctx = new Bunit.BunitContext();
        var caps = new Dictionary<string, RadarCapabilities?>
        {
            ["r1"] = new RadarCapabilities
            {
                Controls = new()
                {
                    ["range"] = new ControlDefinition
                    {
                        ValidValues = [463, 926, 1852],
                        Descriptions = new()
                        {
                            ["463"] = "1/4 nm",
                            ["926"] = "1/2 nm",
                            ["1852"] = "1 nm",
                        },
                    },
                },
            },
        };
        var cut = Render(ctx, [Radar("r1", range: 463)], caps);
        await Assert.That(cut.Find(".radar-hud-range-value").TextContent.Trim()).IsEqualTo("1/4 nm");
    }

    // --- the card stays on its radar -------------------------------------

    private static string Shown(IRenderedComponent<HudRadarCard> cut) =>
        cut.Find(".radar-hud-picker").GetAttribute("value")!;

    private static void Update(IRenderedComponent<HudRadarCard> cut, params RadarInfo[] radars) =>
        cut.Render(p => p.Add(x => x.Radars, radars));

    [Test]
    public async Task Standby_Of_The_Shown_Radar_Keeps_It_Shown()
    {
        using var ctx = new Bunit.BunitContext();
        (string Id, RadarPower P)? captured = null;
        var cut = Render(ctx, [Radar("aft", status: "standby"), Radar("bow")], onPower: t => captured = t);

        Update(cut, Radar("aft", status: "standby"), Radar("bow", status: "standby"));
        cut.Find(".radar-hud-power .ap-mode-btn").Click();

        await Assert.That(Shown(cut)).IsEqualTo("bow");
        await Assert.That(captured).IsEqualTo(("bow", RadarPower.Transmit));
    }

    [Test]
    public async Task An_Earlier_Radar_That_Starts_Transmitting_Does_Not_Take_The_Card()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("aft", status: "standby"), Radar("bow")]);

        Update(cut, Radar("aft"), Radar("bow"));

        await Assert.That(Shown(cut)).IsEqualTo("bow");
    }

    [Test]
    public async Task A_Shown_Radar_That_Is_Gone_Gives_Way_To_One_That_Is_Not_Off()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("aft", status: "off"), Radar("bow"), Radar("mast", status: "standby")]);

        Update(cut, Radar("aft", status: "off"), Radar("mast", status: "standby"));

        await Assert.That(Shown(cut)).IsEqualTo("mast");
    }

    [Test]
    public async Task With_Statuses_Unknown_At_First_The_Transmitting_Radar_Is_Taken_When_They_Arrive()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("aft", status: null), Radar("bow", status: null)]);
        await Assert.That(Shown(cut)).IsEqualTo("aft");

        Update(cut, Radar("aft", status: "standby"), Radar("bow"));

        await Assert.That(Shown(cut)).IsEqualTo("bow");
    }

    [Test]
    public async Task With_Every_Radar_Off_At_First_The_One_That_Starts_Is_Taken()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("aft", status: "off"), Radar("bow", status: "off")]);

        Update(cut, Radar("aft", status: "off"), Radar("bow"));

        await Assert.That(Shown(cut)).IsEqualTo("bow");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task After_Every_Radar_Was_Off_The_One_That_Starts_Is_Taken(bool picked)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("aft", status: "standby"), Radar("bow", status: "standby")]);
        if (picked) cut.Find(".radar-hud-picker").Change("aft");

        Update(cut, Radar("aft", status: "off"), Radar("bow", status: "off"));
        Update(cut, Radar("aft", status: "off"), Radar("bow"));

        await Assert.That(Shown(cut)).IsEqualTo("bow");
    }

    [Test]
    [Arguments(".radar-hud-power .ap-mode-btn")]
    [Arguments(".radar-hud-range-step")]
    public async Task A_Command_Keeps_The_Card_On_A_Radar_Of_Unknown_Status(string button)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("aft", status: null), Radar("bow", status: null)]);

        cut.Find(button).Click();
        Update(cut, Radar("aft", status: "standby"), Radar("bow"));

        await Assert.That(Shown(cut)).IsEqualTo("aft");
    }

    [Test]
    public async Task A_Picked_Radar_Of_Unknown_Status_Stays_Shown()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("aft", status: null), Radar("bow", status: null)]);

        cut.Find(".radar-hud-picker").Change("bow");
        Update(cut, Radar("aft"), Radar("bow", status: null));

        await Assert.That(Shown(cut)).IsEqualTo("bow");
    }

    // --- quick taps on the range stepper ---------------------------------

    private static readonly IReadOnlyDictionary<string, RadarCapabilities?> Steps = new Dictionary<string, RadarCapabilities?>
    {
        ["r1"] = new RadarCapabilities
        {
            Controls = new() { ["range"] = new ControlDefinition { ValidValues = [463, 926, 1852, 3704] } },
        },
    };

    // Each send stays out until Answer is called.
    private sealed class HeldSends
    {
        private TaskCompletionSource _answer = new();
        public List<int> Sent { get; } = [];

        public Task SendAsync((string radarId, int range) t)
        {
            Sent.Add(t.range);
            _answer = new();
            return _answer.Task;
        }

        public void Answer(Exception? failure = null)
        {
            if (failure is null) _answer.SetResult();
            else _answer.SetException(failure);
        }
    }

    private static IRenderedComponent<HudRadarCard> RenderHeld(Bunit.BunitContext ctx, HeldSends sends) =>
        ctx.Render<HudRadarCard>(p => p
            .Add(x => x.Radars, [Radar("r1", range: 926)])
            .Add(x => x.Capabilities, Steps)
            .Add(x => x.OnSetRange, Microsoft.AspNetCore.Components.EventCallback.Factory
                .Create<(string, int)>(sends, sends.SendAsync)));

    private static void Down(IRenderedComponent<HudRadarCard> cut) => cut.FindAll(".radar-hud-range-step")[0].Click();
    private static void Up(IRenderedComponent<HudRadarCard> cut) => cut.FindAll(".radar-hud-range-step")[1].Click();

    [Test]
    public async Task Two_Taps_Step_Twice_One_Send_At_A_Time()
    {
        using var ctx = new Bunit.BunitContext();
        var sends = new HeldSends();
        var cut = RenderHeld(ctx, sends);

        Up(cut);
        Up(cut);
        await Assert.That(sends.Sent).IsEquivalentTo([1852], CollectionOrdering.Matching);
        // The button goes by what was asked for, the label by what the radar has.
        await Assert.That(cut.FindAll(".radar-hud-range-step")[1].HasAttribute("disabled")).IsTrue();
        await Assert.That(cut.Find(".radar-hud-range-value").TextContent.Trim()).IsEqualTo("926 m");

        await cut.InvokeAsync(() => sends.Answer());
        await cut.InvokeAsync(() => sends.Answer());

        await Assert.That(sends.Sent).IsEquivalentTo([1852, 3704], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Up_Then_Down_While_Sending_Ends_Where_It_Began()
    {
        using var ctx = new Bunit.BunitContext();
        var sends = new HeldSends();
        var cut = RenderHeld(ctx, sends);

        Up(cut);
        Down(cut);
        await cut.InvokeAsync(() => sends.Answer());
        await cut.InvokeAsync(() => sends.Answer());

        await Assert.That(sends.Sent).IsEquivalentTo([1852, 926], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)] // the radar or server refused: the callback returns, the range stays
    [Arguments(true)] // the send threw
    public async Task After_A_Send_That_Did_Not_Take_The_Next_Tap_Steps_From_The_Radars_Range(bool threw)
    {
        using var ctx = new Bunit.BunitContext();
        var sends = new HeldSends();
        var cut = RenderHeld(ctx, sends);

        Up(cut);
        await cut.InvokeAsync(() => sends.Answer(threw ? new InvalidOperationException("boom") : null));
        Up(cut);

        await Assert.That(sends.Sent).IsEquivalentTo([1852, 1852], CollectionOrdering.Matching);
    }

    // --- spoke-stream chip ----------------------------------------------

    [Test]
    public async Task Open_Overlay_Without_A_Picture_Shows_Why()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("r1")],
            streamStates: new Dictionary<string, RadarStreamState> { ["r1"] = RadarStreamState.NoHeading });

        var chip = cut.FindAll(".hud-card-title .status-chip").Single();
        await Assert.That(chip.ClassList.Contains("radar-status-nohdg")).IsTrue();
        await Assert.That(chip.TextContent.Trim()).IsEqualTo("NO HDG");
        await Assert.That(chip.GetAttribute("title")!).StartsWith("Status: transmit. No radar picture");
    }

    [Test]
    public async Task Stream_Chip_Follows_The_Displayed_Radar()
    {
        // Two radars: the card shows the transmitting one, whose stream
        // is fine; the other's NO HDG is not this card's business.
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("r1", status: "standby"), Radar("r2")],
            streamStates: new Dictionary<string, RadarStreamState> { ["r1"] = RadarStreamState.NoHeading, ["r2"] = RadarStreamState.Live });

        await Assert.That(cut.FindAll(".radar-status-nohdg").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".radar-status-transmit").Count).IsEqualTo(1);

        cut.Find(".radar-hud-picker").Change("r1");
        await Assert.That(cut.FindAll(".radar-status-nohdg").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".status-chip").Count).IsEqualTo(1);
        await Assert.That(cut.Find(".radar-status-nohdg").GetAttribute("title")!).StartsWith("Status: standby.");
    }

    // --- What makes the card draw again ---------------------------------

    [Test]
    public async Task Draws_Again_Only_With_News()
    {
        using var ctx = new Bunit.BunitContext();
        var units = ctx.ShowIn(OnaPlotter.Utilities.UnitSystem.NauticalMetric);
        RadarInfo[] radars = [Radar("r1"), Radar("r2")];
        var caps = new Dictionary<string, RadarCapabilities?>();
        var streams = new Dictionary<string, RadarStreamState>();
        var cut = Render(ctx, radars, caps, streamStates: streams);
        int drawn = cut.RenderCount;
        void Pass() => cut.Render(p => p.Add(x => x.Radars, radars).Add(x => x.Capabilities, caps).Add(x => x.StreamStates, streams));

        Pass();
        await Assert.That(cut.RenderCount).IsEqualTo(drawn).Because("nothing has changed");

        // The manager replaces what changed.
        radars = [Radar("r1", range: 926), Radar("r2")];
        Pass();
        await Assert.That(cut.RenderCount).IsEqualTo(++drawn).Because("other radars");

        caps = [];
        Pass();
        await Assert.That(cut.RenderCount).IsEqualTo(++drawn).Because("other capabilities");

        streams = new() { ["r1"] = RadarStreamState.NoHeading };
        Pass();
        await Assert.That(cut.RenderCount).IsEqualTo(++drawn).Because("other stream states");

        units.Set(OnaPlotter.Utilities.UnitSystem.ImperialUs);
        cut.WaitForState(() => cut.RenderCount > drawn);
        await Assert.That(cut.RenderCount).IsEqualTo(++drawn).Because("other units");

        cut.Find(".radar-hud-picker").Change("r2");
        await Assert.That(cut.RenderCount).IsEqualTo(++drawn).Because("another radar chosen");
    }

    // --- unknowns --------------------------------------------------------

    [Test]
    public async Task An_Unknown_Range_Reads_Dashes_And_Is_Not_Stepped_From()
    {
        using var ctx = new Bunit.BunitContext();
        var asked = new List<int>();
        var cut = Render(ctx, [Radar("r1", range: null)], Steps, onRange: t => asked.Add(t.Item2));

        await Assert.That(cut.Find(".radar-hud-range-value").TextContent.Trim()).IsEqualTo("--");
        // A browser does not deliver a tap on a disabled button; one already
        // on its way when the button greyed out does arrive.
        Down(cut);
        Up(cut);

        await Assert.That(asked).IsEmpty();
    }

    [Test]
    [Arguments(0, 463)] // below the first
    [Arguments(1, 3704)] // above the last
    public async Task A_Step_Past_The_End_Asks_Nothing(int button, int range)
    {
        using var ctx = new Bunit.BunitContext();
        var asked = new List<int>();
        var cut = Render(ctx, [Radar("r1", range: range)], Steps, onRange: t => asked.Add(t.Item2));

        cut.FindAll(".radar-hud-range-step")[button].Click();

        await Assert.That(asked).IsEmpty();
    }

    [Test]
    [Arguments(null)]
    [Arguments("gone")]
    public async Task A_Pick_Of_No_Listed_Radar_Keeps_The_Shown_One(string? picked)
    {
        using var ctx = new Bunit.BunitContext();
        var cut = Render(ctx, [Radar("aft"), Radar("bow")]);

        cut.Find(".radar-hud-picker").Change(picked);

        await Assert.That(Shown(cut)).IsEqualTo("aft");
    }
}
