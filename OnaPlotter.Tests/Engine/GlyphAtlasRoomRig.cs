using System.Globalization;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// A label atlas in an engine at a device ratio of 1, on a GPU whose largest
/// texture the test picks, so that a few dozen labels fill it.
/// </summary>
internal sealed record GlyphAtlasRoomRig(FakeGlBridge Bridge, GlyphAtlas Glyphs, GlEngineHost Host, RecordingLogger<GlyphAtlas> Log)
{
    public static GlyphAtlasRoomRig Make(int maxAtlasSize)
    {
        var bridge = new FakeGlBridge { MaxAtlasSizePx = maxAtlasSize, Dpr = 1 };
        var log = new RecordingLogger<GlyphAtlas>();
        var glyphs = new GlyphAtlas(bridge, log);
        var host = new GlEngineHost(bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
            log, 0, 20, gridPhaseMs: 0, labelMetrics: null,
            labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
        glyphs.Attach(host);
        host.Mount("map");
        host.Camera.JumpTo(Projection.ToWorld(50.8, -1.3), 14, 0);
        bridge.Settle();
        return new GlyphAtlasRoomRig(bridge, glyphs, host, log);
    }

    public void Offer(FakeLabelSource source, LabelCandidate[] names)
    {
        source.Set(names);
        Host.RequestFrame();
    }

    public int Warnings => Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("atlas is full", StringComparison.Ordinal));

    public bool Held(LabelCandidate name) => Glyphs.TryMeasure(name.Text, name.Look, out _, out _);

    /// <summary>The frame time a compaction or trial is due at.</summary>
    public double? DueAt => ((IWakeSource)Glyphs).NextWakeMs;

    /// <summary>Leaves the engine to rest: every wake it arms fires.
    /// Throws when they never end.</summary>
    public void Rest()
    {
        Bridge.Settle(max: 300);
        for (int wakes = 0; Bridge.WakeDueAt is not null; wakes++)
        {
            if (wakes > 60) throw new InvalidOperationException("the atlas keeps arming wakes");
            Bridge.FireWake();
            Bridge.Settle(max: 300);
        }
    }

    /// <summary>One frame, and the wake that is due by then.</summary>
    public void Step(double ms)
    {
        Bridge.Frame(ms);
        if (Bridge.WakeDueAt is { } due && due <= Bridge.Clock && !Bridge.FrameRequested) Bridge.FireWake();
    }

    /// <summary>The live names the atlas holds no slot for.</summary>
    public string[] Out(IEnumerable<LabelCandidate> names) =>
        names.Where(n => !Glyphs.TryMeasure(n.Text, n.Look, out _, out _)).Select(n => n.Text).ToArray();

    /// <summary>How many live labels a rebuild leaves out (a theme
    /// change: every one packed afresh).</summary>
    public int OutAfterRebuild()
    {
        Glyphs.ThemeChanged();
        Bridge.Settle(max: 200);
        return Glyphs.LeftOutCount;
    }

    public static LabelCandidate Name(GlEngineHost host, long key, string text) =>
        new(key, host.Camera.ScreenToWorld(new ScreenPoint(400, 300)), 0, 0, LabelAlign.Center, LabelPriority.NamedVessel,
            LabelLook.Name, text, 0);

    public static string Text(long key, string more) => "V" + key.ToString(CultureInfo.InvariantCulture) + more;

    /// <summary>A name, or for a Danger or Warn label with an even key its
    /// two-line chip, which is taller.</summary>
    public static LabelCandidate Mixed(GlEngineHost host, long key, string text, LabelPriority priority)
    {
        var name = Name(host, key, text) with { Priority = priority };
        return key % 2 != 0 ? name : priority switch
        {
            LabelPriority.Danger => name with { Look = LabelLook.CpaDanger, Text = text + "\n1.0" },
            LabelPriority.Warn => name with { Look = LabelLook.CpaWarn, Text = text + "\n1.0" },
            _ => name,
        };
    }
}
