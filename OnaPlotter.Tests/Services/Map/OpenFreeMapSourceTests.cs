using System.Net;
using Microsoft.Extensions.Logging;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// <see cref="OpenFreeMapSource"/>: which tile address it gives out, and when
/// it asks for one. The use case throughout: the boat has no internet, or has
/// it later than Signal K.
/// </summary>
public class OpenFreeMapSourceTests
{
    private const string Build1 = "https://tiles.example/planet/1/{z}/{x}/{y}.pbf";
    private const string Build2 = "https://tiles.example/planet/2/{z}/{x}/{y}.pbf";

    private sealed class TemplateStore(string? saved) : IVectorBaseTemplateStore
    {
        public string? SavedTemplate { get; private set; } = saved;
        public int Saves { get; private set; }
        public Exception? Failure { get; init; }

        public Task SaveTemplateAsync(string template)
        {
            if (Failure is not null) return Task.FromException(Failure);
            Saves++;
            SavedTemplate = template;
            return Task.CompletedTask;
        }
    }

    private sealed class Rig
    {
        private readonly Queue<Func<HttpResponseMessage>> _answers = new();

        public Rig(string? saved = null, Exception? saveFails = null)
        {
            Store = new TemplateStore(saved) { Failure = saveFails };
            Source = new OpenFreeMapSource(ApiTestHelpers.MockClient(Respond), Store, Link, Log, Time);
            Source.Changed += () => Changes++;
        }

        public TemplateStore Store { get; }
        public FakeSignalkClient Link { get; } = new();
        public TimerAwareFakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public RecordingLogger<OpenFreeMapSource> Log { get; } = new();
        public OpenFreeMapSource Source { get; }
        public List<string> Requests { get; } = [];
        public int Changes { get; private set; }

        public Rig Answer(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            Answer(() => new HttpResponseMessage(status) { Content = new StringContent(body) });

        public Rig Answer(Func<HttpResponseMessage> answer)
        {
            _answers.Enqueue(answer);
            return this;
        }

        // Without a scripted answer there is no internet.
        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            Requests.Add(request.RequestUri!.ToString());
            return _answers.TryDequeue(out var answer) ? answer() : throw new HttpRequestException("no internet");
        }

        private int _waits;

        /// <summary>Lets the wait the source is in now pass; done when the
        /// fetch after it is, and the next wait has begun.</summary>
        public async Task PassWaitAsync(TimeSpan wait)
        {
            await Time.WaitForTimersCreatedAsync(++_waits);
            int asked = Requests.Count;
            Time.Advance(wait - TimeSpan.FromMilliseconds(1));
            if (Requests.Count != asked) throw new InvalidOperationException($"asked before {wait}");
            Time.Advance(TimeSpan.FromMilliseconds(1));
            await Time.WaitForTimersCreatedAsync(_waits + 1);
        }

        /// <summary>A new run of fetches replaces the wait the source is in:
        /// done when its first fetch is.</summary>
        public async Task RestartAsync(Action restart)
        {
            await Time.WaitForTimersCreatedAsync(++_waits);
            restart();
            await Time.WaitForTimersCreatedAsync(_waits + 1);
        }
    }

    private static string TileJson(string template, string? attribution = null) =>
        $$"""{"tilejson":"3.0.0","tiles":["{{template}}"],"minzoom":0,"maxzoom":14{{(attribution is null ? "" : $",\"attribution\":\"{attribution}\"")}}}""";

    [Test]
    public async Task The_Tile_Json_Gives_The_Address_And_The_Credit()
    {
        var rig = new Rig().Answer(TileJson(Build1, "OpenFreeMap et al."));
        await Assert.That(rig.Source.Template).IsNull();
        await Assert.That(rig.Source.Attribution).Contains("OpenStreetMap");

        await rig.Source.StartAsync(CancellationToken.None);

        await Assert.That(rig.Requests).IsEquivalentTo([OpenFreeMapSource.TileJsonUrl]);
        await Assert.That(rig.Source.Template).IsEqualTo(Build1);
        await Assert.That(rig.Source.Attribution).IsEqualTo("OpenFreeMap et al.");
        await Assert.That(rig.Store.SavedTemplate).IsEqualTo(Build1);
        await Assert.That(rig.Changes).IsEqualTo(1);
    }

