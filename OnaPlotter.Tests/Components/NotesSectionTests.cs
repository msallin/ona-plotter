using Bunit;
using Microsoft.AspNetCore.Components;
using OnaPlotter.Components.Map.Layers;
using OnaPlotter.Models;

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

    // Sections render collapsed by default (UX principle: panel opens
    // compact). Every test below that asserts on inner content first
    // clicks the header to expand.
    private static void Expand(IRenderedComponent<NotesSection> cut) =>
        cut.Find(".section-toggle").Click();

    [Test]
    public async Task EmptyList_SectionHidden()
    {
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, Array.Empty<SignalkNote>()));

        // The SectionHeader markup includes the word "Notes"; with 0
        // notes the entire section returns, so no header should render.
        await Assert.That(cut.Markup).DoesNotContain("Notes");
    }

    [Test]
    public async Task NotesPresent_RendersTitleAndCount()
    {
        using var ctx = new Bunit.BunitContext();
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
        using var ctx = new Bunit.BunitContext();
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, new[] { Note("n1", "") }));
        Expand(cut);

        await Assert.That(cut.Markup).Contains("(untitled)");
    }

    [Test]
    public async Task DescriptionTruncated_ToSixtyChars()
    {
        using var ctx = new Bunit.BunitContext();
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
        using var ctx = new Bunit.BunitContext();
        EventCallback<SignalkNote> As(string button) =>
            EventCallback.Factory.Create<SignalkNote>(this, n => reported.Add($"{button} {n.Id} {n.Title}"));
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, new[] { Note("n1", "Kelp") })
            .Add(x => x.OnFocus, As("focus"))
            .Add(x => x.OnNavigate, As("go"))
            .Add(x => x.OnEdit, As("edit"))
            .Add(x => x.OnShare, As("share")));
        Expand(cut);

        void Press(string text) => cut.FindAll(".item-actions button").Single(b => b.TextContent.Trim() == text).Click();
        Press("Show");
        Press("Navigate");
        Press("Edit");
        Press("Share");

        await Assert.That(string.Join(",", reported)).IsEqualTo("focus n1 Kelp,go n1 Kelp,edit n1 Kelp,share n1 Kelp");
    }

    // The page asks, for its popups as well.
    [Test]
    public async Task TheDeleteButton_HandsTheRowToThePage_Unasked()
    {
        using var ctx = new Bunit.BunitContext();
        var handed = new List<string>();
        var cut = ctx.Render<NotesSection>(p => p
            .Add(x => x.Notes, new[] { Note("n1", "Kelp") })
            .Add(x => x.OnDelete, EventCallback.Factory.Create<SignalkNote>(this, i => handed.Add(i.Id))));
        cut.Find(".section-toggle").Click();

        await cut.FindAll(".item-actions button").Single(b => b.TextContent.Trim() == "Delete").ClickAsync(new());

        await Assert.That(string.Join(",", handed)).IsEqualTo("n1");
    }
}
