using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>The three limits of <see cref="StreamWatchdog"/>.</summary>
public class StreamWatchdogTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);
    private readonly FakeTimeProvider _clock = new();

    private StreamWatchdog New(CancellationToken stop = default) => new(_clock, stop);

    private async Task ExpiresAfter(StreamWatchdog dog, TimeSpan limit)
    {
        _clock.Advance(limit - Tick);
        await Assert.That(dog.Expired).IsFalse();
        _clock.Advance(Tick);
        await Assert.That(dog.Expired).IsTrue();
        await Assert.That(dog.Token.IsCancellationRequested).IsTrue();
        await Assert.That(dog.Limit).IsEqualTo(limit);
    }

    [Test]
    public async Task A_Handshake_Has_Its_Own_Limit()
    {
        using var dog = New();
        await ExpiresAfter(dog, StreamWatchdog.HandshakeLimit);
    }

    [Test]
    public async Task Every_Frame_Starts_The_Silence_Again()
    {
        using var dog = New();
        dog.Heard();
        _clock.Advance(StreamWatchdog.ReceiveLimit - Tick);
        dog.Heard();
        await ExpiresAfter(dog, StreamWatchdog.ReceiveLimit);
    }

    [Test]
    public async Task A_Suspect_Link_Has_The_Short_Limit_Whatever_It_Brings()
    {
        using var dog = New();
        dog.Suspected();
        _clock.Advance(StreamWatchdog.ResumeLimit / 2);
        dog.Heard();
        await Assert.That(dog.Suspect).IsTrue();

        _clock.Advance(StreamWatchdog.ResumeLimit / 2 - Tick);
        await Assert.That(dog.Expired).IsFalse();
        _clock.Advance(Tick);
        await Assert.That(dog.Expired).IsTrue();
        await Assert.That(dog.Limit).IsEqualTo(StreamWatchdog.ResumeLimit);
        await Assert.That(dog.Suspect).IsTrue();
    }

    [Test]
    public async Task A_Proof_Clears_The_Suspicion()
    {
        using var dog = New();
        dog.Suspected();
        dog.Proved();
        await Assert.That(dog.Suspect).IsFalse();
        await ExpiresAfter(dog, StreamWatchdog.ReceiveLimit);
    }

    [Test]
    public async Task A_Resume_Just_Before_The_Usual_Limit_Leaves_Time_For_The_Proof()
    {
        using var dog = New();
        dog.Heard();
        _clock.Advance(StreamWatchdog.ReceiveLimit - Tick);
        dog.Suspected();
        await ExpiresAfter(dog, StreamWatchdog.ResumeLimit);
    }

    [Test]
    public async Task A_Proof_After_The_Limit_Ran_Out_Comes_Too_Late()
    {
        using var dog = New();
        dog.Suspected();
        _clock.Advance(StreamWatchdog.ResumeLimit);
        dog.Proved();
        await Assert.That(dog.Suspect).IsTrue();
        await Assert.That(dog.Limit).IsEqualTo(StreamWatchdog.ResumeLimit);
    }

    [Test]
    public async Task Stopping_The_Client_Cancels_Without_Expiring()
    {
        using var stop = new CancellationTokenSource();
        using var dog = New(stop.Token);
        await stop.CancelAsync();
        await Assert.That(dog.Token.IsCancellationRequested).IsTrue();
        await Assert.That(dog.Expired).IsFalse();
    }

    [Test]
    public async Task A_Link_Given_Up_Stays_So_Whatever_It_Still_Brings()
    {
        using var dog = New();
        _clock.Advance(StreamWatchdog.HandshakeLimit);

        dog.Heard();

        await Assert.That(dog.Expired).IsTrue();
        await Assert.That(dog.Limit).IsEqualTo(StreamWatchdog.HandshakeLimit);
    }
}
