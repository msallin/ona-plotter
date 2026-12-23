using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using OnaPlotter.Components.Settings;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the Settings page's chart-engine picker: every engine is listed
/// and the ones this build cannot boot are disabled; re-picking the
/// current engine, an unavailable one or an unknown value does nothing;
/// a valid pick clears the boot counter, then stores the engine, then
/// reloads the app.
/// </summary>
public class MapEnginePickerTests
{
    /// <summary>Records each write and the navigation in one ordered log.</summary>
    private sealed class RecordingEngineSettings(List<string> log, MapEngineKind engine) : IMapEngineSettings
    {
        public MapEngineKind MapEngine { get; private set; } = engine;
        public int MapEngineBootAttempts { get; private set; } = 1;

        public Task SetMapEngineAsync(MapEngineKind value)
        {
            log.Add($"engine:{OnaPlotter.Services.Js.MapEngine.ToStored(value)}");
            MapEngine = value;
            return Task.CompletedTask;
        }

        public Task SetMapEngineQuietAsync(MapEngineKind value)
        {
            log.Add($"engineQuiet:{OnaPlotter.Services.Js.MapEngine.ToStored(value)}");
            MapEngine = value;
            return Task.CompletedTask;
        }

        public Task SetMapEngineBootAttemptsAsync(int value)
        {
            log.Add($"attempts:{value}");
            MapEngineBootAttempts = value;
            return Task.CompletedTask;
        }
    }

    private sealed record Rig(BunitContext Ctx, IRenderedComponent<MapEnginePicker> Cut, List<string> Log,
        BunitNavigationManager Nav) : IDisposable
    {
        public void Dispose() => Ctx.Dispose();
    }

    private static Rig Make(MapEngineKind persisted = MapEngineKind.Leaflet,
        Func<MapEngineKind, bool>? isAvailable = null)
    {
        var ctx = new BunitContext();
        var log = new List<string>();
        ctx.Services.AddSingleton<IMapEngineSettings>(new RecordingEngineSettings(log, persisted));
        var nav = ctx.Services.GetRequiredService<BunitNavigationManager>();
        nav.NavigateTo("settings");
        nav.LocationChanged += (_, e) => log.Add($"navigate:{e.Location}");
        var cut = ctx.Render<MapEnginePicker>(p =>
        {
            if (isAvailable is not null) p.Add(x => x.IsAvailable, isAvailable);
        });
        return new Rig(ctx, cut, log, nav);
    }

    private static bool LeafletAndGl(MapEngineKind kind) => kind is MapEngineKind.Leaflet or MapEngineKind.Gl;

    [Test]
    public async Task Lists_Every_Engine_And_Disables_The_Unavailable_Ones()
    {
        using var rig = Make(isAvailable: LeafletAndGl);

        var options = rig.Cut.FindAll("#map-engine option");

        await Assert.That(options.Select(o => o.GetAttribute("value") ?? ""))
            .IsEquivalentTo(Enum.GetValues<MapEngineKind>().Select(MapEngine.ToStored),
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(options.Where(o => o.HasAttribute("disabled")).Select(o => o.GetAttribute("value") ?? ""))
            .IsEquivalentTo(["maplibre"]);
        await Assert.That(options.Single(o => o.GetAttribute("value") == "maplibre").TextContent)
            .Contains("(not in this build)");
    }

    /// <summary>Pins today's build on purpose: Leaflet and GL can boot
    /// (GL on the History page only, which its option says), MapLibre
    /// cannot. When an engine reaches another page or MapLibre ships, this
    /// test must change with it; the picker rules themselves are covered
    /// above with an injected availability.</summary>
    [Test]
    public async Task This_Build_Offers_Leaflet_And_Gl_For_History()
    {
        using var rig = Make();

        var options = rig.Cut.FindAll("#map-engine option");
        var enabled = options.Where(o => !o.HasAttribute("disabled"));

        await Assert.That(enabled.Select(o => o.GetAttribute("value") ?? "")).IsEquivalentTo(["leaflet", "gl"]);
        await Assert.That(options.Single(o => o.GetAttribute("value") == "gl").TextContent).Contains("(History only)");
        await Assert.That(options.Single(o => o.GetAttribute("value") == "leaflet").TextContent.Trim()).IsEqualTo("Leaflet");
    }

    [Test]
    public async Task Shows_The_Persisted_Engine()
    {
        using var rig = Make(MapEngineKind.Gl, LeafletAndGl);

        await Assert.That(rig.Cut.Find("#map-engine").GetAttribute("value")).IsEqualTo("gl");
    }

    [Test]
    [Arguments("leaflet")]
    [Arguments("maplibre")]
    [Arguments("webgpu")]
    [Arguments("")]
    public async Task Current_Unavailable_Or_Unknown_Picks_Are_Ignored(string value)
    {
        using var rig = Make(MapEngineKind.Leaflet, LeafletAndGl);

        await rig.Cut.Find("#map-engine").ChangeAsync(new ChangeEventArgs { Value = value });

        await Assert.That(rig.Log).IsEmpty();
        await Assert.That(rig.Nav.History.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Valid_Pick_Clears_The_Counter_Then_Stores_The_Engine_Then_Reloads()
    {
        using var rig = Make(MapEngineKind.Leaflet, LeafletAndGl);

        await rig.Cut.Find("#map-engine").ChangeAsync(new ChangeEventArgs { Value = "gl" });

        await Assert.That(rig.Log).IsEquivalentTo(
            ["attempts:0", "engine:gl", "navigate:http://localhost/settings"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var reload = rig.Nav.History.First();
        await Assert.That(reload.Uri).IsEqualTo("http://localhost/settings");
        await Assert.That(reload.Options.ForceLoad).IsTrue();
    }
}
