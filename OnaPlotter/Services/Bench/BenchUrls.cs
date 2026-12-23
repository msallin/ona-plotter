using System.Globalization;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Bench;

/// <summary>One bench run as a link: what it measures and its address,
/// relative to the app's base (it works under <c>/signalk-onaplotter/</c>).</summary>
public sealed record BenchLink(string Label, string Href);

/// <summary>
/// The bench run addresses (<see cref="BenchRequest"/>) and the set of
/// runs one device takes for one engine, so the helm iPad (an installed
/// app has no address bar) and the Pi start each run with one tap from
/// Settings, and docs/bakeoff/README.md lists the same addresses.
/// <para>Example: <c>Of(BenchPage.History, BenchRunMode.Loop, "helm-ipad", 2, MapEngineKind.Leaflet)</c>
/// -> <c>history?bench=loop&amp;device=helm-ipad&amp;run=2&amp;mapEngine=leaflet</c>.</para>
/// </summary>
public static class BenchUrls
{
    /// <summary>Loop runs per page, for the plan's best of three.</summary>
    public const int LoopRuns = 3;

    public static string Of(BenchPage page, BenchRunMode mode, string device, int run, MapEngineKind engine)
    {
        string path = page switch
        {
            BenchPage.History => "history",
            BenchPage.Map => "map",
            _ => throw new ArgumentOutOfRangeException(nameof(page), page, null),
        };
        string modeName = mode switch
        {
            BenchRunMode.Loop => "loop",
            BenchRunMode.Soak => "soak",
            BenchRunMode.CtxLoss => "ctxloss",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
        };
        return string.Create(CultureInfo.InvariantCulture,
            $"{path}?{BenchRequest.ModeParameter}={modeName}&{BenchRequest.DeviceParameter}={BenchRequest.DeviceName(device)}&{BenchRequest.RunParameter}={run}&{MapEngine.QueryParameter}={MapEngine.ToStored(engine)}");
    }

    /// <summary>Every run a device takes for <paramref name="engine"/>:
    /// History loop x3 (north-up on Leaflet, turning on an engine that can
    /// turn the History map), the chart page loop x3 for Leaflet only (its
    /// rotation baseline; other engines turn on History), the 30-minute
    /// History soak, and the History context-loss run (recorded as not
    /// applicable on Leaflet).</summary>
    public static IReadOnlyList<BenchLink> RunsFor(string device, MapEngineKind engine)
    {
        var links = new List<BenchLink>(2 * LoopRuns + 2);
        for (int run = 1; run <= LoopRuns; run++)
            links.Add(new($"History loop, run {run}", Of(BenchPage.History, BenchRunMode.Loop, device, run, engine)));
        if (engine == MapEngineKind.Leaflet)
        {
            for (int run = 1; run <= LoopRuns; run++)
                links.Add(new($"Chart page loop (rotation), run {run}", Of(BenchPage.Map, BenchRunMode.Loop, device, run, engine)));
        }
        links.Add(new("History soak, 30 min", Of(BenchPage.History, BenchRunMode.Soak, device, 1, engine)));
        links.Add(new("History context loss", Of(BenchPage.History, BenchRunMode.CtxLoss, device, 1, engine)));
        return links;
    }
}
