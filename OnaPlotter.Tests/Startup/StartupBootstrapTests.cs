using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using OnaPlotter.Services;
using OnaPlotter.Services.Startup;

namespace OnaPlotter.Tests.Startup;

/// <summary>
/// The WASM host awaits each hosted service's StartAsync before the first
/// render, so every bootstrap must return promptly and never throw on a
/// runtime failure. Kicked tasks run in the background; their faults are
/// logged as warnings.
/// </summary>
public class StartupBootstrapTests
{
    /// <summary>Safety bound for waiting on a background warning. A
    /// passing wait returns as soon as the warning lands; the bound only
    /// matters when it never does, so it is sized for a loaded runner.</summary>
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);

    private static Task Pending() => new TaskCompletionSource().Task;

    private static async Task WaitForWarning(RecordingLogger<StartupBootstrapTests> logger, int count)
    {
        var deadline = DateTime.UtcNow + Prompt;
        while (logger.Entries.Count(e => e.Level == LogLevel.Warning) < count)
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for {count} warning(s)");
            await Task.Delay(10);
        }
    }

    [Test]
    [Arguments(false)] // a cancellation or a time-out
    [Arguments(true)] // before there is a task
    public async Task BackgroundKick_Logs_Warning_When_Work_Fails(bool synchronously)
    {
        var logger = new RecordingLogger<StartupBootstrapTests>();

        BackgroundKick.Run(() => synchronously
            ? throw new InvalidOperationException("boom")
            : Task.FromException(new TaskCanceledException("8s timeout")), logger, "x");

        await WaitForWarning(logger, 1);
        await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    public async Task SafetyBootstrap_Returns_Promptly_When_Mob_Recovery_Never_Completes()
    {
        var activated = false;
        var sut = new SafetyBootstrap(Pending, () => Task.CompletedTask, () => activated = true, new RecordingLogger<StartupBootstrapTests>());

        var start = sut.StartAsync(CancellationToken.None);

        await Assert.That(start.IsCompletedSuccessfully).IsTrue();
        await Assert.That(activated).IsTrue();
    }

    [Test]
    public async Task SafetyBootstrap_Logs_Warning_And_Still_Activates_When_Mob_Recovery_Faults()
    {
        var logger = new RecordingLogger<StartupBootstrapTests>();
        var activated = false;
        var sut = new SafetyBootstrap(
            () => Task.FromException(new HttpRequestException("offline")),
            () => Task.CompletedTask,
            () => activated = true,
            logger);

        await sut.StartAsync(CancellationToken.None);
        await WaitForWarning(logger, 1);

        await Assert.That(activated).IsTrue();
        await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    public async Task SafetyBootstrap_Activates_Subscribers_Only_After_Alarm_Rehydration()
    {
        var order = new List<string>();
        var rehydrate = new TaskCompletionSource();
        var sut = new SafetyBootstrap(
            Pending,
            () => { order.Add("rehydrate-start"); return rehydrate.Task; },
            () => order.Add("activate"),
            new RecordingLogger<StartupBootstrapTests>());

        var start = sut.StartAsync(CancellationToken.None);
        await Assert.That(start.IsCompleted).IsFalse();
        await Assert.That(order.Contains("activate")).IsFalse();

        rehydrate.SetResult();
        await start;

        await Assert.That(string.Join(",", order)).IsEqualTo("rehydrate-start,activate");
    }

    [Test]
    public async Task SafetyBootstrap_Logs_Warning_And_Still_Activates_When_Alarm_Rehydration_Throws()
    {
        var logger = new RecordingLogger<StartupBootstrapTests>();
        var activated = false;
        var sut = new SafetyBootstrap(
            Pending,
            () => Task.FromException(new InvalidOperationException("storage")),
            () => activated = true,
            logger);

        await sut.StartAsync(CancellationToken.None);

        await Assert.That(activated).IsTrue();
        await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    public async Task SettingsBootstrap_Does_Not_Complete_Until_Settings_Initialised()
    {
        var init = new TaskCompletionSource();
        var settings = SettingsProxy.Create(() => init.Task);
        var sut = new SettingsBootstrap(settings);

        var start = sut.StartAsync(CancellationToken.None);
        await Assert.That(start.IsCompleted).IsFalse();

        init.SetResult();
        await start;
        await Assert.That(start.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task StopAsync_Completes_Immediately_For_Every_Bootstrap()
    {
        IHostedService[] all =
        [
            new SettingsBootstrap(SettingsProxy.Create(() => Task.CompletedTask)),
            new ConnectionBootstrap(new IdleConnection(), new IdleConnection(), new IdleConnection(),
                new RecordingLogger<ConnectionBootstrap>()),
            new SafetyBootstrap(Pending, () => Task.CompletedTask, () => { }, new RecordingLogger<StartupBootstrapTests>()),
        ];

        foreach (var s in all)
        {
            await Assert.That(s.StopAsync(CancellationToken.None).IsCompletedSuccessfully).IsTrue();
        }
    }

    private sealed class IdleConnection : IAutoLogin, ISocketStarter, IResourceRefresher
    {
        public Task<bool> TryAutoLoginAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RefreshAllAsync(string cause = "manual") => Task.CompletedTask;
    }

    /// <summary>Minimal <see cref="IAppSettings"/> whose only live member is
    /// <c>InitializeAsync</c>.</summary>
    internal class SettingsProxy : DispatchProxy
    {
        private Func<Task> _init = () => Task.CompletedTask;

        public static IAppSettings Create(Func<Task> init)
        {
            var proxy = Create<IAppSettings, SettingsProxy>();
            ((SettingsProxy)(object)proxy)._init = init;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name switch
            {
                nameof(IAppSettings.InitializeAsync) => _init(),
                "get_" + nameof(IAppSettings.Units) => OnaPlotter.Utilities.UnitChoice.Server,
                "add_" + nameof(IAppSettings.OnSettingsChanged) => null,
                _ => throw new NotSupportedException(targetMethod?.Name),
            };
    }
}
