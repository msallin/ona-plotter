using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the stored spelling of <see cref="MapEngineKind"/>, that unknown
/// text reads as Leaflet, and the <c>?mapEngine=</c> URL override parse.
/// </summary>
public class MapEngineKindTests
{
    [Test]
    [Arguments(MapEngineKind.Leaflet, "leaflet")]
    [Arguments(MapEngineKind.Gl, "gl")]
    public async Task Stored_Spelling_RoundTrips(MapEngineKind kind, string stored)
    {
        await Assert.That(MapEngine.ToStored(kind)).IsEqualTo(stored);
        await Assert.That(MapEngine.Parse(stored)).IsEqualTo(kind);
    }

    [Test]
    public async Task Every_Kind_Has_A_Stored_Spelling_And_A_Display_Name()
    {
        foreach (var kind in Enum.GetValues<MapEngineKind>())
        {
            await Assert.That(MapEngine.ToStored(kind)).IsNotEmpty();
            await Assert.That(MapEngine.DisplayName(kind)).IsNotEmpty();
            await Assert.That(MapEngine.TryParse(MapEngine.ToStored(kind), out var back)).IsTrue();
            await Assert.That(back).IsEqualTo(kind);
        }
    }

    [Test]
    public async Task Undefined_Kind_Throws()
    {
        await Assert.That(() => MapEngine.ToStored((MapEngineKind)99)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => MapEngine.DisplayName((MapEngineKind)99)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(" GL ", MapEngineKind.Gl)]
    [Arguments("LEAFLET", MapEngineKind.Leaflet)]
    public async Task Parse_Ignores_Case_And_Surrounding_Whitespace(string text, MapEngineKind expected)
    {
        await Assert.That(MapEngine.Parse(text)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("leaflet2")]
    [Arguments("webgpu")]
    [Arguments("0")]
    public async Task Unknown_Or_Missing_Text_Reads_As_Leaflet(string? text)
    {
        await Assert.That(MapEngine.TryParse(text, out var kind)).IsFalse();
        await Assert.That(kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(MapEngine.Parse(text)).IsEqualTo(MapEngineKind.Leaflet);
    }

    [Test]
    [Arguments("https://boat.local/map?focus=route:1&mapEngine=gl&glSoftware=1", true, "https://boat.local/map?focus=route%3a1&mapEngine=leaflet&engineFailed=1")]
    [Arguments("https://boat.local/map?mapEngine=gl", true, "https://boat.local/map?mapEngine=leaflet&engineFailed=1")]
    [Arguments("https://boat.local/map", false, "https://boat.local/map?mapEngine=leaflet&rollback=1&engineFailed=1")]
    [Arguments("https://boat.local/map?focus=a", false, "https://boat.local/map?focus=a&mapEngine=leaflet&rollback=1&engineFailed=1")]
    public async Task The_Leaflet_Fallback_Address_Always_Asks_For_Leaflet(string uri, bool fromOverride, string expected)
    {
        string fallback = MapEngine.LeafletFallbackUri(uri, fromOverride);

        await Assert.That(fallback).IsEqualTo(expected);
        // Leaflet by name, so a saved GL choice cannot loop; only a failed
        // saved choice rolls the setting back.
        await Assert.That(MapEngine.FromQuery(fallback)).IsEqualTo(new MapEngineOverride(MapEngineKind.Leaflet, Rollback: !fromOverride, AfterFailure: true));
    }

    [Test]
    [Arguments("https://boat.local/map?mapEngine=leaflet", MapEngineKind.Leaflet)]
    [Arguments("https://boat.local/signalk-onaplotter/map?focus=route:1&mapEngine=GL", MapEngineKind.Gl)]
    [Arguments("http://localhost:5282/map?mapengine=gl", MapEngineKind.Gl)]
    public async Task Query_Override_Names_An_Engine(string uri, MapEngineKind expected)
    {
        await Assert.That(MapEngine.FromQuery(uri)).IsEqualTo(new MapEngineOverride(expected));
    }

    [Test]
    [Arguments("https://boat.local/map?mapEngine=leaflet&rollback=1", true)]
    [Arguments("https://boat.local/map?rollback=1&mapEngine=Leaflet", true)]
    [Arguments("https://boat.local/map?mapEngine=leaflet", false)]
    [Arguments("https://boat.local/map?mapEngine=leaflet&rollback=0", false)]
    [Arguments("https://boat.local/map?mapEngine=leaflet&rollback=true", false)]
    public async Task Rollback_Is_Only_The_Explicit_Flag_On_Leaflet(string uri, bool rollback)
    {
        await Assert.That(MapEngine.FromQuery(uri)).IsEqualTo(new MapEngineOverride(MapEngineKind.Leaflet, rollback, AfterFailure: false));
    }

    [Test]
    public async Task Rollback_Flag_Beside_Another_Engine_Is_No_Rollback()
    {
        await Assert.That(MapEngine.FromQuery("https://boat.local/map?mapEngine=gl&rollback=1"))
            .IsEqualTo(new MapEngineOverride(MapEngineKind.Gl));
        await Assert.That(MapEngine.FromQuery("https://boat.local/map?rollback=1")).IsNull();
    }

    [Test]
    [Arguments("https://boat.local/map?mapEngine=leaflet&rollback=1", "https://boat.local/map?mapEngine=leaflet")]
    [Arguments("https://boat.local/signalk-onaplotter/map?rollback=1&mapEngine=leaflet&focus=route%3A1",
        "https://boat.local/signalk-onaplotter/map?mapEngine=leaflet&focus=route%3a1")]
    [Arguments("https://boat.local/map?mapEngine=leaflet&engineFailed=1", "https://boat.local/map?mapEngine=leaflet")]
    [Arguments("https://boat.local/map?mapEngine=leaflet", "https://boat.local/map?mapEngine=leaflet")]
    [Arguments("not a uri", "not a uri")]
    public async Task WithoutOneStartFlags_Drops_Only_The_Flags(string uri, string expected)
    {
        await Assert.That(MapEngine.WithoutOneStartFlags(uri)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("https://boat.local/map")]
    [Arguments("https://boat.local/map?focus=route:1")]
    [Arguments("https://boat.local/map?mapEngine=")]
    [Arguments("https://boat.local/map?mapEngine=webgpu")]
    [Arguments("not a uri")]
    public async Task Missing_Or_Unknown_Override_Is_Null(string uri)
    {
        await Assert.That(MapEngine.FromQuery(uri)).IsNull();
    }
}