    [Test]
    public async Task A_New_Build_Replaces_The_Saved_Address()
    {
        var rig = new Rig(saved: Build1).Answer(TileJson(Build2));
        await Assert.That(rig.Source.Template).IsEqualTo(Build1);
        await rig.Source.StartAsync(CancellationToken.None);
        await Assert.That(rig.Source.Template).IsEqualTo(Build2);
        await Assert.That(rig.Store.SavedTemplate).IsEqualTo(Build2);
        await Assert.That(rig.Changes).IsEqualTo(1);
    }

    [Test]
    public async Task The_Address_It_Has_Is_Neither_News_Nor_Saved_Again()
    {
        var rig = new Rig(saved: Build1).Answer(TileJson(Build1));
        await rig.Source.StartAsync(CancellationToken.None);
        await Assert.That(rig.Changes).IsEqualTo(0);
        await Assert.That(rig.Store.Saves).IsEqualTo(0);
    }

    [Test]
    public async Task A_Saved_Address_That_Is_None_Is_Not_Used() =>
        await Assert.That(new Rig(saved: "http://tiles.example/{z}/{x}/{y}").Source.Template).IsNull();

    public static IEnumerable<Func<(string What, Func<HttpResponseMessage> Answer)>> BadAnswers()
    {
        static Func<HttpResponseMessage> Body(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            () => new HttpResponseMessage(status) { Content = new StringContent(body) };
        yield return () => ("no internet", () => throw new HttpRequestException("no route"));
        yield return () => ("a timeout", () => throw new TaskCanceledException());
        yield return () => ("HTTP 503", Body("busy", HttpStatusCode.ServiceUnavailable));
        yield return () => ("a login page", Body("<html>"));
        yield return () => ("null", Body("null"));
        yield return () => ("no tiles", Body("{}"));
        yield return () => ("an empty list", Body("""{"tiles":[]}"""));
        yield return () => ("a null address", Body("""{"tiles":[null]}"""));
        yield return () => ("plain http", Body(TileJson("http://tiles.example/{z}/{x}/{y}.pbf")));
    }

    [Test]
    [MethodDataSource(nameof(BadAnswers))]
    public async Task A_Bad_Answer_Keeps_The_Saved_Address_And_Is_Asked_Again(string what, Func<HttpResponseMessage> answer)
    {
        var rig = new Rig(saved: Build1).Answer(answer).Answer(TileJson(Build2));

        await rig.Source.StartAsync(CancellationToken.None);
        await Assert.That(rig.Source.Template).IsEqualTo(Build1).Because(what);
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1).Because(what);

        await rig.PassWaitAsync(ChartCatalog.RetrySchedule[0]);
        await Assert.That(rig.Source.Template).IsEqualTo(Build2).Because(what);
        rig.Source.Dispose();
    }

    [Test]
    public async Task Without_Internet_It_Asks_Soon_Then_Hourly_And_On_A_Connect_Edge()
    {
        var rig = new Rig();
        await rig.Source.StartAsync(CancellationToken.None);
        foreach (var wait in ChartCatalog.RetrySchedule) await rig.PassWaitAsync(wait);
        await rig.PassWaitAsync(OpenFreeMapSource.RefreshInterval);
        await rig.PassWaitAsync(OpenFreeMapSource.RefreshInterval);
        int asked = 1 + ChartCatalog.RetrySchedule.Count + 2;
        await Assert.That(rig.Requests.Count).IsEqualTo(asked);

        rig.Answer(TileJson(Build1));
        await rig.RestartAsync(rig.Link.Connect);
        await Assert.That(rig.Source.Template).IsEqualTo(Build1);

        // Known now: edges ask no more.
        rig.Link.Disconnect();
        rig.Link.Connect();
        await Assert.That(rig.Requests.Count).IsEqualTo(asked + 1);
        rig.Source.Dispose();
    }

    [Test]
    public async Task While_The_App_Runs_The_Address_Is_Refreshed_And_Kept_On_A_Failure()
    {
        var rig = new Rig().Answer(TileJson(Build1));
        await rig.Source.StartAsync(CancellationToken.None);

        rig.Answer("busy", HttpStatusCode.ServiceUnavailable).Answer(TileJson(Build2));
        await rig.PassWaitAsync(OpenFreeMapSource.RefreshInterval);
        await Assert.That(rig.Source.Template).IsEqualTo(Build1);
        await rig.PassWaitAsync(ChartCatalog.RetrySchedule[0]);
        await Assert.That(rig.Source.Template).IsEqualTo(Build2);
        await Assert.That(rig.Store.SavedTemplate).IsEqualTo(Build2);
        await Assert.That(rig.Changes).IsEqualTo(2);
        rig.Source.Dispose();
    }

