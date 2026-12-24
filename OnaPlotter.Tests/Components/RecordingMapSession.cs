using OnaPlotter.Engine;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests.Components;

/// <summary><see cref="IMapEngineSession"/> around <paramref name="engine"/>
/// that notes every call to its surfaces in
/// <paramref name="recorder"/> and passes it on.</summary>
internal sealed class RecordingMapSession(IMapEngineSession engine, ChartCallRecorder recorder) : IMapEngineSession
{
    public IMapEngineSession Engine { get; } = engine;

    public IMapControlsJs Controls => field ??= recorder.Surface(Engine.Controls);
    public IMapAisJs Ais => field ??= recorder.Surface(Engine.Ais);
    public IMapOverlaysJs Overlays => field ??= recorder.Surface(Engine.Overlays);
    public IMapResourceJs Resources => field ??= recorder.Surface(Engine.Resources);
    public IMapRouteJs Route => field ??= recorder.Surface(Engine.Route);
    public IMapAnchorJs Anchor => field ??= recorder.Surface(Engine.Anchor);
    public IMapMarinePoiJs MarinePoi => field ??= recorder.Surface(Engine.MarinePoi);
    public IMapEditJs Edit => field ??= recorder.Surface(Engine.Edit);
    public IMapEngineHealth Health => Engine.Health;
    public IMapTestApi TestApi => Engine.TestApi;

    public Task InitAsync(MapInitRequest request) => Engine.InitAsync(request);
    public void AttachRadarHost() => Engine.AttachRadarHost();
    public bool Reinit() => Engine.Reinit();
    public void MarkDisposed() => Engine.MarkDisposed();
    public ValueTask TeardownAsync() => Engine.TeardownAsync();
}
