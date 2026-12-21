using Bunit;
using OnaPlotter.Components.Layout;
using OnaPlotter.Services;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// bUnit tests for the Settings note on whether the browser keeps the
/// offline caches: hidden until known, then one short label per answer.
/// </summary>
public class StoragePersistenceNoteTests
{
    private static string Render(BunitContext ctx, StoragePersistence persistence, string? failure = null) =>
        ctx.Render<StoragePersistenceNote>(p => p
            .Add(x => x.Persistence, persistence)
            .Add(x => x.InstallFailure, failure)).Markup.Trim();

    [Test]
    public async Task Unknown_Renders_Nothing()
    {
        using var ctx = new BunitContext();
        await Assert.That(Render(ctx, StoragePersistence.Unknown)).IsEmpty();
    }

    [Test]
    [Arguments("QuotaExceededError", "update failed: storage full")]
    [Arguments("TypeError", "update failed to download")]
    public async Task A_Failed_Install_Shows_Why(string reason, string label)
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<StoragePersistenceNote>(p => p
            .Add(x => x.Persistence, StoragePersistence.Persistent)
            .Add(x => x.InstallFailure, reason));
        await Assert.That(cut.Find(".install-failure").TextContent).IsEqualTo(label);
    }

    [Test]
    public async Task No_Failure_Shows_No_Failure_Line()
    {
        using var ctx = new BunitContext();
        await Assert.That(Render(ctx, StoragePersistence.Persistent)).DoesNotContain("update failed");
    }

    [Test]
    [Arguments(StoragePersistence.Persistent, "offline cache kept")]
    [Arguments(StoragePersistence.BestEffort, "offline cache may be cleared")]
    [Arguments(StoragePersistence.Unsupported, "offline cache browser default")]
    public async Task Known_Answer_Shows_Its_Label(StoragePersistence persistence, string label)
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<StoragePersistenceNote>(p => p.Add(x => x.Persistence, persistence));
        await Assert.That(cut.Find(".storage-persistence").TextContent).IsEqualTo(label);
    }
}
