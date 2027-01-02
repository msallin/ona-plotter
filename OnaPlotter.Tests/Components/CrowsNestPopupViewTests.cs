using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Map.Popups;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Components;

/// <summary><see cref="CrowsNestPopupView"/>: the details of a point, loaded
/// while its box is open.</summary>
public class CrowsNestPopupViewTests
{
    private static CrowsNestPopup Popup(string id = "a", CrowsNestPoint? point = null, MarinePoiPayload? twin = null) =>
        new(new CrowsNestMark(point ?? FakeCrowsNestNotesApi.Point(id, name: "Pier"), twin));

    private static ApiResult<CrowsNestDetail> Detail(string text, bool isNewer = false) =>
        ApiResult<CrowsNestDetail>.Ok(new CrowsNestDetail(
            [new("s", "Services", [new("Note", CrowsNestItemKind.Note, text, null, null, null)])], isNewer));

    private static (BunitContext, IRenderedComponent<CrowsNestPopupView>) Render(FakeCrowsNestNotesApi api, CrowsNestPopup popup)
    {
        var ctx = new BunitContext();
        ctx.Services.AddSingleton<ICrowsNestNotesApi>(api);
        return (ctx, ctx.Render<CrowsNestPopupView>(p => p.Add(x => x.Popup, popup)));
    }

    [Test]
    public async Task The_Head_Shows_At_Once_And_The_Details_When_They_Arrive()
    {
        var gate = new TaskCompletionSource<ApiResult<CrowsNestDetail>>();
        var api = new FakeCrowsNestNotesApi { Detail = (_, _) => gate.Task };
        var (ctx, cut) = Render(api, Popup());
        using var _ = ctx;

        await Assert.That(cut.Markup).Contains("Pier").And.Contains("Marina · advisory").And.Contains("Loading details...");

        gate.SetResult(Detail("<b>deep</b>\nwater"));
        cut.WaitForState(() => cut.Markup.Contains("Services"));

        await Assert.That(cut.FindAll("b")).IsEmpty();
        await Assert.That(cut.FindAll("br")).Count().IsEqualTo(1);
        await Assert.That(cut.Markup).DoesNotContain("Loading");
    }

    [Test]
    [Arguments(404, "No details.")]
    [Arguments(503, "Details could not be loaded.")]
    public async Task A_Failure_Offers_Another_Try(int status, string says)
    {
        var api = new FakeCrowsNestNotesApi
        {
            Detail = (_, _) => Task.FromResult(ApiResult<CrowsNestDetail>.Fail(statusCode: status)),
        };
        var (ctx, cut) = Render(api, Popup());
        using var _ = ctx;
        await Assert.That(cut.Markup).Contains(says);

        api.Detail = (_, _) => Task.FromResult(Detail("open"));
        cut.Find(".crows-nest-retry").Click();

        await Assert.That(cut.Markup).Contains("open").And.DoesNotContain(says);
    }

    [Test]
    public async Task Only_Another_Point_Loads_Again()
    {
        var api = new FakeCrowsNestNotesApi();
        var (ctx, cut) = Render(api, Popup("a"));
        using var _ = ctx;

        cut.Render(p => p.Add(x => x.Popup, Popup("a", FakeCrowsNestNotesApi.Point("a", name: "Renamed"))));
        await Assert.That(api.DetailIds).IsEquivalentTo(["a"]);
        await Assert.That(cut.Markup).Contains("Renamed");

        cut.Render(p => p.Add(x => x.Popup, Popup("b")));
        await Assert.That(api.DetailIds).IsEquivalentTo(["a", "b"]);
    }

    [Test]
    public async Task A_Late_Answer_Does_Not_Replace_Another_Points()
    {
        var gates = new Dictionary<string, TaskCompletionSource<ApiResult<CrowsNestDetail>>>
        {
            ["a"] = new(),
            ["b"] = new(),
        };
        var api = new FakeCrowsNestNotesApi { Detail = (id, _) => gates[id].Task };
        var (ctx, cut) = Render(api, Popup("a"));
        using var _ = ctx;
        cut.Render(p => p.Add(x => x.Popup, Popup("b")));

        gates["b"].SetResult(Detail("clearance of b"));
        cut.WaitForState(() => cut.Markup.Contains("clearance of b"));
        await cut.InvokeAsync(() => gates["a"].SetResult(Detail("clearance of a")));

        await Assert.That(cut.Markup).Contains("clearance of b").And.DoesNotContain("clearance of a");
    }

    [Test]
    public async Task Without_A_Credit_The_Sources_Are_Named()
    {
        var point = FakeCrowsNestNotesApi.Point("a", sources: "activecaptain,noaa");
        var (ctx, cut) = Render(new FakeCrowsNestNotesApi(), Popup(point: point));
        using var _ = ctx;

        await Assert.That(cut.Find(".marine-poi-popup-source").TextContent.Trim()).IsEqualTo("Source: activecaptain, noaa");
    }

    [Test]
    public async Task Closing_Cancels_The_Load()
    {
        CancellationToken token = default;
        var api = new FakeCrowsNestNotesApi
        {
            Detail = (_, ct) =>
            {
                token = ct;
                return new TaskCompletionSource<ApiResult<CrowsNestDetail>>().Task;
            },
        };
        var (ctx, _) = Render(api, Popup());

        await ctx.DisposeAsync();

        await Assert.That(token.IsCancellationRequested).IsTrue();
    }

    [Test]
    public async Task A_Newer_Schema_Says_So()
    {
        var api = new FakeCrowsNestNotesApi { Detail = (_, _) => Task.FromResult(Detail("hidden", isNewer: true)) };
        var (ctx, cut) = Render(api, Popup());
        using var _ = ctx;

        await Assert.That(cut.Markup).Contains("Update Ona").And.DoesNotContain("hidden");
    }

    [Test]
    public async Task The_Credit_Is_The_List_Entrys_And_A_Twin_Adds_What_Osm_Says()
    {
        var point = FakeCrowsNestNotesApi.Point("a", name: "Pier") with
        {
            Attribution = "OpenStreetMap contributors",
            Url = "javascript:alert(1)",
        };
        var twin = new MarinePoiPayload("n5", MarinePoiCategory.Marina, 40.5, -74.5, "Old Pier",
            new Dictionary<string, string> { ["vhf_channel"] = "72" });
        var (ctx, cut) = Render(new FakeCrowsNestNotesApi(), Popup(point: point, twin: twin));
        using var _ = ctx;

        await Assert.That(cut.Find(".marine-poi-popup-source:not(:has(a))").TextContent.Trim())
            .IsEqualTo("OpenStreetMap contributors");
        await Assert.That(cut.Markup).Contains("Old Pier").And.Contains("72").And.DoesNotContain("View at source");
        await Assert.That(cut.Find("a").GetAttribute("href")).IsEqualTo("https://www.openstreetmap.org/node/5");
    }
}
