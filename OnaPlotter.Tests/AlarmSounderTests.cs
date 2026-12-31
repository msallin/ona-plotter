using Bunit;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Tests.Components;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests;

/// <summary>What the player is told. Which interval an alarm and a lost link
/// get is in <see cref="AlarmAudioPolicyTests"/>.</summary>
public class AlarmSounderTests
{
    private const string Module = "./js/platform/audioAlert.js";

    private static readonly AlarmInfo Danger = AlarmFixture.Alarm(AlarmSeverity.Danger);
    private static readonly AlarmInfo Warning = AlarmFixture.Alarm(AlarmSeverity.Warn, "urn:b");

    private sealed class Rig : IAsyncDisposable
    {
        public AlarmFixture Page { get; } = new();
        public FakeSignalkClient Signalk { get; } = new();
        public FakeToastService Toasts { get; } = new();
        public RecordingLogger<AlarmSounder> Log { get; } = new();
        public BunitJSModuleInterop Player { get; }
        public AlarmSounder Sounder { get; }

        public Rig(Func<IJSRuntime, IJSRuntime>? runtime = null)
        {
            Player = Page.JSInterop.SetupModule(Module);
            Player.Mode = JSRuntimeMode.Loose;
            var js = Page.JSInterop.JSRuntime;
            Sounder = new AlarmSounder(runtime?.Invoke(js) ?? js, Page.Alarms, Signalk, Toasts, Log);
        }

        /// <summary>"start 1000" or "stop", oldest first.</summary>
        public IEnumerable<string> Told => Player.Invocations
            .Select(c => c.Identifier switch
            {
                "startAlarm" => $"start {c.Arguments[0]}",
                "stopAlarm" => "stop",
                _ => c.Identifier,
            });

        public ValueTask DisposeAsync() => Page.DisposeAsync();
    }

    private static async Task<Rig> LoadedAsync()
    {
        var rig = new Rig();
        await rig.Sounder.LoadAsync();
        return rig;
    }

    [Test]
    public async Task It_Starts_Changes_And_Stops_With_The_Alarm_That_Sounds()
    {
        await using var rig = await LoadedAsync();
        await Assert.That(rig.Told).IsEmpty();

        rig.Page.Raise(Warning);
        rig.Page.Raise(Warning, Danger);
        rig.Page.Raise(Warning);
        rig.Page.Raise();

        await Assert.That(rig.Told).IsEquivalentTo(["start 3000", "start 1000", "start 3000", "stop"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Another_Alarm_At_The_Same_Interval_Is_Heard_At_Once_A_New_Text_Is_Not()
    {
        await using var rig = await LoadedAsync();

        rig.Page.Raise(Danger);
        rig.Page.Raise(Danger with { Message = "Aurora 0.05 NM" });
        rig.Page.Raise(AlarmFixture.Alarm(AlarmSeverity.Danger, "urn:c"));

        await Assert.That(rig.Told).IsEquivalentTo(["start 1000", "start 1000"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Mute_Hands_The_Sound_To_The_Next_Alarm()
    {
        await using var rig = await LoadedAsync();
        rig.Page.Raise(Danger, Warning);

        await rig.Page.Alarms.MuteAsync(Danger);
        await rig.Page.Alarms.MuteAsync(Warning);

        await Assert.That(rig.Told).IsEquivalentTo(["start 1000", "start 3000", "stop"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Lost_Link_Sounds_Until_It_Is_Back()
    {
        await using var rig = await LoadedAsync();

        rig.Signalk.Connect();
        rig.Signalk.Disconnect();
        rig.Signalk.Disconnect();
        rig.Signalk.Connect();

        await Assert.That(rig.Told).IsEquivalentTo(["start 3000", "stop"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Link_And_The_Alarms_Never_Undo_Each_Other()
    {
        await using var rig = await LoadedAsync();
        rig.Signalk.Connect();
        rig.Page.Raise(Danger);

        // Neither slowed by the loss nor silenced by the return.
        rig.Signalk.Disconnect();
        rig.Signalk.Connect();
        await Assert.That(rig.Told).IsEquivalentTo(["start 1000"], CollectionOrdering.Matching);

        rig.Signalk.Disconnect();
        rig.Page.Raise();
        await Assert.That(rig.Told).IsEquivalentTo(["start 1000", "start 3000"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task What_Came_Before_The_Player_Sounds_Once_It_Is_Loaded()
    {
        var held = new HeldImport(Module);
        await using var rig = new Rig(held.Around);
        var loading = rig.Sounder.LoadAsync();
        rig.Page.Raise(Danger);
        await Assert.That(rig.Told).IsEmpty();

        held.Arrive.SetResult();
        await loading;

        await Assert.That(rig.Told).IsEquivalentTo(["start 1000"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Sound_That_Cannot_Start_Offers_Another_Try()
    {
        await using var rig = new Rig();
        rig.Page.Raise(Danger);
        var start = rig.Player.SetupVoid("startAlarm", _ => true);
        start.SetException(new JSException("blocked"));

        await rig.Sounder.LoadAsync();

        await Assert.That(rig.Toasts.Shown).IsEquivalentTo([(ToastLevel.Error, "Alarm sound unavailable")]);
        await Assert.That(rig.Log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
        await Assert.That(rig.Toasts.ActionLabels).IsEquivalentTo(["Retry"]);

        // The card's Retry.
        start.SetVoidResult();
        await rig.Toasts.Actions.Single()();
        await Assert.That(rig.Told).IsEquivalentTo(["start 1000", "start 1000"], CollectionOrdering.Matching);
        await Assert.That(rig.Toasts.Shown).Count().IsEqualTo(1);
    }

    [Test]
    public async Task A_Player_That_Fails_Later_Is_Logged_And_Told_Of_The_Next_Alarm()
    {
        await using var rig = await LoadedAsync();
        var start = rig.Player.SetupVoid("startAlarm", _ => true);
        start.SetException(new JSException("no context"));

        rig.Page.Raise(Warning);
        await Assert.That(rig.Log.Entries.Single().Level).IsEqualTo(LogLevel.Error);

        start.SetVoidResult();
        rig.Page.Raise(Warning, Danger);
        await Assert.That(rig.Told).IsEquivalentTo(["start 3000", "start 1000"], CollectionOrdering.Matching);
    }
}
