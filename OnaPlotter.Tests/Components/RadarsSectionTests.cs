using OnaPlotter.Engine.Radar;
using Bunit;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for RadarsSection. The section is hidden when
/// no radars are present and only the range dropdown's labelling is
/// non-trivial - everything else is pass-through to parent callbacks.
/// These tests pin:
///   - the dropdown offers what RadarRangeOptions says (its cases:
///     RadarRangeOptionsTests)
///   - the dropdown shows the radar's own per-value descriptions
///     ("1/4 nm", "1 nm") when available, and the metric/nm
///     fallback otherwise
/// </summary>
public class RadarsSectionTests
{
    private static RadarInfo Radar(string id, int? range = 1852, string status = "transmit") =>
        new() { Id = id, Name = "R200", Brand = "AcmeRadar", Status = status, Range = range };

    private static IRenderedComponent<RadarsSection> RenderExpanded(
        Bunit.BunitContext ctx,
        RadarInfo[] radars,
        IReadOnlyDictionary<string, RadarCapabilities?>? caps = null,
        IReadOnlySet<string>? enabled = null,
        IReadOnlyDictionary<string, RadarStreamState>? streamStates = null)
    {
        var cut = ctx.Render<RadarsSection>(p => p
            .Add(x => x.Radars, radars)
            .Add(x => x.Enabled, enabled ?? new HashSet<string>())
            .Add(x => x.Capabilities, caps ?? new Dictionary<string, RadarCapabilities?>())
            .Add(x => x.StreamStates, streamStates ?? new Dictionary<string, RadarStreamState>()));
        cut.Find(".section-toggle").Click();
        return cut;
    }

    private static int[] OptionValues(IRenderedComponent<RadarsSection> cut) =>
        cut.FindAll(".radar-range-select option")
           .Select(o => int.Parse(o.GetAttribute("value")!))
           .ToArray();

    private static string[] OptionLabels(IRenderedComponent<RadarsSection> cut) =>
        cut.FindAll(".radar-range-select option")
           .Select(o => o.TextContent)
           .ToArray();

    [Test]
    public async Task Range_Dropdown_Uses_ValidValues_Over_SupportedRanges()
    {
        // Typical recreational radars ship supportedRanges with metric-
        // rounded and nm-aligned entries (50, 100, 250, ..., 57, 115,
        // 463, ...); but range.validValues is the nm-aligned subset
        // only. PUTting anything outside validValues comes back
        // 'value not legal'. The dropdown must therefore drive off
        // validValues.
        using var ctx = new Bunit.BunitContext();
        var caps = new Dictionary<string, RadarCapabilities?>
        {
            ["r1"] = new RadarCapabilities
            {
                SupportedRanges = [50, 100, 250, 463, 926, 1852],
                Controls = new()
                {
                    ["range"] = new ControlDefinition { ValidValues = [463, 926, 1852] },
                },
            },
        };
        var cut = RenderExpanded(ctx, [Radar("r1", 1852)], caps);

        await Assert.That(OptionValues(cut)).IsEquivalentTo([463, 926, 1852]);
    }

    [Test]
    public async Task Range_Dropdown_Uses_Description_Labels_When_Available()
    {
        // The per-value descriptions match what the brand's native
        // MFD shows ("1/4 nm" not "0.2 nm"); use them verbatim. Falls
        // back to FormatRange for any value the descriptions table
        // doesn't cover.
        using var ctx = new Bunit.BunitContext();
        var caps = new Dictionary<string, RadarCapabilities?>
        {
            ["r1"] = new RadarCapabilities
            {
                Controls = new()
                {
                    ["range"] = new ControlDefinition
                    {
                        ValidValues = [463, 926, 1852, 1234],
                        Descriptions = new()
                        {
                            ["463"] = "1/4 nm",
                            ["926"] = "1/2 nm",
                            ["1852"] = "1 nm",
                            // 1234 absent on purpose
                        },
                    },
                },
            },
        };
        var cut = RenderExpanded(ctx, [Radar("r1", 463)], caps);

        var labels = OptionLabels(cut);
        await Assert.That(labels).Contains("1/4 nm");
        await Assert.That(labels).Contains("1/2 nm");
        await Assert.That(labels).Contains("1 nm");
        // 1234 m has no description: falls back to FormatRange, which
        // formats >=1000 m as `(m/1852.0):F1` nm. Pin the exact value
        // so a regression that returns "0.0 nm" or "1234 m" is caught
        // (a predicate-based assertion would accept either).
        await Assert.That(labels).Contains("0.7 nm");
    }

