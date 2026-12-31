using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit coverage for the Notes section in the Layers panel. The
/// section hosts no global "Show" toggle; relevance is driven by
/// the parent's bbox-filtered
/// list. The row buttons report to the page; Delete asks first.
/// </summary>
public class NotesSectionTests
{
    private static SignalkNote Note(string id, string title, string? desc = null,
        double lat = 47.4, double lon = 8.5)
    {
        var n = new SignalkNote
        {
            Id = id,
            Title = title,
            Description = desc,
            Position = new NotePosition { Latitude = lat, Longitude = lon },
        };
        return n;
    }

    /// <summary>Test scaffolding: register a fresh
    /// <see cref="FakeConfirmationService"/> in DI so the
    /// section's @inject resolves. Mirrors WaypointsSectionTests'
    /// Context helper so a future change to either section's
    /// confirmation flow doesn't drift between the two.</summary>
    private static (Bunit.BunitContext ctx, FakeConfirmationService confirm) Context()
    {
        var ctx = new Bunit.BunitContext();
        var confirm = new FakeConfirmationService();
        ctx.Services.AddSingleton<IConfirmationService>(confirm);
        return (ctx, confirm);
    }

    // Sections render collapsed by default (UX principle: panel opens
    // compact). Every test below that asserts on inner content first
    // clicks the header to expand.
    private static void Expand(IRenderedComponent<NotesSection> cut) =>
        cut.Find(".section-toggle").Click();

    [Test]
    public async Task EmptyList_SectionHidden()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, Array.Empty<SignalkNote>()));

        // The SectionHeader markup includes the word "Notes"; with 0
        // notes the entire section returns, so no header should render.
        await Assert.That(cut.Markup).DoesNotContain("Notes");
    }

    [Test]
    public async Task NotesPresent_RendersTitleAndCount()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, new[] { Note("n1", "Kelp patch"), Note("n2", "Reef") }));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("Kelp patch");
        await Assert.That(cut.Markup).Contains("Reef");
        // Section count badge shows the list length.
        await Assert.That(cut.Markup).Contains(">2<");
    }

    [Test]
    public async Task UntitledNote_ShownAsPlaceholder()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, new[] { Note("n1", "") }));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("(untitled)");
    }

    [Test]
    public async Task DeleteButton_Prompt_NamesAnUntitledNoteByItsShortId()
    {
        var (ctx, confirm) = Context();
        confirm.AutoConfirm = false;
        using var _ctx = ctx;
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, new[] { Note("abcdef123456", " ") }));
        Expand(cut);

        cut.Find("button[title='Delete note']").Click();

        await Assert.That(confirm.LastMessage).IsEqualTo("Delete note 'abcdef12'?");
    }

    [Test]
    public async Task DescriptionTruncated_ToSixtyChars()
    {
        var (ctx, _) = Context();
        using var _ctx = ctx;
        var longDesc = new string('x', 80);
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, new[] { Note("n1", "Title", desc: longDesc) }));
        Expand(cut);

        // The 80-char description should be truncated to 60 chars + "..."
        await Assert.That(cut.Markup).Contains(new string('x', 60) + "...");
        // Full 80-char run must NOT appear.
        await Assert.That(cut.Markup).DoesNotContain(new string('x', 80));
    }

    [Test]
    public async Task EachRowButton_ReportsItsNote()
    {
        var reported = new List<string>();
        var (ctx, _) = Context();
        using var _ctx = ctx;
        EventCallback<SignalkNote> As(string button) =>
            EventCallback.Factory.Create<SignalkNote>(this, n => reported.Add($"{button} {n.Id} {n.Title}"));
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, new[] { Note("n1", "Kelp") })
            .Add(x => x.OnFocus, As("focus"))
            .Add(x => x.OnNavigate, As("go"))
            .Add(x => x.OnEdit, As("edit")));
        Expand(cut);

        cut.Find("button[title^='Center the map']").Click();
        cut.Find("button[title^='Set this note']").Click();
        cut.Find("button[title^='Edit title']").Click();

        await Assert.That(string.Join(",", reported)).IsEqualTo("focus n1 Kelp,go n1 Kelp,edit n1 Kelp");
    }

    [Test]
    [Arguments(true, "n1")]
    [Arguments(false, "")]
    public async Task DeleteButton_DeletesOnlyOnceConfirmed(bool confirmed, string deleted)
    {
        var reported = new List<string>();
        var (ctx, confirm) = Context();
        using var _ctx = ctx;
        confirm.AutoConfirm = confirmed;
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, new[] { Note("n1", "Kelp") })
            .Add(x => x.OnDelete, EventCallback.Factory.Create<SignalkNote>(
                this, n => reported.Add(n.Id))));
        Expand(cut);

        await cut.Find("button[title='Delete note']").ClickAsync(new());

        await Assert.That(string.Join(",", reported)).IsEqualTo(deleted);
    }
}
