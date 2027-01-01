using System.Text.RegularExpressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using OnaPlotter.Components.Map;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins <see cref="RelativePlotFallback"/>: the renderer module is loaded
/// and the canvas, root and legend attached on the first render, hidden or
/// not, a failed attach is retried with backoff, and a disposal racing the
/// load leaves nothing attached; while shown, each new picture goes to the
/// canvas once; a JS error on any call is logged once per episode and never
/// reaches the page; the legend names the scale, the fix and AIS state,
/// every beacon and every MOB, with bearings in the helm's true/magnetic
/// preference; the title alone is a polite status; and the fallback's CSS
/// puts it over the chart, under the HUD, controls and alarm tiers, taking
/// the input that lands on it. (That the banner itself stays on top in the
/// real layout is the Map page's Playwright check.)
/// </summary>
public class RelativePlotFallbackTests
{
    private static readonly DateTime Now = TestClock.FixedUtcNow;

    // --- a scriptable JS runtime ---------------------------------------------------

    /// <summary>The script both fakes share: the calls made and a handler
    /// that answers each one (a result, a pending task, a throw). Kept off
    /// the interop types so the BL0016 analyzer doesn't read its helpers as
    /// interop calls.</summary>
    private sealed class Script
    {
        public List<(string Id, object?[] Args)> Calls { get; } = [];
        public Func<string, object?[], Task<object?>> Answer { get; set; } = (_, _) => Task.FromResult<object?>(null);
        public int DisposeCount { get; set; }

        public int Count(string id) => Calls.Count(c => c.Id == id);

        public async ValueTask<T> Run<T>(string id, object?[]? args)
        {
            var a = args ?? [];
            Calls.Add((id, a));
            object? result = await Answer(id, a);
            return result is T t ? t : default!;
        }
    }

