using Bunit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Tests.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Saving, exporting and sharing the second of two trips: what is
/// asked, what leaves the app and what the helm is told.</summary>
public sealed class TripActionsTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly BunitJSModuleInterop _files;
    private readonly FakeRouteApi _routes = new();
    private readonly FakeConfirmationService _asked = new();
    private readonly FakeToastService _toasts = new();
    private readonly TripActions _actions;

    // North for an hour and, after a gap, east with a turn at its middle.
    private static readonly TrackPoint[] Track =
    [
        .. Enumerable.Range(0, 60).Select(i => Point(i, 47 + i * 0.002, 8)),
        .. Enumerable.Range(0, 61).Select(i => Point(i + 600, 50 + Math.Min(i, 30) * 0.002, 8 + Math.Max(i - 30, 0) * 0.002)),
    ];
    private static readonly TrackSegment Trip = TrackSegmenter.Segment(Track, TimeSpan.FromMinutes(1))[1];
    private static readonly string Start = $"{Trip.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
    private static readonly string FileStem = "Trip " + Start.Replace(':', '-');

    private static TrackPoint Point(int minute, double latitude, double longitude) => new(
        TestClock.FixedUtcNow.AddMinutes(minute), latitude, longitude, 4, 1, null, null, null, null, 12.5);

    public TripActionsTests()
    {
        _files = _ctx.JSInterop.SetupModule("./js/platform/fileTransfer.js");
        _files.Mode = JSRuntimeMode.Loose;
        var js = _ctx.JSInterop.JSRuntime;
        var resources = new ResourceStore(_routes, new FakeWaypointApi(), new FakeNoteApi(), new FakeRegionApi(),
            new FakeSignalkClient(), NullLogger<ResourceStore>.Instance, TestClock.New());
        _actions = new TripActions(resources, _asked, _toasts, new FileDownload(js), new ShareService(js, _toasts),
            new FakeSettings { PositionFormat = CoordinateFormat.Dd }, new FakeUnitPreferences(UnitSystem.ImperialUs));
    }

    public void Dispose() => _ctx.Dispose();

    private Task SaveAsync() => _actions.SaveAsRouteAsync(Trip, Trip.PointsIn(Track));
    private Task ExportAsync() => _actions.ExportAsync(Trip, Trip.PointsIn(Track));

    private (string Name, string Content) Downloaded()
    {
        var arguments = _files.Invocations["triggerFileDownload"].Single().Arguments;
        return ((string)arguments[0]!, (string)arguments[1]!);
    }

    [Test]
    [Arguments("Out", "Out")]
    [Arguments("  ", null)]
    public async Task A_Saved_Trip_Is_A_Route_Of_Its_Turns_Under_The_Name_Given_Or_Its_Start(string entered, string? name)
    {
        string? stored = null;
        _routes.CreateHook = (id, n) =>
        {
            stored = n;
            return ResourceWriteResult<SignalkRoute>.Stored(new SignalkRoute { Id = id, Name = n });
        };
        _asked.AutoPromptValue = entered;

        await SaveAsync();

        name ??= $"Trip {Start}";
        await Assert.That(stored).IsEqualTo(name);
        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Success, $"Saved as route '{name}'")]);
        await Assert.That(_asked.LastMessage).Contains(" mi) as a route");
        await Assert.That(_asked.ConfirmLabel).IsEqualTo("Save");
        await Assert.That(_routes.CreatedLatLon.Select(p => (Math.Round(p[0], 3), Math.Round(p[1], 3))))
            .IsEquivalentTo([(50, 8), (50.06, 8), (50.06, 8.06)]);
    }

    [Test]
    public async Task Nothing_Leaves_The_App_When_The_Helm_Cancels()
    {
        _asked.AutoConfirm = false;

        await SaveAsync();
        await ExportAsync();

        await Assert.That(_asked.CallCount).IsEqualTo(2);
        await Assert.That(_routes.CreatedLatLon).IsEmpty();
        await Assert.That(_files.Invocations["triggerFileDownload"]).IsEmpty();
        await Assert.That(_toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Trip_Whose_Save_Got_No_Answer_Is_One_Route_After_The_Next_Try()
    {
        List<(string Id, string Name)> sent = [];
        bool answers = false;
        _routes.CreateHook = (id, name) =>
        {
            sent.Add((id, name));
            var route = new SignalkRoute { Id = id, Name = name };
            return answers
                ? ResourceWriteResult<SignalkRoute>.Stored(route)
                : ResourceWriteResult<SignalkRoute>.Failed(route, "timeout", null);
        };
        _asked.AutoPromptValue = "Out";
        await SaveAsync();
        await Assert.That(_toasts.Shown[^1].Message).Contains("Saving again writes over it");

        answers = true;
        _asked.AutoPromptValue = "Out and back";
        await SaveAsync();
        await SaveAsync();

        await Assert.That(sent.Take(2)).IsEquivalentTo([(sent[0].Id, "Out"), (sent[0].Id, "Out and back")]);
        await Assert.That(Guid.Parse(sent[0].Id).Version).IsEqualTo(4);
        await Assert.That(sent[2].Id).IsNotEqualTo(sent[0].Id).Because("a trip that is stored may be saved once more");
    }

    [Test]
    [Arguments(true, "Save route failed: no permission")]
    [Arguments(false, "Save route failed")]
    public async Task A_Save_That_Fails_Says_So_And_The_Next_One_Goes_Out(bool refused, string told)
    {
        _asked.AutoPromptValue = "Out";
        _routes.CreateHook = (_, _) => refused
            ? ResourceWriteResult<SignalkRoute>.Refused("no permission")
            : throw new InvalidOperationException("broken");
        await SaveAsync();
        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Error, told)]);

        _routes.CreateHook = FakeRouteApi.Stores;
        await SaveAsync();

        await Assert.That(_toasts.Shown[^1].Level).IsEqualTo(ToastLevel.Success);
    }

    [Test]
    public async Task A_Second_Save_While_One_Is_Under_Way_Only_Says_So()
    {
        int sent = 0;
        Task? second = null;
        _asked.AutoPromptValue = "Out";
        _routes.CreateHook = (id, name) =>
        {
            sent++;
            second ??= SaveAsync();
            return ResourceWriteResult<SignalkRoute>.Stored(new SignalkRoute { Id = id, Name = name });
        };

        await SaveAsync();
        await second!;

        await Assert.That(sent).IsEqualTo(1);
        await Assert.That(_toasts.Shown).IsEquivalentTo(
            [(ToastLevel.Warning, "This trip is being saved already"), (ToastLevel.Success, "Saved as route 'Out'")]);
    }

    [Test]
    [Arguments("Speed")]
    [Arguments("Course")]
    [Arguments("Depth")]
    public async Task A_Gpx_Has_The_Points_Of_The_Trip_And_The_Fields_The_Helm_Ticked(string ticked)
    {
        _asked.AutoChooseValue = "GPX";
        _asked.AutoMultiChooseValue = new HashSet<string> { ticked };

        await ExportAsync();

        var (name, content) = Downloaded();
        await Assert.That(name).IsEqualTo(FileStem + ".gpx");
        var points = content.Split("<trkpt")[1..];
        await Assert.That(points.Length).IsEqualTo(61);
        await Assert.That(points[0]).StartsWith(" lat=\"50.000000\"");
        await Assert.That(new[] { "speed", "course", "depth" }.Where(field => content.Contains($"<gpxtpx:{field}>")))
            .IsEquivalentTo([ticked.ToLowerInvariant()]);
        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Success, $"Exported {name}")]);
        await Assert.That(_asked.LastMessage).IsEqualTo("Include which per-point fields in the GPX?");
    }

    [Test]
    public async Task A_Gpx_Without_An_Answer_To_The_Fields_Is_Not_Made()
    {
        var asked = new ConfirmationService();
        asked.OnChanged += () =>
        {
            if (asked.Pending is ChoiceQuestion) asked.Pick("GPX");
            else asked.Resolve(false);
        };
        var js = _ctx.JSInterop.JSRuntime;
        var actions = new TripActions(null!, asked, _toasts, new FileDownload(js), new ShareService(js, _toasts),
            new FakeSettings(), new FakeUnitPreferences());

        await actions.ExportAsync(Trip, Trip.PointsIn(Track));

        await Assert.That(_files.Invocations["triggerFileDownload"]).IsEmpty();
        await Assert.That(_toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_GeoJson_Has_The_Points_Of_The_Trip()
    {
        _asked.AutoChooseValue = "GeoJSON";

        await ExportAsync();

        var (name, content) = Downloaded();
        await Assert.That(name).IsEqualTo(FileStem + ".geojson");
        await Assert.That(string.Concat(content.Where(c => !char.IsWhiteSpace(c)))).Contains("\"coordinates\":[[8,50],[8,50.002],");
    }

    [Test]
    public async Task An_Export_That_Cannot_Be_Made_Or_Saved_Says_So()
    {
        _asked.AutoChooseValue = "GeoJSON";
        await _actions.ExportAsync(Trip, [Track[0]]);
        await Assert.That(_toasts.Shown[^1].Message).Contains("no usable geometry");

        _files.SetupVoid("triggerFileDownload", _ => true).SetException(new JSException("blocked"));
        await ExportAsync();
        await Assert.That(_toasts.Shown[^1]).IsEqualTo((ToastLevel.Error, "Export failed"));
    }

    [Test]
    public async Task A_Share_Is_The_Text_Of_The_Trip_In_The_Units_And_Positions_Of_The_Helm()
    {
        _files.Setup<string>("shareOrCopy", _ => true).SetResult("shared");

        await _actions.ShareAsync(Trip);

        var arguments = _files.Invocations["shareOrCopy"].Single().Arguments;
        await Assert.That(arguments[0]).IsEqualTo($"Trip {Start}");
        await Assert.That((string)arguments[1]!).StartsWith($"Trip {Start}").And.Contains(" mi")
            .And.Contains(CoordinateText.Position(50, 8, CoordinateFormat.Dd));
        await Assert.That(_toasts.Shown).IsEquivalentTo([(ToastLevel.Success, "Shared")]);
    }
}
