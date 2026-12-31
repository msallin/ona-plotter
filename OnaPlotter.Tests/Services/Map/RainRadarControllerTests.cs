using System.Globalization;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// The rain radar as the helm meets it: a boat that has internet, loses it and
/// gets it back, and what the chart, the Layers panel and the notice show of
/// it. The clock starts at 12:00.
/// </summary>
public class RainRadarControllerTests
{
    private sealed class FakeRainRadar : IRainRadarLayer
    {
        private RainRadarFrame? _drawn;

        /// <summary>The frames given to the chart, by the minute they are of.</summary>
        public List<string> Shown { get; } = [];
        public List<double> Opacities { get; } = [];
        public int Clears { get; private set; }
        public Exception? Failure { get; set; }

        /// <summary>Its tiles load at once.</summary>
        public bool Loads { get; set; } = true;

        public RainRadarFrame? Drawn => _drawn;
        public bool DrawnInFull { get; private set; }
        public event Action? DrawnChanged;

        public void SetRainRadar(RainRadarFrame frame, double opacity)
        {
            if (Failure is not null) throw Failure;
            Shown.Add(frame.TimeUtc.ToString("HH:mm", CultureInfo.InvariantCulture));
            Opacities.Add(opacity);
            _drawn ??= frame;
            if (Loads) Load(frame);
        }

        public void Load(RainRadarFrame frame)
        {
            _drawn = frame;
            DrawnInFull = true;
            DrawnChanged?.Invoke();
        }

        /// <summary>The chart moved to where its tiles are not in.</summary>
        public void Pan() => DrawnInFull = false;

        public void SetRainRadarOpacity(double opacity) => Opacities.Add(opacity);

        public void ClearRainRadar()
        {
            Clears++;
            _drawn = null;
            DrawnInFull = false;
            if (Failure is not null) throw Failure;
        }
    }

    private sealed class Rig : IDisposable
    {
        private int _looks;

        public Rig()
        {
            Toasts = new ToastService(Time);
            Radar = new RainRadarController(new FakeMapLayers(MapLayers.Silent with { RainRadar = Chart }), Settings,
                new RainRadarSource(new HttpClient(new Service(this)), new RecordingLogger<RainRadarSource>()), Toasts, Time, Log);
            Chart.DrawnChanged += Radar.UpdateStatus;
            Radar.StatusChanged += () => Said.Add(Radar.Status ?? "");
        }

        public TimerAwareFakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public FakeRainRadar Chart { get; } = new();
        public FakeSettings Settings { get; } = new() { RainRadarOpacity = 0.6 };
        public ToastService Toasts { get; }
        public RecordingLogger<RainRadarController> Log { get; } = new();
        public RainRadarController Radar { get; }
        public int Reads { get; private set; }

        /// <summary>Each status the panel was told of, "" for none.</summary>
        public List<string> Said { get; } = [];

        /// <summary>The minute the newest picture is of; null without internet.</summary>
        public string? Newest { get; set; } = "11:50";

        /// <summary>What its path ends with, for another picture of one time.</summary>
        public string Path { get; set; } = "";

        /// <summary>Answers come only once this is through.</summary>
        public Task Gate { get; set; } = Task.CompletedTask;

        public string[] Notices => [.. Toasts.Active.Select(t => t.Message)];

        public static RainRadarFrame Frame(string minute) =>
            new($"https://tiles.example/{minute}/256/{{z}}/{{x}}/{{y}}/2/1_1.png",
                TestClock.FixedUtcNow.Date + TimeSpan.Parse(minute, CultureInfo.InvariantCulture));

        public async Task SwitchOnAsync()
        {
            Radar.Toggle(true);
            await LookedAsync();
        }

        /// <summary>The clock goes on, look by look.</summary>
        public async Task PassAsync(int minutes)
        {
            for (int i = 0; i < minutes * 2; i++) await LookAsync();
        }

        /// <summary>The clock goes on to the next look.</summary>
        public Task LookAsync()
        {
            Time.Advance(RainRadarController.LookInterval);
            return LookedAsync();
        }

        public Task LookedAsync() => Time.WaitForTimerAsync(RainRadarController.LookInterval, ++_looks);

        public void Dispose() => Radar.Dispose();