    private sealed class FakeModule(Script script) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => script.Run<TValue>(identifier, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            script.Run<TValue>(identifier, args);
        public ValueTask DisposeAsync()
        {
            script.DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Answers <c>import</c> of the renderer with a
    /// <see cref="FakeModule"/>, after <see cref="ImportGate"/>.</summary>
    private sealed class Importer(Script script)
    {
        public Func<Task> ImportGate { get; set; } = () => Task.CompletedTask;

        public async ValueTask<TValue> Import<TValue>(string identifier, object?[]? args)
        {
            // A load after a failed one asks under a URL of its own.
            if (identifier != "import" || args?[0] is not string url || url.Split('#')[0] != RelativePlotFallback.ModulePath)
                throw new InvalidOperationException(identifier);
            script.Calls.Add(("import", args));
            await ImportGate();
            return (TValue)(object)new FakeModule(script);
        }
    }

    private sealed class FakeRuntime(Importer importer) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => importer.Import<TValue>(identifier, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            importer.Import<TValue>(identifier, args);
    }

    private sealed class Rig : IDisposable
    {
        public required BunitContext Ctx { get; init; }
        public required Script Script { get; init; }
        public required Importer Runtime { get; init; }
        public required RecordingLogger<RelativePlotFallback> Log { get; init; }
        public required TimerAwareFakeTimeProvider Time { get; init; }
        public void Dispose() => Ctx.Dispose();

        public IRenderedComponent<RelativePlotFallback> Render(RelativePlotModel model, bool visible) =>
            Ctx.Render<RelativePlotFallback>(p => p.Add(c => c.Model, model).Add(c => c.Visible, visible));

        public double[] Pushed(int n) => (double[])Script.Calls.Where(c => c.Id == "update").ElementAt(n).Args[0]!;
    }

    /// <summary>A rig whose renderer attaches, unless <paramref name="answer"/>
    /// says otherwise per call.</summary>
    private static Rig MakeRig(Func<string, object?[], Task<object?>>? answer = null)
    {
        var script = new Script
        {
            Answer = answer ?? ((id, _) => Task.FromResult<object?>(id == "attach" ? true : null)),
        };
        var runtime = new Importer(script);
        var ctx = new BunitContext();
        var log = new RecordingLogger<RelativePlotFallback>();
        var time = new TimerAwareFakeTimeProvider(new DateTimeOffset(Now));
        ctx.Services.AddSingleton<IJSRuntime>(new FakeRuntime(runtime));
        ctx.Services.AddSingleton<ILogger<RelativePlotFallback>>(log);
        ctx.Services.AddSingleton<TimeProvider>(time);
        return new Rig { Ctx = ctx, Script = script, Runtime = runtime, Log = log, Time = time };
    }

    private static RelativePlotModel Plot(bool ownFix = true, bool fixLost = false, OrientationMode orientation = OrientationMode.North,
        double? mobBearing = null, double mobMeters = 0, TimeSpan? mobAgo = null, double? variationDeg = null)
    {
        var m = new RelativePlotModel(new RecordingLogger<RelativePlotModel>());
        Fill(m, ownFix, fixLost, orientation, mobBearing, mobMeters, mobAgo, variationDeg);
        return m;
    }

    private static void Fill(RelativePlotModel m, bool ownFix = true, bool fixLost = false, OrientationMode orientation = OrientationMode.North,
        double? mobBearing = null, double mobMeters = 0, TimeSpan? mobAgo = null, double? variationDeg = null,
        Action<RelativePlotModel>? more = null)
    {
        const double lat = 54.3, lon = 10.9;
        m.Begin(ownFix ? new RelativePlotOwnShip(lat, lon, new FrameRotation(0.2, 0.25, PositionStale: fixLost),
            variationDeg is double v ? Directions.ShownReference(true, v * Math.PI / 180) : default) : null,
            orientation, Now);
        if (mobBearing is double b)
        {
            var (mLat, mLon) = GeoMath.DestPoint(lat, lon, b * Math.PI / 180, mobMeters);
            m.AddMob(mLat, mLon, mobAgo is TimeSpan ago ? Now - ago : null);
        }
        more?.Invoke(m);
        m.End();
    }

    private static int Warnings(Rig rig, string contains) =>
        rig.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains(contains));

    // --- lifecycle and pushes ------------------------------------------------------

    [Test]
    public async Task Hidden_It_Attaches_Canvas_Root_And_Legend_But_Pushes_Nothing()
    {
        // Ready before any context is lost, which may be offline.
        using var rig = MakeRig();
        var cut = rig.Render(Plot(), visible: false);

        var root = cut.Find(".relative-plot-fallback");
        await Assert.That(root.HasAttribute("hidden")).IsTrue();
        await Assert.That(root.GetAttribute("data-ona-relative-plot")).IsEqualTo("hidden");
        await Assert.That(rig.Script.Count("attach")).IsEqualTo(1);
        var args = rig.Script.Calls.Single(c => c.Id == "attach").Args;
        await Assert.That(args.Length).IsEqualTo(3);
        await Assert.That(args.All(a => a is ElementReference)).IsTrue();
        await Assert.That(rig.Script.Count("update")).IsEqualTo(0);
    }

    [Test]
    public async Task Shown_It_Pushes_Each_New_Picture_Once()
    {
        using var rig = MakeRig();
        var model = Plot(mobBearing: 90, mobMeters: 300);
        var cut = rig.Render(model, visible: true);

        await Assert.That(cut.Find(".relative-plot-fallback").HasAttribute("hidden")).IsFalse();
        await Assert.That(cut.Find(".relative-plot-fallback").GetAttribute("data-ona-relative-plot")).IsEqualTo("shown");
        await Assert.That(rig.Script.Count("update")).IsEqualTo(1);
        await Assert.That(rig.Pushed(0)).IsEquivalentTo(model.Packed.ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);

        // A re-render with the same picture sends nothing.
        cut.Render(p => p.Add(c => c.Visible, true));
        await Assert.That(rig.Script.Count("update")).IsEqualTo(1);

        // The next tick's picture goes out.
        Fill(model, mobBearing: 95, mobMeters: 320);
        cut.Render(p => p.Add(c => c.Model, model));
        await Assert.That(rig.Script.Count("update")).IsEqualTo(2);
        await Assert.That(rig.Pushed(1)).IsEquivalentTo(model.Packed.ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Hiding_Stops_The_Pushes_And_Showing_Again_Re_Pushes_The_Picture()
    {
        using var rig = MakeRig();
        var model = Plot();
        var cut = rig.Render(model, visible: true);

        cut.Render(p => p.Add(c => c.Visible, false));
        Fill(model);
        cut.Render(p => p.Add(c => c.Model, model));
        await Assert.That(rig.Script.Count("update")).IsEqualTo(1);

        // Shown again with the same version: the canvas drew nothing while
        // hidden, so the picture goes out again.
        cut.Render(p => p.Add(c => c.Visible, true));
        await Assert.That(rig.Script.Count("update")).IsEqualTo(2);
    }

    [Test]
    public async Task A_Failed_Attach_Is_Retried_With_Backoff_And_Then_Pushes_The_Picture()
    {
        // The canvas had no 2D context yet (a GPU process restarting), then
        // the module threw once: retried after 1 s and 2 s, logged once.
        int attempts = 0;
        using var rig = MakeRig((id, _) => id switch
        {
            "attach" => ++attempts switch
            {
                1 => Task.FromResult<object?>(false),
                2 => Task.FromException<object?>(new JSException("no canvas yet")),
                _ => Task.FromResult<object?>(true),
            },
            _ => Task.FromResult<object?>(null),
        });
        var cut = rig.Render(Plot(), visible: true);
        await Assert.That(rig.Script.Count("update")).IsEqualTo(0);

        await rig.Time.AdvanceWhenArmedAsync(1, RelativePlotFallback.FirstAttachRetry);
        await rig.Time.AdvanceWhenArmedAsync(2, RelativePlotFallback.FirstAttachRetry * 2);
        await Eventually.Is(() => rig.Script.Count("update") == 1);

        await Assert.That(attempts).IsEqualTo(3);
        await Assert.That(Warnings(rig, "Relative plot")).IsEqualTo(1);
        await Assert.That(cut.Find(".relative-plot-title").TextContent).Contains("relative plot");
    }

    [Test]
    public async Task A_Module_That_Fails_To_Load_Is_Logged_And_Loaded_Again()
    {
        int loads = 0;
        using var rig = MakeRig();
        rig.Runtime.ImportGate = () => ++loads == 1 ? Task.FromException(new JSException("offline")) : Task.CompletedTask;
        rig.Render(Plot(), visible: true);
        await Assert.That(Warnings(rig, "failed to load or attach")).IsEqualTo(1);

        await rig.Time.AdvanceWhenArmedAsync(1, RelativePlotFallback.FirstAttachRetry);
        await Eventually.Is(() => rig.Script.Count("update") == 1);

        await Assert.That(rig.Script.Count("import")).IsEqualTo(2);
    }

    [Test]
    [Arguments(typeof(JSDisconnectedException))]
    [Arguments(typeof(ObjectDisposedException))]
    public async Task A_Page_That_Is_Going_Ends_The_Attach_Quietly(Type thrown)
    {
        Exception gone = thrown == typeof(JSDisconnectedException) ? new JSDisconnectedException("gone") : new ObjectDisposedException("module");
        using var rig = MakeRig((id, _) => id == "attach" ? Task.FromException<object?>(gone) : Task.FromResult<object?>(null));
        rig.Render(Plot(), visible: true);

        await Assert.That(rig.Time.TimersCreated).IsEqualTo(0);
        await Assert.That(Warnings(rig, "Relative plot")).IsEqualTo(0);
    }

    [Test]
    public async Task Disposed_While_Attaching_It_Releases_What_The_Late_Attach_Took()
    {
        // The page switched away while the renderer was still attaching.
        var attachGate = new TaskCompletionSource<object?>();
        using var rig = MakeRig((id, _) => id == "attach" ? attachGate.Task : Task.FromResult<object?>(null));
        var cut = rig.Render(Plot(), visible: true);

        await cut.Instance.DisposeAsync();
        attachGate.SetResult(true);
        await Eventually.Is(() => rig.Script.DisposeCount == 1);

        await Assert.That(rig.Script.Count("detach")).IsEqualTo(1);
        // detach names the canvas it attached, so a newer instance stays.
        var detachArgs = rig.Script.Calls.Single(c => c.Id == "detach").Args;
        await Assert.That(detachArgs.Single()).IsEqualTo(rig.Script.Calls.Single(c => c.Id == "attach").Args[0]);
        await Assert.That(rig.Script.Count("update")).IsEqualTo(0);
    }

    [Test]
    public async Task Disposed_While_The_Module_Loads_It_Never_Attaches()
    {
        var importGate = new TaskCompletionSource();
        using var rig = MakeRig();
        rig.Runtime.ImportGate = () => importGate.Task;
        var cut = rig.Render(Plot(), visible: true);

        await cut.Instance.DisposeAsync();
        importGate.SetResult();
        await Eventually.Is(() => rig.Script.DisposeCount == 1);

        await Assert.That(rig.Script.Count("attach")).IsEqualTo(0);
        await Assert.That(rig.Script.Count("detach")).IsEqualTo(0);
    }

    [Test]
    public async Task Disposed_While_Waiting_To_Retry_It_Releases_The_Module()
    {
        // The attach failed and the retry is pending when the page goes.
        using var rig = MakeRig((id, _) => Task.FromResult<object?>(id == "attach" ? false : null));
        var cut = rig.Render(Plot(), visible: true);
        await rig.Time.WaitForTimersCreatedAsync(1);

        await cut.Instance.DisposeAsync();
        await Eventually.Is(() => rig.Script.DisposeCount == 1);

        await Assert.That(rig.Script.Count("attach")).IsEqualTo(1);
        await Assert.That(rig.Script.Count("detach")).IsEqualTo(0);
    }

    [Test]
    public async Task Disposing_Releases_The_Canvas_Once()
    {
        using var rig = MakeRig();
        var cut = rig.Render(Plot(), visible: false);

        await cut.Instance.DisposeAsync();
        await cut.Instance.DisposeAsync();

        await Assert.That(rig.Script.Count("detach")).IsEqualTo(1);
        await Assert.That(rig.Script.DisposeCount).IsEqualTo(1);
    }

    // --- JS errors never reach the page --------------------------------------------------

    private static Func<string, object?[], Task<object?>> Failing(string failingId) => (id, _) =>
        id == failingId ? Task.FromException<object?>(new JSException(failingId + " broke"))
        : Task.FromResult<object?>(id == "attach" ? true : null);

    [Test]
    public async Task A_Failing_Update_Is_Logged_Once_Per_Episode_And_Never_Thrown()
    {
        using var rig = MakeRig(Failing("update"));
        var model = Plot();
        var cut = rig.Render(model, visible: true);
        Fill(model);
        cut.Render(p => p.Add(c => c.Model, model));

        await Assert.That(rig.Script.Count("update")).IsEqualTo(2);
        await Assert.That(Warnings(rig, "update failed")).IsEqualTo(1);

        // Recovered, then failing again: a new episode, a new line.
        rig.Script.Answer = (id, _) => Task.FromResult<object?>(null);
        Fill(model);
        cut.Render(p => p.Add(c => c.Model, model));
        rig.Script.Answer = Failing("update");
        Fill(model);
        cut.Render(p => p.Add(c => c.Model, model));
        await Assert.That(Warnings(rig, "update failed")).IsEqualTo(2);
    }

    [Test]
    public async Task A_Failing_Detach_Is_Logged_And_Never_Thrown()
    {
        using var rig = MakeRig(Failing("detach"));
        var cut = rig.Render(Plot(), visible: false);

        await cut.Instance.DisposeAsync();

        await Assert.That(Warnings(rig, "detach failed")).IsEqualTo(1);
        await Assert.That(rig.Script.DisposeCount).IsEqualTo(1);
    }

    // --- text ---------------------------------------------------------------------------

    [Test]
    public async Task The_Text_Names_The_Scale_And_Every_Mob()
    {
        using var rig = MakeRig();
        var cut = rig.Render(Plot(orientation: OrientationMode.Course, mobBearing: 135, mobMeters: 420, mobAgo: TimeSpan.FromSeconds(270)), visible: true);

        await Assert.That(cut.Find(".relative-plot-scale").TextContent).IsEqualTo("Course up · range 1.5 nm · rings 0.25 nm");
        await Assert.That(cut.Find(".relative-plot-mob").TextContent).IsEqualTo($"MOB 135°T {Unit.NauticalMiles.Text(420)} nm · 4:30 ago");
        await Assert.That(cut.FindAll(".relative-plot-warn").Count).IsEqualTo(0);
    }

    [Test]
    public async Task Hidden_The_Legend_Holds_Only_The_Title_And_Shown_It_Is_Filled()
    {
        using var rig = MakeRig();
        var cut = rig.Render(Plot(mobBearing: 135, mobMeters: 420), visible: false);

        await Assert.That(cut.Find(".relative-plot-legend").Children.Select(c => c.ClassName!))
            .IsEquivalentTo(["relative-plot-title"]);

        cut.Render(p => p.Add(c => c.Visible, true));

        await Assert.That(cut.FindAll(".relative-plot-mob").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".relative-plot-scale").Count).IsEqualTo(1);
    }

    [Test]
    public async Task With_The_Magnetic_Preference_Bearings_Print_Magnetic()
    {
        // 10° E variation: 135 T reads 125 M.
        using var rig = MakeRig();
        var cut = rig.Render(Plot(mobBearing: 135, mobMeters: 420, variationDeg: 10), visible: true);

        await Assert.That(cut.Find(".relative-plot-mob").TextContent).StartsWith("MOB 125°M ");
    }

    [Test]
    public async Task Beacons_And_A_Mob_Without_A_Position_Are_Listed()
    {
        using var rig = MakeRig();
        var model = new RelativePlotModel(new RecordingLogger<RelativePlotModel>());
        Fill(model, more: m =>
        {
            var (lat, lon) = GeoMath.DestPoint(54.3, 10.9, 45 * Math.PI / 180, 600);
            m.AddTarget(new AisVesselPayload { Context = "sart", Lat = lat, Lon = lon }, new AisVesselStatic { Beacon = BeaconKind.Sart });
            m.AddMob(null, null, Now.AddSeconds(-30));
        });
        var cut = rig.Render(model, visible: true);

        var lines = cut.FindAll(".relative-plot-mob").Select(e => e.TextContent).ToArray();
        await Assert.That(lines).IsEquivalentTo(
            ["MOB · position unknown · 0:30 ago", $"SART 045°T {Unit.NauticalMiles.Text(600)} nm"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Beacon_Before_The_First_Fix_Is_Listed_As_Position_Unknown()
    {
        using var rig = MakeRig();
        var model = new RelativePlotModel(new RecordingLogger<RelativePlotModel>());
        Fill(model, ownFix: false, more: m =>
            m.AddTarget(new AisVesselPayload { Context = "mob", Lat = 54.31, Lon = 10.9 }, new AisVesselStatic { Beacon = BeaconKind.Mob }));
        var cut = rig.Render(model, visible: true);

        await Assert.That(cut.Find(".relative-plot-mob").TextContent).IsEqualTo("AIS-MOB · position unknown relative to own boat");
    }

    [Test]
    [Arguments(8, "relative-plot-dense")]
    [Arguments(13, "relative-plot-denser")]
    public async Task A_Crowd_Of_Mobs_Keeps_Every_Mob_Line_And_Folds_The_Rest(int mobs, string density)
    {
        // Many people in the water and a stale fix: every MOB line shows,
        // the scale and the warning fold into "+2 more", the font tightens.
        using var rig = MakeRig();
        var model = new RelativePlotModel(new RecordingLogger<RelativePlotModel>());
        Fill(model, fixLost: true, more: m =>
        {
            for (int i = 0; i < mobs; i++)
            {
                var (lat, lon) = GeoMath.DestPoint(54.3, 10.9, i * 0.7, 100 + i * 50);
                m.AddMob(lat, lon, Now.AddMinutes(-i));
            }
        });
        var cut = rig.Render(model, visible: true);

        await Assert.That(cut.FindAll(".relative-plot-mob").Count).IsEqualTo(mobs);
        await Assert.That(cut.FindAll(".relative-plot-scale").Count).IsEqualTo(0);
        await Assert.That(cut.Find(".relative-plot-more").TextContent).IsEqualTo("+2 more");
        await Assert.That(cut.Find(".relative-plot-legend").ClassList.Contains(density)).IsTrue();
        // MOB lines come straight after the title.
        var lines = cut.Find(".relative-plot-legend").Children.Select(c => c.ClassName).ToArray();
        await Assert.That(lines[0]).IsEqualTo("relative-plot-title");
        await Assert.That(lines[1..(mobs + 1)].All(c => c == "relative-plot-mob")).IsTrue();
    }

    [Test]
    public async Task A_Short_Legend_Shows_Everything_At_The_Normal_Size()
    {
        using var rig = MakeRig();
        var cut = rig.Render(Plot(fixLost: true, mobBearing: 0, mobMeters: 100), visible: true);

        await Assert.That(cut.FindAll(".relative-plot-more").Count).IsEqualTo(0);
        await Assert.That(cut.FindAll(".relative-plot-scale").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll(".relative-plot-warn").Count).IsEqualTo(1);
        await Assert.That(cut.Find(".relative-plot-legend").ClassName).IsEqualTo("relative-plot-legend");
    }

    [Test]
    [Arguments(0, 1, 1, 0, LegendDensity.Normal)]
    [Arguments(1, 3, 3, 0, LegendDensity.Normal)]
    [Arguments(3, 3, 3, 0, LegendDensity.Normal)]
    [Arguments(4, 3, 1, 2, LegendDensity.Normal)]
    [Arguments(5, 3, 0, 3, LegendDensity.Normal)]
    [Arguments(6, 1, 0, 1, LegendDensity.Dense)]
    [Arguments(8, 3, 0, 3, LegendDensity.Dense)]
    [Arguments(11, 3, 0, 3, LegendDensity.Dense)]
    [Arguments(12, 3, 0, 3, LegendDensity.Denser)]
    // Nothing is folded, so no line says how many are.
    [Arguments(12, 0, 0, 0, LegendDensity.Dense)]
    [Arguments(7, 0, 0, 0, LegendDensity.Dense)]
    public async Task The_Legend_Plan_Never_Folds_A_Mob(int priority, int secondary, int shown, int hidden, LegendDensity density)
    {
        var plan = LegendPlan.For(priority, secondary);

        await Assert.That(plan).IsEqualTo(new LegendPlan(shown, hidden, density));
        int lines = priority + plan.ShownSecondary + (plan.Hidden > 0 ? 1 : 0);
        await Assert.That(plan.ShownSecondary + plan.Hidden).IsEqualTo(secondary);
        if (density == LegendDensity.Normal) await Assert.That(lines).IsLessThanOrEqualTo(LegendPlan.MaxLines);
        await Assert.That(() => LegendPlan.For(-1, 0)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Without_A_Fix_It_Says_So_And_Still_Lists_The_Mob()
    {
        using var rig = MakeRig();
        var cut = rig.Render(Plot(ownFix: false, mobBearing: 0, mobMeters: 100, mobAgo: TimeSpan.FromMinutes(1)), visible: true);

        await Assert.That(cut.Find(".relative-plot-warn").TextContent).Contains("No own position");
        await Assert.That(cut.Find(".relative-plot-mob").TextContent).IsEqualTo("MOB · position unknown · 1:00 ago");
    }

    [Test]
    public async Task A_Stale_Fix_Is_Named()
    {
        using var rig = MakeRig();
        var cut = rig.Render(Plot(fixLost: true), visible: true);

        await Assert.That(cut.Find(".relative-plot-warn").TextContent).Contains("Position stale");
    }

    [Test]
    public async Task Targets_That_Stopped_Updating_Are_Given_Their_Age()
    {
        var tracker = new MooredVesselTracker();
        var ais = new AisLayerController(new FakeAisLayer().Chart, TestAis.Store(), tracker,
            TestTargetThreats.Create(new CpaThreatEvaluator(tracker)), new FakeSettings(), new FakeUnitPreferences(),
            new FakeTimeProvider(new DateTimeOffset(Now)), NullLogger<AisLayerController>.Instance);
        ais.Push(new NavigationData(TestClock.New()));
        var model = new RelativePlotModel(new RecordingLogger<RelativePlotModel>());
        model.Begin(new RelativePlotOwnShip(54.3, 10.9, new FrameRotation(0.2, 0.25), default), OrientationMode.North, Now.AddMinutes(3));
        model.AddTargets(ais.LatestTargets);
        model.End();
        using var rig = MakeRig();

        var cut = rig.Render(model, visible: true);

        await Assert.That(cut.Find(".relative-plot-warn").TextContent).IsEqualTo("AIS 3 min old");
    }

    [Test]
    [Arguments(0, 0, 0, "0:00")]
    [Arguments(0, 4, 30, "4:30")]
    [Arguments(0, 59, 59, "59:59")]
    [Arguments(1, 2, 5, "1:02:05")]
    [Arguments(26, 0, 0, "26:00:00")]
    public async Task Elapsed_Reads_Like_A_Watch(int h, int m, int s, string expected)
    {
        await Assert.That(RelativePlotFallback.Elapsed(new TimeSpan(h, m, s))).IsEqualTo(expected);
    }

    [Test]
    [Arguments(16, "16 s")]
    [Arguments(119, "119 s")]
    [Arguments(125, "2 min")]
    [Arguments(10800, "180 min")]
    public async Task Ais_Age_Reads_In_Seconds_Then_Minutes(int seconds, string expected)
    {
        await Assert.That(RelativePlotFallback.Age(TimeSpan.FromSeconds(seconds))).IsEqualTo(expected);
    }

    [Test]
    [Arguments(0.125, "0.125 nm")]
    [Arguments(1.5, "1.5 nm")]
    [Arguments(12.0, "12 nm")]
    public async Task Scales_Print_Without_Trailing_Zeros(double nm, string expected)
    {
        await Assert.That(RelativePlotFallback.Scale(nm, Unit.NauticalMiles)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(135.0, null, "135°T")]
    [Arguments(359.7, null, "000°T")]
    [Arguments(0.0, null, "000°T")]
    [Arguments(135.0, 10.0, "125°M")]
    [Arguments(5.0, 10.0, "355°M")]
    [Arguments(355.0, -10.0, "005°M")]
    public async Task Bearings_Print_True_Or_Magnetic_As_The_Chart_Does(double trueDeg, double? variationDeg, string expected)
    {
        // The chart's own text (Directions), so plot and chart read alike.
        var shown = variationDeg is double v ? Directions.ShownReference(true, v * Math.PI / 180) : default;
        await Assert.That(RelativePlotFallback.Bearing(trueDeg, shown)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(OrientationMode.North, "North up")]
    [Arguments(OrientationMode.Course, "Course up")]
    [Arguments(OrientationMode.Head, "Head up")]
    [Arguments(OrientationMode.Waypoint, "Waypoint up")]
    public async Task Each_Orientation_Has_Its_Words(OrientationMode orientation, string words)
        => await Assert.That(RelativePlotFallback.OrientationText(orientation)).IsEqualTo(words);

    [Test]
    public async Task A_Plot_Showing_North_Up_Says_Why_In_The_Charts_Words()
    {
        using var rig = MakeRig();
        var m = new RelativePlotModel(new RecordingLogger<RelativePlotModel>());
        m.Begin(new RelativePlotOwnShip(54.3, 10.9, new FrameRotation(null, 0.25), default), OrientationMode.Head, Now);
        m.End();

        var cut = rig.Render(m, visible: true);

        await Assert.That(cut.FindAll(".relative-plot-warn").Select(e => e.TextContent))
            .Contains("North up \u00b7 no true heading");
    }

    // --- never in the way ---------------------------------------------------------------------

    [Test]
    public async Task Only_The_Title_Speaks_And_Nothing_Takes_Focus()
    {
        // The alarm banner is role="alert"; the ticking lines must not
        // compete with it. The title is announced once, politely.
        using var rig = MakeRig();
        var cut = rig.Render(Plot(fixLost: true, mobBearing: 10, mobMeters: 200), visible: true);
        var root = cut.Find(".relative-plot-fallback");

        await Assert.That(root.GetAttribute("role")).IsEqualTo("region");
        var live = root.QuerySelectorAll("[aria-live], [role=status], [role=alert], [role=log]");
        await Assert.That(live.Length).IsEqualTo(1);
        await Assert.That(live[0].ClassName).IsEqualTo("relative-plot-title");
        await Assert.That(live[0].GetAttribute("role")).IsEqualTo("status");
        await Assert.That(live[0].GetAttribute("aria-live")).IsEqualTo("polite");
        foreach (var attr in new[] { "inert", "aria-modal", "aria-live", "tabindex" })
            await Assert.That(root.HasAttribute(attr)).IsFalse().Because(attr);
        await Assert.That(root.QuerySelectorAll("button, a, input, select, textarea, [tabindex], [role=dialog], [contenteditable]").Length)
            .IsEqualTo(0);
        // No Blazor event handler: input is swallowed in the renderer.
        await Assert.That(Regex.IsMatch(cut.Markup, @"blazor:on\w+")).IsFalse();
    }

    [Test]
    public async Task Its_Css_Puts_It_Over_The_Chart_Under_Every_Tier_The_Helm_Acts_On_And_Takes_The_Input()
    {
        var rule = AppCss.Declarations(".relative-plot-fallback");
        // It takes the taps that land on it, so none reaches the hidden chart.
        await Assert.That(rule["pointer-events"]).IsEqualTo("auto");
        await Assert.That(rule["touch-action"]).IsEqualTo("none");
        await Assert.That(rule["-webkit-touch-callout"]).IsEqualTo("none");
        await Assert.That(rule["position"]).IsEqualTo("absolute");

        var tokens = AppCss.Declarations(":root");
        int Token(string name) => int.Parse(tokens[name]);
        // "calc(var(--z-hud) - 1)" -> token "--z-hud", offset -1.
        var z = Regex.Match(rule["z-index"], @"^calc\(var\((?<token>--z-[\w-]+)\)\s*(?<sign>[-+])\s*(?<n>\d+)\)$");
        await Assert.That(z.Success).IsTrue();
        int zIndex = Token(z.Groups["token"].Value) + (z.Groups["sign"].Value == "-" ? -1 : 1) * int.Parse(z.Groups["n"].Value);

        // Over the map, whose own drawing stays under 400 ...
        await Assert.That(zIndex).IsGreaterThan(400);
        // ... and under everything the helm acts on.
        foreach (var tier in new[] { "--z-hud", "--z-quick-bar", "--z-controls", "--z-popup", "--z-topbar", "--z-alarm", "--z-toast", "--z-modal" })
            await Assert.That(zIndex).IsLessThan(Token(tier)).Because(tier);
        // A display of its own would beat the browser's rule for the hidden attribute.
        await Assert.That(rule.ContainsKey("display")).IsFalse();
    }

    [Test]
    public async Task The_Charts_Own_Chrome_Hides_While_The_Fallback_Stands_In()
    {
        // The hook the Map page sets: the chart's own controls and
        // the range chip would float over the plot.
        foreach (string chrome in new[] { ".ona-map-controls", ".ona-range-scale" })
        {
            await Assert.That(AppCss.Declarations(".map-container.chart-engine-lost " + chrome)["visibility"])
                .IsEqualTo("hidden").Because(chrome);
        }
    }

    [Test]
    public async Task The_Text_Is_In_The_Helms_Distances()
    {
        using var rig = MakeRig();
        rig.Ctx.ShowIn(UnitSystem.Metric);
        var cut = rig.Render(Plot(mobBearing: 135, mobMeters: 420, mobAgo: TimeSpan.FromSeconds(270)), visible: true);
        await Assert.That(cut.Find(".relative-plot-scale").TextContent).Contains("range 2.778 km · rings 0.463 km");
        await Assert.That(cut.Find(".relative-plot-mob").TextContent).IsEqualTo("MOB 135°T 0.42 km · 4:30 ago");
    }
}
