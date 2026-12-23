using System.Globalization;

namespace OnaPlotter.Services.Bench;

/// <summary>One line of the results card: what was measured and its value.</summary>
public sealed record BenchSummaryRow(string Label, string Value);

/// <summary>
/// The headline numbers of a <see cref="BenchResult"/> as the results
/// card shows them on the device, in the order of the threshold table
/// of <c>docs/bakeoff/decision.md</c>, so the helm can read a run at a glance before copying the
/// JSON. Only rows the run measured appear; a measurement that was not
/// taken reads "not measured", never 0.
/// <para>Example (a Leaflet loop): "FPS p50 / p5" -> "59.9 / 52.1",
/// "Pan p95" -> "24 ms", "Context loss" absent.</para>
/// </summary>
public static class BenchSummary
{
    private const string NotMeasured = "not measured";

    public static IReadOnlyList<BenchSummaryRow> Rows(BenchResult r)
    {
        var rows = new List<BenchSummaryRow>();
        if (r.PreviousRunInterruptedUtc is DateTimeOffset cut)
            rows.Add(new("Previous run", $"did not finish (started {cut.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}): reloaded or killed"));
        if (r.Frames is { } f)
        {
            rows.Add(new("FPS p50 / p5", $"{Num(f.FpsP50)} / {Num(f.FpsP5)}"));
            rows.Add(new("Long frames > 100 ms / min", Num(f.LongOver100PerMinute, "0.0")));
            if (f.Truncated == true) rows.Add(new("Frames", "TRUNCATED: the run outlasted its sampler; do not compare"));
            if (r.CameraTurned == false) rows.Add(new("Camera", "north-up only: compare with north-up rows"));
        }
        if (r.InputToPhoton is { } input)
        {
            rows.Add(new("Pan p95", Latency(input.Pan)));
            rows.Add(new("Pinch p95", Latency(input.Pinch)));
        }
        rows.Add(new("Alarm evaluation max", Ms(r.AlarmEvalMaxMs, "0.0")));
        rows.Add(new("Cold start", r.ColdStartMs is null ? NotMeasured : $"{Ms(r.ColdStartMs)} (SW {(r.SwState == BenchSwState.Warm ? "warm" : "cold")})"));
        if (r.Mode == BenchRunMode.Loop) rows.Add(new("Zoom jump, 3 levels", Ms(r.ZoomJumpFirstFullFrameMs)));
        if (r.Mode == BenchRunMode.CtxLoss) rows.Add(new("Context loss", ContextLoss(r)));
        if (r.MemorySamples.Count > 0) rows.Add(new("Memory at end", Memory(r.MemorySamples[^1])));
        rows.Add(new("Radar painting", r.RadarOverlaysLive switch { true => "yes", false => "no", null => NotMeasured }));
        if (r.ConsoleErrors > 0) rows.Add(new("Console errors", r.ConsoleErrors.ToString(CultureInfo.InvariantCulture)));
        return rows;
    }

    private static string Latency(LatencyStats s)
    {
        if (s.P95Failed) return $"FAILED: {s.Timeouts} of {s.Count + s.Timeouts} timed out";
        return s.P95Ms is null ? NotMeasured : Ms(s.P95Ms);
    }

    private static string ContextLoss(BenchResult r)
    {
        if (r.ContextLossApplicable == false) return "not applicable (no GPU context)";
        if (r.ContextLoss is not { Count: > 0 } cycles) return NotMeasured;
        double? fallback = Max(cycles, c => c.FallbackMs);
        double? full = Max(cycles, c => c.FullPictureMs);
        int missed = 0;
        foreach (var c in cycles) if (c.FullPictureMs is null) missed++;
        string text = $"{cycles.Count} cycles: fallback max {Ms(fallback)}, full picture max {Ms(full)}";
        return missed == 0 ? text : $"{text}, {missed} never came back";
    }

    private static double? Max(IReadOnlyList<ContextLossCycle> cycles, Func<ContextLossCycle, double?> value)
    {
        double? max = null;
        foreach (var c in cycles)
        {
            if (value(c) is double v && (max is null || v > max)) max = v;
        }
        return max;
    }

    private static string Memory(MemorySample m)
    {
        var parts = new List<string>(4);
        if (m.UaSpecificBytes is long ua) parts.Add($"{Mb(ua)} page");
        if (m.JsHeapBytes is long heap) parts.Add($"{Mb(heap)} JS heap");
        if (m.TextureBytes is long tex) parts.Add($"{Mb(tex)} textures");
        if (m.ProcessRssBytes is long rss) parts.Add($"{Mb(rss)} process");
        return parts.Count == 0 ? "enter the process memory below" : string.Join(", ", parts);
    }

    private static string Mb(long bytes) =>
        (bytes / (double)BenchResult.BytesPerMb).ToString("0", CultureInfo.InvariantCulture) + " MB";

    private static string Num(double? v, string format = "0.0") =>
        v is double d ? d.ToString(format, CultureInfo.InvariantCulture) : NotMeasured;

    private static string Ms(double? v, string format = "0") =>
        v is double d ? d.ToString(format, CultureInfo.InvariantCulture) + " ms" : NotMeasured;
}
