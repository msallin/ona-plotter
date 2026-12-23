namespace OnaPlotter.Services.Bench;

/// <summary>
/// The build a bench result was measured on (<see cref="BenchResult.Build"/>):
/// the stamped commit, the configuration, and whether the .NET code runs
/// AOT-compiled or interpreted. The runtime comes from the build itself
/// (<c>ONA_AOT</c>, defined in <c>OnaPlotter.csproj</c> whenever
/// <c>RunAOTCompilation</c> is on), so a Release published with
/// <c>-p:RunAOTCompilation=false</c> reads as interpreted.
/// </summary>
public static class BenchBuildInfo
{
    public static BenchBuild Current { get; } = new(BuildInfo.CommitHash, Configuration, Runtime);

    private const string Configuration =
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    private const BenchRuntime Runtime =
#if ONA_AOT
        BenchRuntime.Aot;
#else
        BenchRuntime.Interpreted;
#endif
}
