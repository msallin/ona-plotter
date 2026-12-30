using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit coverage for the Regions section in the Layers panel. Mirrors
/// NotesSectionTests since the two components share a shape. Pins
/// specifically on the behaviour users will notice if it breaks:
/// Focus button reaches C#, Show toggle reaches C#, Delete goes
/// through the confirmation service.
///
/// RegionsSection injects <see cref="IConfirmationService"/> to gate
/// the Delete action; every test builds a context with a
/// <see cref="FakeConfirmationService"/> so the component can resolve
/// that dependency even in the tests that never click Delete.
/// </summary>
public class RegionsSectionTests
{
    private static SignalkRegion Region(string id, string name, string? desc = null)
    {
        var r = new SignalkRegion { Id = id, Name = name, Description = desc };
        // One trivial ring so the model looks real; the section doesn't
        // care about geometry, just about list rendering.
        r.OuterRings = new[] { new[] { new[] { 47.4, 8.5 }, new[] { 47.5, 8.5 }, new[] { 47.5, 8.6 } } };
        return r;
    }

    /// <summary>Builds a bUnit TestContext with a FakeConfirmationService
    /// registered so RegionsSection can inject it; returns both so tests
    /// that exercise Delete can flip AutoConfirm.</summary>
    private static (Bunit.BunitContext ctx, FakeConfirmationService confirm) Context()
    {
        var ctx = new Bunit.BunitContext();
        var confirm = new FakeConfirmationService();
        ctx.Services.AddSingleton<IConfirmationService>(confirm);
        return (ctx, confirm);
    }

    // Sections start collapsed; expand before asserting on inner content.
    private static void Expand(IRenderedComponent<RegionsSection> cut) =>
        cut.Find(".section-toggle").Click();

    [Test]
    public async Task EmptyList_SectionHidden()
    {
        var (ctx, _) = Context();
        using (ctx)
        {
            var cut = ctx.Render<RegionsSection>(p => p
                .Add(x => x.Regions, Array.Empty<SignalkRegion>()));
            await Assert.That(cut.Markup).DoesNotContain("Regions");
        }
    }

    [Test]
    [Arguments("ree", "Reef")]
    [Arguments(" SAND ", "Anchorage")] // by description, spaces around it do not count
    [Arguments("zzz", "")]
    public async Task TheFilter_KeepsTheRegionsThatHaveTheText(string filter, string listed)
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<RegionsSection>(p => p
            // A server's region may have neither name nor description.
            .Add(x => x.Regions, new[] { Region("r1", "Anchorage", "Sand"), Region("r2", "Reef"), new SignalkRegion { Id = "r3" } })
            .Add(x => x.LayerFilter, filter));
        // Without a row the whole section is gone, header and all.
        foreach (var header in cut.FindAll(".section-toggle")) header.Click();

        await Assert.That(string.Join(",", cut.FindAll(".chart-name").Select(n => n.TextContent.Trim())))
            .IsEqualTo(listed);
    }

    [Test]
    public async Task MultipleRegions_RenderedWithCount()
    {
        var (ctx, _) = Context();
        using (ctx)
        {
            var cut = ctx.Render<RegionsSection>(p => p
                .Add(x => x.Regions, new[]
                {
                    Region("r1", "Anchorage"),
                    Region("r2", "No-go zone"),
                }));
            Expand(cut);

            await Assert.That(cut.Markup).Contains("Anchorage");
            await Assert.That(cut.Markup).Contains("No-go zone");
            await Assert.That(cut.Markup).Contains(">2<");
        }
    }

    [Test]
    public async Task FocusButton_InvokesCallback()
    {
        SignalkRegion? focused = null;
        var (ctx, _) = Context();
        using (ctx)
        {
            var cut = ctx.Render<RegionsSection>(p => p
                .Add(x => x.Regions, new[] { Region("r1", "Anchorage") })
                .Add(x => x.OnFocus, EventCallback.Factory.Create<SignalkRegion>(
                    this, r => focused = r)));
            Expand(cut);

            // First action button in the row is Focus (rendered order:
            // Focus, Edit, Delete).
            cut.FindAll("button.route-action-btn")[0].Click();

            await Assert.That(focused).IsNotNull();
            await Assert.That(focused!.Id).IsEqualTo("r1");
        }
    }

    [Test]
    [Arguments("r1", "Anchorage", "Anchorage")]
    [Arguments("abcdef123456", "", "abcdef12")] // the start of the id the server's admin page shows
    public async Task DeleteButton_Prompt_NamesTheRegion(string id, string name, string shown)
    {
        var (ctx, confirm) = Context();
        confirm.AutoConfirm = false;
        using var _ctx = ctx;
        var cut = ctx.Render<RegionsSection>(p => p
            .Add(x => x.Regions, new[] { Region(id, name) }));
        Expand(cut);

        // Focus, Edit, Delete.
        cut.FindAll("button.route-action-btn")[2].Click();

        await Assert.That(confirm.LastMessage).IsEqualTo($"Delete region '{shown}'?");
    }

    [Test]
    public async Task RegionWhoseDataIsNotValid_IsMarked()
    {
        var (ctx, _) = Context();
        using (ctx)
        {
            var partial = Region("r2", "Reef");
            partial.UnreadOutlines = ["[]"];
            var cut = ctx.Render<RegionsSection>(p => p
                .Add(x => x.Regions, new[] { Region("r1", "Bay"), partial, new SignalkRegion { Id = "r3", Name = "Rocks" } }));
            Expand(cut);

            await Assert.That(string.Join(",", cut.FindAll(".status-chip-warn").Select(c => c.TextContent.Trim())))
                .IsEqualTo("PARTIAL,NO OUTLINE");
        }
    }

    // A real button takes Enter and Space itself; a control inside it would
    // fold the section when used.
    [Test]
    public async Task Header_IsAButton_WithShowBesideIt()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<RegionsSection>(p => p.Add(x => x.Regions, new[] { Region("r1", "Anchorage") }));
        var button = () => cut.Find("button.section-toggle[type=button]");
        await Assert.That(button().GetAttribute("aria-expanded")).IsEqualTo("false");
        await Assert.That(button().QuerySelectorAll("input")).IsEmpty();
        await Assert.That(cut.FindAll(".section-header input[type=checkbox]").Count).IsEqualTo(1);

        button().Click();

        await Assert.That(button().GetAttribute("aria-expanded")).IsEqualTo("true");
        await Assert.That(cut.Markup).Contains("Anchorage");
    }

    [Test]
    public async Task VisibleToggle_InvokesCallback()
    {
        bool? received = null;
        var (ctx, _) = Context();
        using (ctx)
        {
            var cut = ctx.Render<RegionsSection>(p => p
                .Add(x => x.Regions, new[] { Region("r1", "Anchorage") })
                .Add(x => x.Visible, true)
                .Add(x => x.OnToggleVisible, EventCallback.Factory.Create<bool>(
                    this, v => received = v)));

            var checkbox = cut.Find("input[type=checkbox]");
            await checkbox.ChangeAsync(new ChangeEventArgs { Value = false });

            await Assert.That(received).IsFalse();
        }
    }
}
