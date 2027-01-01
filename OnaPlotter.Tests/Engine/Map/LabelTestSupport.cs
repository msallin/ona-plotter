using System.Globalization;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>A label source over an array the test rewrites; every
/// <see cref="Set"/> bumps the version, as a real layer does on change.</summary>
internal sealed class FakeLabelSource(params LabelCandidate[] candidates) : ILabelSource
{
    private LabelCandidate[] _candidates = candidates;

    public long LabelVersion { get; private set; } = 1;

    public ReadOnlySpan<LabelCandidate> LabelCandidates => _candidates;

    /// <summary>Up to the last candidate the Danger stage handles, so the
    /// test's order is kept and the prefix is honest; an undefined priority
    /// (an invalid-candidate test) counts as Danger, so the stage sees it.
    /// Set it to test another prefix.</summary>
    public int? DangerCountOverride { get; set; }

    public int DangerCount => DangerCountOverride ?? DangerPrefixOf(_candidates);

    public static int DangerPrefixOf(ReadOnlySpan<LabelCandidate> candidates)
    {
        for (int i = candidates.Length - 1; i >= 0; i--)
        {
            var c = candidates[i];
            if (!Enum.IsDefined(c.Priority) || LabelLayout.IsDangerStage(c)) return i + 1;
        }
        return 0;
    }

    public void Set(params LabelCandidate[] candidates)
    {
        _candidates = candidates;
        LabelVersion++;
    }

    /// <summary>Changes the version without touching the data, as a
    /// source that cannot tell whether its labels moved does.</summary>
    public void Touch() => LabelVersion++;
}

/// <summary>
/// Label metrics that read the size out of the text itself, so a test
/// states each label's box where it builds the candidate and the fake
/// needs no table. Parsing spans allocates nothing.
/// Example: "7|80|14" measures 80 x 14; "MOB" has no size.
/// </summary>
internal sealed class FakeLabelMetrics : ILabelMetrics
{
    /// <summary>The look metrics every look reports: 14 px lines, a 9 px
    /// widest advance, 4 x 2 px padding.</summary>
    public static readonly LabelLookMetrics Look = new(14, 9, 4, 2);

    public long MetricsVersion { get; set; } = 1;

    /// <summary>Padded with spaces so that no text is wider than
    /// <see cref="Look"/>'s estimate of it, as real metrics promise.</summary>
    public static string Text(long key, float width, float height)
    {
        string text = string.Create(CultureInfo.InvariantCulture, $"{key}|{width:R}|{height:R}");
        // A test's broken size (negative, infinite) has no length to match.
        if (!float.IsFinite(width) || width <= 0) return text;
        return text.PadRight((int)Math.Ceiling(width / Look.MaxAdvancePx));
    }

    public LabelLookMetrics LookMetrics(LabelLook look) => Look;

    public bool TryMeasure(string text, LabelLook look, out float widthPx, out float heightPx)
    {
        widthPx = heightPx = 0;
        var rest = text.AsSpan();
        int first = rest.IndexOf('|');
        if (first < 0) return false;
        rest = rest[(first + 1)..];
        int second = rest.IndexOf('|');
        return second >= 0
            && float.TryParse(rest[..second], NumberStyles.Float, CultureInfo.InvariantCulture, out widthPx)
            && float.TryParse(rest[(second + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out heightPx);
    }
}

/// <summary>A clock that moves on by a fixed step every time it is read,
/// so the placer's budget runs out after a known number of reads.</summary>
internal sealed class SteppingTimeProvider(TimeSpan step) : TimeProvider
{
    private long _ticks;

    public TimeSpan Step { get; set; } = step;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        long now = _ticks;
        _ticks += Step.Ticks;
        return now;
    }
}

/// <summary>Obstacles of one box of 20 px at screen point (x, y) of the
/// camera, none once <see cref="IsGone"/>; the test raises the
/// version.</summary>
internal sealed class BoxObstacle(MapCamera camera, double x, double y) : IVersionedObstacles
{
    public long ObstacleVersion { get; set; }

    public bool IsGone { get; set; }

    public void AddObstaclesTo(LabelGrid grid)
    {
        if (IsGone) return;
        var at = camera.WorldToScreen(camera.ScreenToWorld(new ScreenPoint(x, y)));
        grid.Add(new LabelBox(at.X, at.Y, at.X + 20, at.Y + 20, LabelLayout.NoOwner));
    }
}

internal static class LabelTestSupport
{
    /// <summary>Helm iPad in landscape, CSS px.</summary>
    public const double ViewportWidth = 1366, ViewportHeight = 1024;

    /// <summary>Shared metrics for placers whose test never changes their version.</summary>
    public static readonly FakeLabelMetrics Metrics = new();

