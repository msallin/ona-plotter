using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Services.Bench;

/// <summary>
/// Danger-heavy label scenes for timing <see cref="LabelPlacer"/>'s Danger
/// stage on the devices the bench runs on (the iPad above all), as pure
/// functions of the camera and a fixed seed, so every run places exactly
/// the same scene. The desktop numbers are pinned by
/// <c>LabelPlacerPerfTests</c>; on a device, time <see cref="LabelPlacer.Tick"/>
/// over a camera move with one of these as its only source.
///
/// <para>Both scenes are worst cases far past a real harbour (a handful of
/// alarms): <see cref="AlarmCrowd"/> is <see cref="AlarmTargets"/> targets in
/// CPA alarm inside a <see cref="CrowdSpreadPx"/> square, each with its name
/// and its CPA chip, both Danger; <see cref="OneSpot"/> is
/// <see cref="OneSpotLabels"/> Danger names on a single point.</para>
///
/// <para><b>Desktop reference</b> (Debug build, one Danger-stage frame of a
/// pan, the best of 15 rounds of 21 frames as <c>LabelPlacerPerfTests</c>
/// takes it, 2026 desktop): <see cref="OneSpot"/> median 0.7 ms;
/// <see cref="AlarmCrowd"/> median 1.1 ms. Compare the iPad's numbers
/// against these.</para>
/// </summary>
public static class BenchLabelScenes
{
    /// <summary>Seed of the scenes' generator; a different seed is a
    /// different scene and invalidates comparisons with earlier runs.</summary>
    public const ulong Seed = 42;

    public const int AlarmTargets = 200;
    public const double CrowdSpreadPx = 300;
    public const int OneSpotLabels = 400;

    /// <summary>The AIS marker size the names sit beside, CSS px.</summary>
    public const float SymbolPx = 28;

    /// <summary>Label sizes by estimate, with the chart-label fonts'
    /// metrics, so a scene needs no atlas: the placer's cost does not depend
    /// on where its sizes come from.</summary>
    public static ILabelMetrics Metrics { get; } = new EstimatedMetrics();

    /// <summary>
    /// <see cref="AlarmTargets"/> alarm targets at seeded points of a
    /// <see cref="CrowdSpreadPx"/> square in the middle of the viewport:
    /// target <c>i</c> has its name (key <c>2i</c>, right of its marker) and
    /// its CPA chip (key <c>2i + 1</c>, centred on a seeded point of the same
    /// square, two lines).
    /// </summary>
    public static LabelCandidate[] AlarmCrowd(MapCamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        var rng = new SplitMix64(Seed);
        double x0 = camera.ViewportWidth / 2 - CrowdSpreadPx / 2, y0 = camera.ViewportHeight / 2 - CrowdSpreadPx / 2;
        var result = new LabelCandidate[2 * AlarmTargets];
        for (int i = 0; i < AlarmTargets; i++)
        {
            var target = camera.ScreenToWorld(new ScreenPoint(x0 + rng.NextDouble() * CrowdSpreadPx, y0 + rng.NextDouble() * CrowdSpreadPx));
            var chip = camera.ScreenToWorld(new ScreenPoint(x0 + rng.NextDouble() * CrowdSpreadPx, y0 + rng.NextDouble() * CrowdSpreadPx));
            string name = $"TARGET {i:D3}";
            result[2 * i] = new LabelCandidate(2 * i, target, SymbolPx / 2 + 4, 0, LabelAlign.Right, LabelPriority.Danger,
                LabelLook.Name, name, SymbolPx);
            result[2 * i + 1] = new LabelCandidate(2 * i + 1, chip, 0, 0, LabelAlign.Center, LabelPriority.Danger,
                LabelLook.CpaDanger, $"{name}\n0.{i % 100:D2}nm  T -{i % 30}′", 0);
        }
        return result;
    }

    /// <summary><see cref="OneSpotLabels"/> Danger names right of markers
    /// that all sit at the viewport centre.</summary>
    public static LabelCandidate[] OneSpot(MapCamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        var anchor = camera.ScreenToWorld(camera.ViewportCenter);
        var result = new LabelCandidate[OneSpotLabels];
        for (int i = 0; i < OneSpotLabels; i++)
        {
            result[i] = new LabelCandidate(i, anchor, SymbolPx / 2 + 4, 0, LabelAlign.Right, LabelPriority.Danger,
                LabelLook.Name, $"SART {i:D3} ACTIVE", SymbolPx);
        }
        return result;
    }

    // The 12 px label font and the 11 px chip font, with their pill padding.
    private sealed class EstimatedMetrics : ILabelMetrics
    {
        private static readonly LabelLookMetrics NameLook = new(15, 7.5f, 5, 2);
        private static readonly LabelLookMetrics ChipLook = new(14, 7, 6, 3);

        public long MetricsVersion => 1;

        public LabelLookMetrics LookMetrics(LabelLook look) => look == LabelLook.Name ? NameLook : ChipLook;

        public bool TryMeasure(string text, LabelLook look, out float widthPx, out float heightPx)
        {
            (widthPx, heightPx) = LookMetrics(look).Estimate(text);
            return true;
        }
    }

    // SplitMix64, as in BenchScript: a fixed generator, so a scene is the
    // same on every runtime.
    private struct SplitMix64(ulong seed)
    {
        private ulong _state = seed;

        public double NextDouble()
        {
            ulong z = _state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return (z >> 11) * (1.0 / (1UL << 53));
        }
    }
}