    [Test]
    public async Task Range_Dropdown_Selects_Exactly_The_Current_Range()
    {
        // Blazor renders `selected` on the option whose value matches
        // the select's `value=` attribute - we don't have to (and
        // shouldn't) emit an explicit `selected=@(v == rangeM)` per
        // option ourselves. Pin that exactly one option ends up
        // selected and it's the radar's current range.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, [Radar("r1", 1000)]);
        var selected = cut.FindAll(".radar-range-select option")
            .Where(o => o.HasAttribute("selected"))
            .ToList();
        await Assert.That(selected.Count).IsEqualTo(1);
        await Assert.That(selected[0].GetAttribute("value")!).IsEqualTo("1000");
    }

    [Test]
    public async Task Tick_And_Range_Choice_Are_Handed_To_The_Parent()
    {
        using var ctx = new Bunit.BunitContext();
        var radar = Radar("r1", 1000);
        var ticks = new List<(RadarInfo, bool)>();
        var ranges = new List<(RadarInfo, int)>();
        var cut = ctx.Render<RadarsSection>(p => p
            .Add(x => x.Radars, [radar])
            .Add(x => x.Enabled, new HashSet<string>())
            .Add(x => x.OnToggle, ticks.Add)
            .Add(x => x.OnSetRange, ranges.Add));
        cut.Find(".section-toggle").Click();

        cut.Find("input[type=checkbox]").Change(true);
        cut.Find(".radar-range-select").Change("2000");

        await Assert.That(ticks).IsEquivalentTo([(radar, true)]);
        await Assert.That(ranges).IsEquivalentTo([(radar, 2000)]);
    }

    [Test]
    [Arguments("transmit", "Standby", RadarPower.Standby)]
    [Arguments("standby", "Transmit", RadarPower.Transmit)]
    public async Task The_Power_Button_Asks_For_The_Other_State(string status, string label, RadarPower asked)
    {
        using var ctx = new Bunit.BunitContext();
        var radar = Radar("r1", status: status);
        var requests = new List<(RadarInfo, RadarPower)>();
        var cut = ctx.Render<RadarsSection>(p => p
            .Add(x => x.Radars, [radar])
            .Add(x => x.Enabled, new HashSet<string>())
            .Add(x => x.OnSetPower, requests.Add));
        cut.Find(".section-toggle").Click();

        await Assert.That(cut.Find(".radar-power-btn").TextContent.Trim()).IsEqualTo(label);
        cut.Find(".radar-power-btn").Click();

        await Assert.That(requests).IsEquivalentTo([(radar, asked)]);
    }

    [Test]
    public async Task A_Radar_Without_A_Range_Offers_None()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, [Radar("r1", range: null)]);

        await Assert.That(cut.FindAll(".radar-range-select").Count).IsEqualTo(0);
    }

    // --- spoke-stream chip ----------------------------------------------

    [Test]
    public async Task Ticked_Overlay_Without_A_Picture_Shows_Why()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, [Radar("r1")],
            enabled: new HashSet<string> { "r1" },
            streamStates: new Dictionary<string, RadarStreamState> { ["r1"] = RadarStreamState.NoHeading });

        var chip = cut.FindAll(".status-chip").Single();
        await Assert.That(chip.ClassList.Contains("radar-status-nohdg")).IsTrue();
        await Assert.That(chip.TextContent.Trim()).IsEqualTo("NO HDG");
        await Assert.That(chip.GetAttribute("title")!).StartsWith("Status: transmit. No radar picture");
    }

    [Test]
    public async Task Radar_Without_A_Stream_State_Shows_No_Stream_Chip()
    {
        // The manager holds states only for open or opening overlays; a
        // radar without one (overlay off) gets no chip.
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, [Radar("r1"), Radar("r2")],
            streamStates: new Dictionary<string, RadarStreamState> { ["r2"] = RadarStreamState.Stale });

        var chips = cut.FindAll(".status-chip");
        await Assert.That(chips.Count).IsEqualTo(2);
        await Assert.That(chips[0].ClassList.Contains("radar-status-transmit")).IsTrue();
        await Assert.That(chips[1].ClassList.Contains("radar-status-nodata")).IsTrue();
    }

    [Test]
    public async Task Hint_Describes_Auto_Open_And_The_Chips()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = RenderExpanded(ctx, [Radar("r1")]);

        string hint = string.Join(' ', cut.Find(".chart-section-hint").TextContent
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        await Assert.That(hint).Contains("opens by itself when the radar transmits");
        await Assert.That(hint).Contains("clears when spokes stop");
        foreach (var chip in new[] { "NO DATA", "NO HDG", "NO FIX", "NO OVERLAY" })
            await Assert.That(hint).Contains(chip + ":");
        await Assert.That(hint).DoesNotContain("empty overlay");
    }
}