    /// <summary>A camera over the Solent at harbour zoom.</summary>
    public static MapCamera Camera(double bearingDeg = 0, double devicePixelRatio = 2, double width = ViewportWidth, double height = ViewportHeight)
    {
        var camera = new MapCamera(width, height, devicePixelRatio);
        camera.JumpTo(Projection.ToWorld(50.8, -1.3), 15, bearingDeg);
        return camera;
    }

    /// <summary>A placer on <see cref="Metrics"/>, with no pass interval
    /// unless a test asks for one (the throttle has its own tests).</summary>
    public static LabelPlacer Placer(MapCamera camera, TimeProvider? clock = null, double budgetMs = LabelPlacer.DefaultBudgetMs,
        TimeSpan? minPassInterval = null) =>
        new(camera, Metrics, clock, budgetMs, minPassInterval ?? TimeSpan.Zero);

    /// <summary>A candidate whose anchor is at screen point (x, y) of
    /// <paramref name="camera"/>, with a <paramref name="w"/> by
    /// <paramref name="h"/> label whose top-left corner is
    /// (<paramref name="dx"/>, <paramref name="dy"/>) from the anchor:
    /// right-aligned, shifted down by half its height to land there.</summary>
    public static LabelCandidate At(MapCamera camera, long key, LabelPriority priority, double x, double y,
        float w = 80, float h = 14, float dx = 0, float dy = 0, float symbol = 0) =>
        new(key, camera.ScreenToWorld(new ScreenPoint(x, y)), dx, dy + h / 2, LabelAlign.Right, priority,
            LabelLook.Name, FakeLabelMetrics.Text(key, w, h), symbol);

    /// <summary>A column-major grid of labels on screen that do not
    /// collide, 20 px apart vertically and 100 px horizontally: 10 per
    /// column, or as many as the 14 columns of a 1366 px screen need.</summary>
    public static LabelCandidate[] Grid(MapCamera camera, int count, LabelPriority priority, int keyBase = 0, double top = 20)
    {
        int rows = Math.Max(10, (count + 13) / 14);
        return Enumerable.Range(0, count)
            .Select(i => At(camera, keyBase + i, priority, 20 + (i / rows) * 100, top + (i % rows) * 20))
            .ToArray();
    }

    /// <summary>The box a candidate asks for, by the alignment rules of
    /// <see cref="LabelAlign"/>, worked out independently of the placer.</summary>
    public static (double Left, double Top, double Right, double Bottom) PreferredBox(MapCamera camera, in LabelCandidate c)
    {
        Metrics.TryMeasure(c.Text, c.Look, out float w, out float h);
        var a = camera.WorldToScreen(c.Anchor with { X = Projection.UnwrapNear(c.Anchor.X, camera.Center.X) });
        double x = a.X + c.OffsetXPx, y = a.Y + c.OffsetYPx;
        (double left, double top) = c.Align switch
        {
            LabelAlign.Right => (x, y - h / 2.0),
            LabelAlign.Center => (x - w / 2.0, y - h / 2.0),
            LabelAlign.Above => (x - w / 2.0, y - h),
            _ => throw new ArgumentOutOfRangeException(nameof(c)),
        };
        return (left, top, left + w, top + h);
    }

    /// <summary>The screen box a placed label covers.</summary>
    public static (double Left, double Top, double Right, double Bottom) Box(MapCamera camera, in PlacedLabel p)
    {
        var a = camera.WorldToScreen(p.Anchor);
        return (a.X + p.OffsetX, a.Y + p.OffsetY, a.X + p.OffsetX + p.Width, a.Y + p.OffsetY + p.Height);
    }

    /// <summary>Index of the first label that differs between two
    /// placements (by value; sources by reference), the shorter length when
    /// one is a prefix of the other, or -1 when they are the same. Compared
    /// by hand: an equivalence assertion would walk into the source's
    /// span-returning property by reflection.</summary>
    public static int FirstDifference(PlacedLabel[] actual, PlacedLabel[] expected)
    {
        int n = Math.Min(actual.Length, expected.Length);
        for (int i = 0; i < n; i++)
        {
            if (actual[i] != expected[i]) return i;
        }
        return actual.Length == expected.Length ? -1 : n;
    }

    /// <summary>Runs ticks until the pass is complete; fails after a
    /// generous bound so a pass that stops making progress cannot hang.</summary>
    public static int RunToCompletion(LabelPlacer placer)
    {
        int ticks = 0;
        do
        {
            placer.Tick(0);
            if (++ticks > 100_000) throw new InvalidOperationException("the pass made no progress");
        }
        while (!placer.IsComplete);
        return ticks;
    }
}