        private sealed class Service(Rig rig) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                rig.Reads++;
                await rig.Gate;
                if (rig.Newest is not { } minute) throw new HttpRequestException("no internet");
                long time = new DateTimeOffset(Frame(minute).TimeUtc).ToUnixTimeSeconds();
                return new HttpResponseMessage
                {
                    Content = new StringContent(
                        $$$"""{"host":"https://tiles.example","radar":{"past":[{"time":{{{time}}},"path":"/{{{minute}}}{{{rig.Path}}}"}]}}"""),
                };
            }
        }
    }

    [Test]
    public async Task Switched_On_It_Shows_The_Newest_Picture_And_Of_When_It_Is()
    {
        using var rig = new Rig();
        await rig.SwitchOnAsync();

        await Assert.That(rig.Radar.Visible).IsTrue();
        await Assert.That(rig.Chart.Drawn).IsEqualTo(Rig.Frame("11:50"));
        await Assert.That(rig.Chart.Opacities).IsEquivalentTo([0.6], CollectionOrdering.Matching);
        await Assert.That(rig.Said).IsEquivalentTo(["Loading the rain radar", "Rain at 11:50"], CollectionOrdering.Matching);
        await Assert.That(rig.Notices).IsEmpty();

        // On already: nothing starts twice.
        rig.Radar.Toggle(true);
        await Assert.That(rig.Reads).IsEqualTo(1);
    }

    [Test]
    public async Task Every_Five_Minutes_A_New_Picture_Is_Shown_And_The_Same_Is_Not_Shown_Again()
    {
        using var rig = new Rig();
        await rig.SwitchOnAsync();

        await rig.PassAsync(5);
        await Assert.That(rig.Reads).IsEqualTo(2);
        await Assert.That(rig.Chart.Shown).IsEquivalentTo(["11:50"], CollectionOrdering.Matching);

        rig.Newest = "12:00";
        await rig.PassAsync(4);
        await Assert.That(rig.Reads).IsEqualTo(2);
        await rig.PassAsync(1);
        await Assert.That(rig.Chart.Shown).IsEquivalentTo(["11:50", "12:00"], CollectionOrdering.Matching);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain at 12:00");

        // Another cache of the service is behind.
        rig.Newest = "11:50";
        await rig.PassAsync(5);
        await Assert.That(rig.Reads).IsEqualTo(4);
        await Assert.That(rig.Chart.Shown.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Without_Internet_It_Is_Unavailable_Stays_On_And_Is_Tried_Ever_More_Rarely()
    {
        using var rig = new Rig { Newest = null };
        await rig.SwitchOnAsync();

        await Assert.That(rig.Radar.Visible).IsTrue();
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar unavailable");
        await Assert.That(rig.Notices).IsEquivalentTo(["Rain radar unavailable"]);

        // After 0.5, 1, 2, 4, then every 5 minutes.
        foreach (int seconds in new[] { 30, 60, 120, 240, 300, 300 })
        {
            int reads = rig.Reads;
            for (int s = 30; s < seconds; s += 30) await rig.LookAsync();
            await Assert.That(rig.Reads).IsEqualTo(reads);
            await rig.LookAsync();
            await Assert.That(rig.Reads).IsEqualTo(reads + 1);
        }

        rig.Newest = "12:10";
        await rig.PassAsync(5);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain at 12:10");
        await Assert.That(rig.Notices).IsEmpty();
    }

    [Test]
    public async Task Offshore_The_Last_Picture_Says_Its_Age_And_Goes_After_Two_Hours()
    {
        using var rig = new Rig { Newest = "12:00" };
        await rig.SwitchOnAsync();
        rig.Newest = null;

        await rig.PassAsync(30);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain at 12:00");
        await Assert.That(rig.Notices).IsEmpty();

        await rig.PassAsync(1);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar from 12:00 (30 min old)");
        await rig.PassAsync(14);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar from 12:00 (45 min old)");
        await Assert.That(rig.Notices).IsEquivalentTo(["Rain radar from 12:00 (45 min old)"]);

        await rig.PassAsync(75);
        await Assert.That(rig.Chart.Drawn).IsNotNull();
        await rig.PassAsync(1);
        await Assert.That(rig.Chart.Drawn).IsNull();
        await Assert.That(rig.Radar.Visible).IsTrue();
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar unavailable");
        await Assert.That(rig.Notices).IsEquivalentTo(["Rain radar unavailable"]);

        // A picture that is too old already is not shown again.
        rig.Newest = "12:00";
        await rig.PassAsync(5);
        await Assert.That(rig.Chart.Drawn).IsNull();
        rig.Newest = "14:00";
        await rig.PassAsync(5);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain at 14:00");
        await Assert.That(rig.Notices).IsEmpty();
    }

    [Test]
    public async Task A_Picture_Gone_Too_Old_Is_Taken_Off_And_The_Index_Read_Again_At_Once()
    {
        using var rig = new Rig { Newest = "12:00" };
        await rig.SwitchOnAsync();
        await rig.PassAsync(120);
        int reads = rig.Reads;

        await rig.LookAsync();

        await Assert.That(rig.Chart.Drawn).IsNull();
        await Assert.That(rig.Reads).IsEqualTo(reads + 1);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar unavailable");
        // Gone is not on its way.
        await Assert.That(rig.Said.Count(s => s == "Loading the rain radar")).IsEqualTo(1);
    }

    [Test]
    public async Task Switched_On_Again_After_A_Failure_It_Is_Loading_Anew()
    {
        using var rig = new Rig { Newest = null };
        await rig.SwitchOnAsync();
        rig.Radar.Toggle(false);

        rig.Gate = new TaskCompletionSource().Task;
        rig.Radar.Toggle(true);

        await Assert.That(rig.Radar.Status).IsEqualTo("Loading the rain radar");
    }

    [Test]
    public async Task Another_Picture_Of_The_Same_Time_Is_Shown()
    {
        using var rig = new Rig();
        await rig.SwitchOnAsync();

        rig.Path = "-again";
        await rig.PassAsync(5);

        await Assert.That(rig.Chart.Shown).IsEquivalentTo(["11:50", "11:50"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Device_That_Slept_Reads_Again_At_Its_First_Look()
    {
        using var rig = new Rig();
        await rig.SwitchOnAsync();

        rig.Newest = "17:50";
        rig.Time.Advance(TimeSpan.FromHours(6));
        await rig.LookedAsync();

        await Assert.That(rig.Reads).IsEqualTo(2);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain at 17:50");
        await Assert.That(rig.Notices).IsEmpty();
    }

    [Test]
    public async Task A_Newer_Picture_That_Does_Not_Load_Changes_Neither_The_Time_Nor_The_Age_And_Is_Tried_Again()
    {
        using var rig = new Rig { Newest = "12:00" };
        await rig.SwitchOnAsync();

        rig.Chart.Loads = false;
        rig.Newest = "12:20";
        await rig.PassAsync(35);

        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar from 12:00 (35 min old)");
        await Assert.That(rig.Chart.Shown.Count(s => s == "12:20")).IsGreaterThan(1);

        // Between two looks.
        rig.Chart.Load(Rig.Frame("12:20"));
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain at 12:20");
        await Assert.That(rig.Notices).IsEmpty();
    }

    [Test]
    public async Task A_First_Picture_Whose_Tiles_Do_Not_Come_Is_Said_To_Be_Incomplete()
    {
        using var rig = new Rig();
        rig.Chart.Loads = false;
        await rig.SwitchOnAsync();
        await Assert.That(rig.Radar.Status).IsEqualTo("Loading the rain radar");

        await rig.PassAsync(1);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar from 11:50, not loaded in full");
        await Assert.That(rig.Notices).IsEquivalentTo(["Rain radar from 11:50, not loaded in full"]);

        rig.Chart.Load(Rig.Frame("11:50"));
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain at 11:50");
        await Assert.That(rig.Notices).IsEmpty();
    }

    [Test]
    public async Task A_Pan_To_Where_No_Tiles_Come_Is_Said_Once_It_Lasts()
    {
        using var rig = new Rig();
        await rig.SwitchOnAsync();
        rig.Said.Clear();

        // An ordinary pan, caught by a look before its tiles are in.
        rig.Chart.Pan();
        await rig.LookAsync();
        rig.Chart.Load(Rig.Frame("11:50"));
        await Assert.That(rig.Said).IsEmpty();

        rig.Chart.Pan();
        await rig.LookAsync();
        await Assert.That(rig.Said).IsEmpty();
        await rig.LookAsync();
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar from 11:50, not loaded in full");
        await Assert.That(rig.Notices).IsEquivalentTo(["Rain radar from 11:50, not loaded in full"]);

        rig.Chart.Load(Rig.Frame("11:50"));
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain at 11:50");
        await Assert.That(rig.Notices).IsEmpty();
    }

    [Test]
    public async Task An_Old_Picture_Says_Its_Age_Whatever_Its_Tiles_Do()
    {
        using var rig = new Rig { Newest = "12:00" };
        rig.Chart.Loads = false;
        await rig.SwitchOnAsync();
        rig.Newest = null;
        await rig.PassAsync(1);

        // Another trouble, so what the helm tapped away comes back.
        rig.Toasts.Dismiss(rig.Toasts.Active.Single().Id);
        await rig.PassAsync(29);
        await Assert.That(rig.Notices).IsEmpty();
        await rig.PassAsync(60);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar from 12:00 (90 min old), not loaded in full");
        await Assert.That(rig.Notices).IsEquivalentTo(["Rain radar from 12:00 (90 min old), not loaded in full"]);

        // One trouble less is no news.
        rig.Toasts.Dismiss(rig.Toasts.Active.Single().Id);
        rig.Chart.Load(Rig.Frame("12:00"));
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar from 12:00 (90 min old)");
        await Assert.That(rig.Notices).IsEmpty();

        // Nor does it wait for its tiles to be said to be old.
        rig.Radar.Toggle(false);
        rig.Newest = "12:30";
        await rig.SwitchOnAsync();
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar from 12:30 (60 min old)");
    }

    [Test]
    public async Task A_Notice_Tapped_Away_Comes_Back_For_Other_News_Only()
    {
        using var rig = new Rig { Newest = "12:00" };
        await rig.SwitchOnAsync();
        rig.Newest = null;
        await rig.PassAsync(31);

        rig.Toasts.Dismiss(rig.Toasts.Active.Single().Id);
        await rig.PassAsync(60);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain radar from 12:00 (90 min old)");
        await Assert.That(rig.Notices).IsEmpty();

        await rig.PassAsync(30);
        await Assert.That(rig.Notices).IsEquivalentTo(["Rain radar unavailable"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_Answer_After_It_Went_Shows_Nothing(bool pageLeft)
    {
        using var rig = new Rig();
        var gate = new TaskCompletionSource();
        rig.Gate = gate.Task;
        rig.Radar.Toggle(true);

        if (pageLeft) rig.Radar.Dispose();
        else rig.Radar.Toggle(false);
        gate.SetResult();
        await rig.Radar.Running;

        await Assert.That(rig.Reads).IsEqualTo(1);
        await Assert.That(rig.Chart.Shown).IsEmpty();
        await Assert.That(rig.Radar.Visible).IsFalse();
        await Assert.That(rig.Time.TimersCreated).IsEqualTo(0);
    }

    [Test]
    public async Task Switched_Off_The_Picture_The_Status_And_The_Notice_Go()
    {
        using var rig = new Rig { Newest = "11:00" };
        await rig.SwitchOnAsync();
        await Assert.That(rig.Notices).IsEquivalentTo(["Rain radar from 11:00 (60 min old)"]);

        rig.Radar.Toggle(false);

        await Assert.That(rig.Radar.Visible).IsFalse();
        await Assert.That(rig.Chart.Clears).IsEqualTo(1);
        await Assert.That(rig.Radar.Status).IsNull();
        await Assert.That(rig.Notices).IsEmpty();
        // The chart may still tell of a frame.
        rig.Radar.UpdateStatus();
        await Assert.That(rig.Radar.Status).IsNull();
    }

    [Test]
    public async Task Leaving_The_Page_Takes_The_Notice_Along()
    {
        var rig = new Rig { Newest = null };
        await rig.SwitchOnAsync();
        rig.Dispose();
        await Assert.That(rig.Notices).IsEmpty();
    }

    [Test]
    public async Task A_Chart_That_Fails_Is_Said_And_Tried_Again_And_The_Switch_Stays_As_The_Helm_Set_It()
    {
        using var rig = new Rig();
        rig.Chart.Failure = new InvalidOperationException("no chart");
        await rig.SwitchOnAsync();
        await rig.PassAsync(5);

        await Assert.That(rig.Radar.Visible).IsTrue();
        await Assert.That(rig.Notices).IsEquivalentTo(["Rain radar unavailable"]);
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Error)).IsEqualTo(2);

        rig.Chart.Failure = null;
        await rig.PassAsync(5);
        await Assert.That(rig.Radar.Status).IsEqualTo("Rain at 11:50");

        rig.Chart.Failure = new InvalidOperationException("no chart");
        await Assert.That(() => rig.Radar.Toggle(false)).Throws<InvalidOperationException>();
        await Assert.That(rig.Radar.Visible).IsFalse();
    }

    [Test]
    public async Task The_Slider_Shows_Its_Value_Without_Saving_It_And_A_New_Picture_Keeps_It()
    {
        using var rig = new Rig();
        rig.Radar.PreviewOpacity(75);
        await Assert.That(rig.Chart.Opacities).IsEmpty();

        await rig.SwitchOnAsync();
        rig.Radar.PreviewOpacity(75);
        rig.Newest = "12:00";
        await rig.PassAsync(5);

        await Assert.That(rig.Chart.Opacities).IsEquivalentTo([0.6, 0.75, 0.75], CollectionOrdering.Matching);
        await Assert.That(rig.Settings.RainRadarOpacity).IsEqualTo(0.6);

        await rig.Radar.CommitOpacityAsync(80);
        await Assert.That(rig.Settings.RainRadarOpacity).IsEqualTo(0.8);
    }
}
