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
/// Pins the Settings page's chart-engine picker: every engine is listed;
/// re-picking the current engine or an unknown value does nothing; a
/// valid pick clears the boot counter, then stores the engine, then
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

        public Task<bool> SetMapEngineBootAttemptsAsync(int value)
        {
            log.Add($"attempts:{value}");
            MapEngineBootAttempts = value;
            return Task.FromResult(true);
        }
    }

    private sealed record Rig(BunitContext Ctx, IRenderedComponent<MapEnginePicker> Cut, List<string> Log,
        BunitNavigationManager Nav) : IDisposable
    {
        public void Dispose() => Ctx.Dispose();
    }

    private static Rig Make(MapEngineKind persisted = MapEngineKind.Leaflet)
    {
        var ctx = new BunitContext();
        var log = new List<string>();
        ctx.Services.AddSingleton<IMapEngineSettings>(new RecordingEngineSettings(log, persisted));
        var nav = ctx.Services.GetRequiredService<BunitNavigationManager>();
        nav.NavigateTo("settings");
        nav.LocationChanged += (_, e) => log.Add($"navigate:{e.Location}");
        var cut = ctx.Render<MapEnginePicker>();
        return new Rig(ctx, cut, log, nav);
    }

    [Test]
    public async Task Lists_Every_Engine_By_Name()
    {
        using var rig = Make();

        var options = rig.Cut.FindAll("#map-engine option");

        await Assert.That(options.Select(o => (o.GetAttribute("value") ?? "", o.TextContent.Trim())))
            .IsEquivalentTo([("leaflet", "Leaflet"), ("gl", "WebGL (Ona engine)")],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(options.Any(o => o.HasAttribute("disabled"))).IsFalse();
    }

    [Test]
    public async Task Shows_The_Persisted_Engine()
    {
        using var rig = Make(MapEngineKind.Gl);

        await Assert.That(rig.Cut.Find("#map-engine").GetAttribute("value")).IsEqualTo("gl");
    }

    [Test]
    [Arguments("leaflet")]
    [Arguments("webgpu")]
    [Arguments("")]
    public async Task Current_Or_Unknown_Picks_Are_Ignored(string value)
    {
        using var rig = Make(MapEngineKind.Leaflet);

        await rig.Cut.Find("#map-engine").ChangeAsync(new ChangeEventArgs { Value = value });

        await Assert.That(rig.Log).IsEmpty();
        await Assert.That(rig.Nav.History.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Valid_Pick_Clears_The_Counter_Then_Stores_The_Engine_Then_Reloads()
    {
        using var rig = Make(MapEngineKind.Leaflet);

        await rig.Cut.Find("#map-engine").ChangeAsync(new ChangeEventArgs { Value = "gl" });

        await Assert.That(rig.Log).IsEquivalentTo(
            ["attempts:0", "engine:gl", "navigate:http://localhost/settings"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var reload = rig.Nav.History.First();
        await Assert.That(reload.Uri).IsEqualTo("http://localhost/settings");
        await Assert.That(reload.Options.ForceLoad).IsTrue();
    }
}
