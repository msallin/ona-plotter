using System.Globalization;

namespace OnaPlotter.Services.Bench;

/// <summary>
/// Names a <see cref="BenchResult"/> as the file it is committed as under
/// <c>docs/bakeoff/</c> (and the key it is posted under on the server):
/// <c>&lt;engine&gt;-&lt;device&gt;-&lt;date&gt;-&lt;page&gt;-&lt;mode&gt;-r&lt;run&gt;</c>, the date
/// being the run's UTC start day.
/// <para>Example: a Leaflet loop on the History page, run 2 on the helm
/// iPad on 2026-12-20 -> <c>leaflet-helm-ipad-2026-12-20-history-loop-r2</c>
/// (<c>.json</c> as a file).</para>
/// </summary>
public static class BenchResultFile
{
    public static string StemOf(BenchResult result)
    {
        string page = result.Page switch
        {
            BenchPage.History => "history",
            BenchPage.Map => "map",
            _ => throw new ArgumentOutOfRangeException(nameof(result), result.Page, null),
        };
        string mode = result.Mode switch
        {
            BenchRunMode.Loop => "loop",
            BenchRunMode.Soak => "soak",
            BenchRunMode.CtxLoss => "ctxloss",
            _ => throw new ArgumentOutOfRangeException(nameof(result), result.Mode, null),
        };
        string day = result.StartedUtc.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // A device name keeps letters, digits, '-', '_' and '.'
        // (BenchRequest); '.' would read as an extension or a key path.
        string device = result.Device.Replace('.', '-');
        return string.Create(CultureInfo.InvariantCulture, $"{result.Engine}-{device}-{day}-{page}-{mode}-r{result.Run}");
    }

    public static string FileNameOf(BenchResult result) => StemOf(result) + ".json";
}
