using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Services.Pois;
using OnaPlotter.Tests.Startup;

namespace OnaPlotter.Tests.Services.Pois;

public class CrowsNestPresenceTests
{
    private sealed class Rig : IDisposable
    {
        public FakeCrowsNestNotesApi Api { get; } = new() { Presence = ApiResult<bool>.Ok(false) };
        public FakeSignalkClient Client { get; } = new();
        public TimerAwareFakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public LoginStatusPollerTests.FakeAuthApi Auth { get; } = new();
        public LoginStatusPoller Login { get; }
        public CrowsNestPresence Sut { get; }
        public int Changes { get; private set; }

        public Rig()
        {
            Login = new LoginStatusPoller(Auth, new FakeBaseUrl(), Time, NullLogger<LoginStatusPoller>.Instance);
            Sut = new CrowsNestPresence(Api, Client, Login, Time, NullLogger<CrowsNestPresence>.Instance);
            Sut.Changed += () => Changes++;
        }

        public void Dispose()
        {
            Sut.Dispose();
            Login.Dispose();
        }
    }

    [Test]
    public async Task It_Appears_On_The_Third_Read_After_The_Link_Came_Up()
    {
        using var rig = new Rig();

        rig.Client.Connect();
        await rig.Time.AdvanceWhenArmedAsync(1, TimeSpan.FromSeconds(5));
        await Eventually.Is(() => rig.Api.PresenceReads == 2);
        rig.Api.Presence = ApiResult<bool>.Ok(true);
        await rig.Time.AdvanceWhenArmedAsync(2, TimeSpan.FromSeconds(10));
        await Eventually.Is(() => rig.Sut.IsPresent);

        await Assert.That(rig.Api.PresenceReads).IsEqualTo(3);
        await Assert.That(rig.Changes).IsEqualTo(1);
    }

    [Test]
    public async Task A_Read_That_Fails_Keeps_What_Was_Said_Last()
    {
        using var rig = new Rig();
        rig.Api.Presence = ApiResult<bool>.Ok(true);
        rig.Sut.Refresh();

        rig.Api.Presence = ApiResult<bool>.Fail("HTTP 503", 503);
        rig.Sut.Refresh();
        await Assert.That(rig.Sut.IsPresent).IsTrue();

        rig.Api.Presence = ApiResult<bool>.Ok(true);
        rig.Sut.Refresh();
        await Assert.That(rig.Changes).IsEqualTo(1);

        rig.Api.Presence = ApiResult<bool>.Ok(false);
        rig.Sut.Refresh();
        await Assert.That(rig.Sut.IsPresent).IsFalse();
        await Assert.That(rig.Changes).IsEqualTo(2);
    }

    [Test]
    public async Task On_A_New_Link_The_First_Absent_Is_Not_Believed()
    {
        using var rig = new Rig();
        rig.Api.Presence = ApiResult<bool>.Ok(true);
        rig.Client.Connect();
        rig.Api.Presence = ApiResult<bool>.Ok(false);
        rig.Client.Disconnect();

        rig.Client.Connect();
        await Assert.That(rig.Sut.IsPresent).IsTrue();

        await rig.Time.AdvanceWhenArmedAsync(2, TimeSpan.FromSeconds(5));
        await Eventually.Is(() => !rig.Sut.IsPresent);
    }

    [Test]
    public async Task A_Slow_First_Read_Leaves_The_Retries_Running()
    {
        using var rig = new Rig();
        rig.Api.Presence = ApiResult<bool>.Ok(true);
        rig.Client.Connect();
        rig.Client.Disconnect();
        rig.Api.Presence = ApiResult<bool>.Ok(false);
        var slow = rig.Api.PresenceGate = new();
        rig.Client.Connect();

        await rig.Time.AdvanceWhenArmedAsync(2, TimeSpan.FromSeconds(5));
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(10), 1);
        slow.SetResult(ApiResult<bool>.Ok(false));

        await Eventually.Is(() => !rig.Sut.IsPresent);
    }

    [Test]
    public async Task A_Lost_Link_Ends_The_Retries()
    {
        using var rig = new Rig();
        rig.Client.Connect();
        rig.Client.Disconnect();

        rig.Time.Advance(TimeSpan.FromSeconds(30));

        await Assert.That(rig.Api.PresenceReads).IsEqualTo(1);
    }

    [Test]
    public async Task A_Change_Of_The_Login_Reads_Again()
    {
        using var rig = new Rig();
        rig.Api.Presence = ApiResult<bool>.Ok(true);
        rig.Auth.Next = new LoginStatus { AuthenticationRequired = true, Status = "notLoggedIn" };

        await rig.Login.RefreshAsync();

        await Assert.That(rig.Sut.IsPresent).IsTrue();
    }
}
