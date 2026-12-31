using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Tests.Startup;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

/// <summary><see cref="UnitPreferences"/>: whose units are shown, and that a
/// weak link never changes them.</summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class UnitPreferencesTests
{
    private static readonly ServerUnits InFeet = new(UnitSystem.NauticalImperialUs, "Nautical Imperial (US)", false, "");
    private static readonly ServerUnits InKilometres = new(UnitSystem.Metric, "Metric System", true, "");

    private sealed class Rig : IUnitPreferencesApi
    {
        public FakeSettings Settings { get; } = new();
        public FakeSignalkClient Client { get; } = new();
        public FakeBaseUrl Server { get; } = new();
        public FakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public LoginStatusPollerTests.FakeAuthApi Auth { get; } = new();
        public LoginStatusPoller Login { get; }
        public UnitPreferences Sut { get; }
        public ApiResult<ServerUnits> Answer { get; set; } = ApiResult<ServerUnits>.Ok(InFeet);
        public TaskCompletionSource<ApiResult<ServerUnits>>? Gate { get; set; }
        public int Asked { get; private set; }
        public int Changes { get; private set; }

        public Rig(ILogger<UnitPreferences>? log = null, bool listens = true)
        {
            Login = new LoginStatusPoller(Auth, Server, Time, NullLogger<LoginStatusPoller>.Instance);
            Sut = new UnitPreferences(this, Settings, Client, Server, Login, Time, log ?? NullLogger<UnitPreferences>.Instance);
            if (listens) Sut.Changed += () => Changes++;
        }

        public Task<ApiResult<ServerUnits>> GetAsync(CancellationToken ct)
        {
            Asked++;
            return Gate?.Task ?? Task.FromResult(Answer);
        }
    }

    [Test]
    public async Task UntilTheServerHasTold_OnasOwnUnits_ThenTheServers()
    {
        var rig = new Rig();
        await rig.Sut.StartAsync(default);
        await Assert.That(rig.Asked).IsEqualTo(0).Because("there is no connection yet");
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.NauticalMetric);

        rig.Client.Connect();

        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.NauticalImperialUs);
        await Assert.That(rig.Sut.Server).IsEqualTo(InFeet);
        await Assert.That(rig.Sut.State).IsEqualTo(ServerUnitsState.Offered);
        await Assert.That(rig.Changes).IsEqualTo(1);
    }

    [Test]
    public async Task AServerWithoutPreferences_LeavesOnasOwn()
    {
        var rig = new Rig { Answer = new ApiResult<ServerUnits>(true, null) };
        rig.Client.Connect();
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.NauticalMetric);
        await Assert.That(rig.Sut.State).IsEqualTo(ServerUnitsState.NotOffered);
        // The units stay, what is known of the server changed.
        await Assert.That(rig.Changes).IsEqualTo(1);
    }

    [Test]
    public async Task ConnectedAlreadyAtTheStart_ItAsks()
    {
        var rig = new Rig();
        rig.Client.Connect();
        int asked = rig.Asked;

        await rig.Sut.StartAsync(default);

        await Assert.That(rig.Asked).IsEqualTo(asked + 1);
    }

    [Test]
    public async Task AChoiceOnThisDevice_GoesFirst_AndTheServersReturnsWithIt()
    {
        var rig = new Rig();
        rig.Client.Connect();

        await rig.Settings.SetUnitsAsync(UnitChoice.ImperialUk);
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.ImperialUk);
        await Assert.That(rig.Sut.Server).IsEqualTo(InFeet);

        await rig.Settings.SetUnitsAsync(UnitChoice.Server);
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.NauticalImperialUs);
    }

    [Test]
    public async Task AnUnansweredQuestion_KeepsTheUnits_AndIsAskedAgainSoon()
    {
        var rig = new Rig();
        rig.Client.Connect();

        rig.Answer = ApiResult<ServerUnits>.Fail("timed out");
        rig.Client.Disconnect();
        rig.Client.Connect();
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.NauticalImperialUs);
        await Assert.That(rig.Sut.State).IsEqualTo(ServerUnitsState.Failed);

        rig.Answer = ApiResult<ServerUnits>.Ok(InKilometres);
        rig.Time.Advance(UnitPreferences.RetryInterval);
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.Metric);
        await Assert.That(rig.Sut.State).IsEqualTo(ServerUnitsState.Offered);
    }

    [Test]
    public async Task NotFound_AfterAnOffer_KeepsTheUnits_ButAnotherServersAnswerCounts()
    {
        var rig = new Rig();
        rig.Client.Connect();

        rig.Answer = new ApiResult<ServerUnits>(true, null);
        await rig.Sut.RefreshAsync();
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.NauticalImperialUs);
        await Assert.That(rig.Sut.Server).IsEqualTo(InFeet);
        await Assert.That(rig.Sut.State).IsEqualTo(ServerUnitsState.Failed);
        int asked = rig.Asked;
        rig.Time.Advance(UnitPreferences.RetryInterval);
        await Assert.That(rig.Asked).IsEqualTo(asked + 1);

        rig.Server.BaseUrl = "http://other.local";
        await rig.Sut.RefreshAsync();
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.NauticalMetric);
        await Assert.That(rig.Sut.State).IsEqualTo(ServerUnitsState.NotOffered);
    }

    [Test]
    public async Task ThePreferenceIsReadAgainNowAndThen_AndTellsOnlyOfAChange()
    {
        var rig = new Rig();
        rig.Client.Connect();
        await Assert.That(rig.Changes).IsEqualTo(1);

        rig.Time.Advance(UnitPreferences.RereadInterval);
        await Assert.That(rig.Asked).IsEqualTo(2);
        await Assert.That(rig.Changes).IsEqualTo(1);

        rig.Answer = ApiResult<ServerUnits>.Ok(InKilometres);
        rig.Time.Advance(UnitPreferences.RereadInterval);
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.Metric);
        await Assert.That(rig.Changes).IsEqualTo(2);
    }

    [Test]
    public async Task WithoutAConnection_ItIsNotAsked()
    {
        var rig = new Rig();
        rig.Client.Connect();
        rig.Client.Disconnect();
        rig.Time.Advance(UnitPreferences.RereadInterval);
        await Assert.That(rig.Asked).IsEqualTo(1);
        rig.Client.Connect();
        await Assert.That(rig.Asked).IsEqualTo(2);
    }

    [Test]
    public async Task ALoginInAnotherTab_AsksAgain()
    {
        var rig = new Rig();
        rig.Auth.Next = new LoginStatus { AuthenticationRequired = true, Status = "notLoggedIn" };
        await rig.Login.RefreshAsync();
        rig.Client.Connect();

        rig.Auth.Next = new LoginStatus { AuthenticationRequired = true, Status = "loggedIn" };
        await rig.Login.RefreshAsync();

        await Assert.That(rig.Asked).IsEqualTo(2);
    }

    [Test]
    public async Task AnotherServer_EndsThePreferenceOfTheLastOne_AndItsLateAnswerIsNotTaken()
    {
        var rig = new Rig();
        rig.Client.Connect();
        rig.Gate = new();
        var asking = rig.Sut.RefreshAsync();

        rig.Server.BaseUrl = "http://other.local";
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.NauticalMetric);
        await Assert.That(rig.Sut.Server).IsNull();

        var late = rig.Gate;
        rig.Gate = null;
        rig.Answer = ApiResult<ServerUnits>.Ok(InKilometres);
        late.SetResult(ApiResult<ServerUnits>.Ok(InFeet));
        await asking;

        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.Metric);
    }

    [Test]
    public async Task ARequestDuringAnother_IsAskedAfterIt()
    {
        // The login may have changed since the first one went out.
        var rig = new Rig();
        rig.Gate = new();
        rig.Client.Connect();
        _ = rig.Sut.RefreshAsync();
        await Assert.That(rig.Asked).IsEqualTo(1);

        var first = rig.Gate;
        rig.Gate = null;
        first.SetResult(ApiResult<ServerUnits>.Ok(InFeet));
        await Task.Yield();

        await Assert.That(rig.Asked).IsEqualTo(2);
    }

    [Test]
    public async Task AnUnexpectedError_IsAFailure_AndEndsNothing()
    {
        var rig = new Rig();
        rig.Client.Connect();
        rig.Gate = new();
        rig.Gate.SetException(new InvalidOperationException("odd"));
        await rig.Sut.RefreshAsync();
        await Assert.That(rig.Sut.State).IsEqualTo(ServerUnitsState.Failed);
        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.NauticalImperialUs);

        rig.Gate = null;
        rig.Time.Advance(UnitPreferences.RetryInterval);
        await Assert.That(rig.Sut.State).IsEqualTo(ServerUnitsState.Offered);
    }

    [Test]
    public async Task UnitsOnaDoesNotHave_AreLoggedOnce()
    {
        var log = new RecordingLogger<UnitPreferences>();
        var rig = new Rig(log) { Answer = ApiResult<ServerUnits>.Ok(InFeet with { Unknown = "psi for pressure" }) };
        rig.Client.Connect();
        await rig.Sut.RefreshAsync();

        await Assert.That(log.Entries.Count).IsEqualTo(1);
        await Assert.That(log.Entries[0].Message).Contains("psi for pressure");
    }

    [Test]
    public async Task AChoiceMadeBeforeAnythingListens_Counts()
    {
        var rig = new Rig(listens: false);

        await rig.Settings.SetUnitsAsync(UnitChoice.Metric);

        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.Metric);
    }

    // The host stops it, and the container disposes it once more.
    [Test]
    public async Task AnAnswerAfterTheEnd_IsNotTaken()
    {
        var rig = new Rig { Gate = new() };
        rig.Client.Connect();
        var late = rig.Gate;

        await rig.Sut.StopAsync(default);
        rig.Sut.Dispose();
        late.SetResult(ApiResult<ServerUnits>.Ok(InFeet));

        await Assert.That(rig.Sut.Current).IsEqualTo(UnitSystem.NauticalMetric);
        await Assert.That(rig.Changes).IsEqualTo(0);
    }

    [Test]
    public async Task AfterTheEnd_NothingIsAskedOrTold()
    {
        var rig = new Rig();
        rig.Client.Connect();
        await rig.Sut.StopAsync(default);
        await rig.Settings.SetUnitsAsync(UnitChoice.Metric);
        rig.Client.Connect();
        rig.Time.Advance(UnitPreferences.RereadInterval);
        await rig.Sut.RefreshAsync();
        await Assert.That(rig.Asked).IsEqualTo(1);
        await Assert.That(rig.Changes).IsEqualTo(1);
    }
}