    [Test]
    public async Task Refreshes_Go_On_After_An_Error_Nobody_Expected()
    {
        var rig = new Rig().Answer(TileJson(Build1));
        await rig.Source.StartAsync(CancellationToken.None);

        rig.Answer(() => throw new InvalidOperationException("a bug")).Answer(TileJson(Build2));
        await rig.PassWaitAsync(OpenFreeMapSource.RefreshInterval);
        await Assert.That(rig.Source.Template).IsEqualTo(Build1);
        await Assert.That(rig.Log.Entries.Select(e => e.Level)).IsEquivalentTo([LogLevel.Error]);
        await rig.PassWaitAsync(ChartCatalog.RetrySchedule[0]);
        await Assert.That(rig.Source.Template).IsEqualTo(Build2);
        rig.Source.Dispose();
    }

    [Test]
    public async Task Asked_To_Refresh_It_Does_So_At_Once_And_Waits_From_There()
    {
        var rig = new Rig().Answer(TileJson(Build1)).Answer(TileJson(Build2)).Answer(TileJson(Build2));
        rig.Source.Refresh();
        await Assert.That(rig.Requests).IsEmpty();
        await rig.Source.StartAsync(CancellationToken.None);

        await rig.RestartAsync(rig.Source.Refresh);
        await Assert.That(rig.Source.Template).IsEqualTo(Build2);
        await rig.PassWaitAsync(OpenFreeMapSource.RefreshInterval);
        await Assert.That(rig.Requests.Count).IsEqualTo(3);
        rig.Source.Dispose();
    }

    [Test]
    public async Task A_Disconnect_Edge_Asks_Nothing()
    {
        var rig = new Rig();
        await rig.Source.StartAsync(CancellationToken.None);
        rig.Link.Disconnect();
        await Assert.That(rig.Requests.Count).IsEqualTo(1);
        rig.Source.Dispose();
    }

    [Test]
    public async Task A_Second_Start_Does_Nothing()
    {
        var rig = new Rig().Answer(TileJson(Build1));
        await rig.Source.StartAsync(CancellationToken.None);
        await rig.Source.StartAsync(CancellationToken.None);
        await Assert.That(rig.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task An_Address_That_Cannot_Be_Saved_Is_Used_All_The_Same()
    {
        var rig = new Rig(saveFails: new InvalidOperationException("storage full")).Answer(TileJson(Build1));
        await rig.Source.StartAsync(CancellationToken.None);
        await Assert.That(rig.Source.Template).IsEqualTo(Build1);
        await Assert.That(rig.Log.Entries.Select(e => e.Level)).IsEquivalentTo([LogLevel.Error]);
        // And refreshed.
        await rig.PassWaitAsync(OpenFreeMapSource.RefreshInterval);
        await Assert.That(rig.Requests.Count).IsEqualTo(2);
        rig.Source.Dispose();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Stopped_Or_Disposed_It_Waits_And_Asks_No_More(bool dispose)
    {
        var rig = new Rig();
        using var stop = new CancellationTokenSource();
        await rig.Source.StartAsync(stop.Token);
        await rig.Time.WaitForTimersCreatedAsync(1);

        if (dispose) rig.Source.Dispose();
        else stop.Cancel();
        await rig.Source.Session;
        rig.Link.Connect();
        rig.Source.Refresh();
        await rig.Source.StartAsync(CancellationToken.None);

        await Assert.That(rig.Requests.Count).IsEqualTo(1);
        rig.Source.Dispose();
        await Assert.That(rig.Link.HasConnectionListeners).IsFalse();
    }

    [Test]
    [Arguments("https://tiles.example/{z}/{x}/{y}.pbf", true)]
    [Arguments("HTTPS://tiles.example/{z}/{x}/{y}?key=1", true)]
    [Arguments("http://tiles.example/{z}/{x}/{y}.pbf", false)]
    [Arguments("https://tiles.example/{x}/{y}.pbf", false)]
    [Arguments("https://tiles.example/{z}/{y}.pbf", false)]
    [Arguments("https://tiles.example/{z}/{x}.pbf", false)]
    [Arguments("/planet/{z}/{x}/{y}.pbf", false)]
    [Arguments("javascript:alert('{z}{x}{y}')", false)]
    [Arguments("", false)]
    [Arguments(null, false)]
    public async Task Only_Https_Addresses_With_All_Three_Places_Are_Valid(string? template, bool valid) =>
        await Assert.That(OpenFreeMapSource.IsValidTemplate(template)).IsEqualTo(valid);
}
