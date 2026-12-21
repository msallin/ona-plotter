using Bunit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="AppUpdateService"/>'s contract with
/// <c>platform/swUpdate.js</c>: it watches for a waiting build, raises
/// <see cref="AppUpdateService.UpdateReady"/> once, and hands over only
/// when asked, falling back to a reload when nothing waits.
/// </summary>
public class AppUpdateServiceTests
{
    private static (AppUpdateService service, BunitJSModuleInterop module) Create(BunitContext ctx,
        bool hasWorker = true, string persistence = "persistent")
    {
        var module = ctx.JSInterop.SetupModule(AppUpdateService.ModulePath);
        module.Setup<bool>("watchForUpdate", _ => true).SetResult(hasWorker);
        module.Setup<string>("requestPersistentStorage").SetResult(persistence);
        return (new AppUpdateService(ctx.JSInterop.JSRuntime, NullLogger<AppUpdateService>.Instance), module);
    }

    [Test]
    public async Task StartAsync_Watches_With_The_Callback_Name_And_Reports_The_Worker()
    {
        using var ctx = new BunitContext();
        var (service, module) = Create(ctx);

        await service.StartAsync();
        await service.StartAsync();

        await Assert.That(service.HasServiceWorker).IsTrue();
        var watches = module.Invocations["watchForUpdate"];
        await Assert.That(watches.Count).IsEqualTo(1);
        await Assert.That(watches[0].Arguments[1]).IsEqualTo(nameof(AppUpdateService.OnUpdateReady));
        await Assert.That(watches[0].Arguments[2]).IsEqualTo(nameof(AppUpdateService.OnInstallFailed));
    }

    [Test]
    public async Task No_Worker_Leaves_HasServiceWorker_False()
    {
        using var ctx = new BunitContext();
        var (service, _) = Create(ctx, hasWorker: false);
        await service.StartAsync();
        await Assert.That(service.HasServiceWorker).IsFalse();
    }

    [Test]
    public async Task A_Failed_Watch_Leaves_Reloads_As_The_Update_Path()
    {
        // A dropped link during boot: no chip from the worker, no crash.
        using var ctx = new BunitContext();
        ctx.JSInterop.SetupModule(AppUpdateService.ModulePath).Setup<bool>("watchForUpdate", _ => true)
            .SetException(new JSException("Importing a module script failed."));
        var service = new AppUpdateService(ctx.JSInterop.JSRuntime, NullLogger<AppUpdateService>.Instance);

        await service.StartAsync();

        await Assert.That(service.HasServiceWorker).IsFalse();
        await Assert.That(await service.ApplyUpdateAsync()).IsFalse();
    }

    [Test]
    public async Task StartAsync_Asks_For_Persistent_Storage_Once()
    {
        // Best-effort storage may be evicted, and the offline build with it.
        using var ctx = new BunitContext();
        var (service, module) = Create(ctx, persistence: "best-effort");
        int changes = 0;
        service.OnChanged += () => changes++;
        await Assert.That(service.StoragePersistence).IsEqualTo(StoragePersistence.Unknown);

        await service.StartAsync();
        await service.StartAsync();

        await Assert.That(service.StoragePersistence).IsEqualTo(StoragePersistence.BestEffort);
        await Assert.That(module.Invocations["requestPersistentStorage"].Count).IsEqualTo(1);
        await Assert.That(changes).IsEqualTo(1);
    }

    [Test]
    [Arguments("persistent", StoragePersistence.Persistent)]
    [Arguments("best-effort", StoragePersistence.BestEffort)]
    [Arguments("unsupported", StoragePersistence.Unsupported)]
    [Arguments("", StoragePersistence.Unsupported)]
    [Arguments(null, StoragePersistence.Unsupported)]
    public async Task ParsePersistence_Maps_The_Module_Answer(string? answer, StoragePersistence expected)
    {
        await Assert.That(AppUpdateService.ParsePersistence(answer)).IsEqualTo(expected);
    }

    [Test]
    public async Task OnUpdateReady_Raises_Once()
    {
        using var ctx = new BunitContext();
        var (service, _) = Create(ctx);
        int changes = 0;
        service.OnChanged += () => changes++;

        service.OnUpdateReady();
        service.OnUpdateReady();

        await Assert.That(service.UpdateReady).IsTrue();
        await Assert.That(changes).IsEqualTo(1);
    }

    [Test]
    public async Task ApplyUpdateAsync_Returns_Whether_A_Build_Took_Over()
    {
        using var ctx = new BunitContext();
        var (service, module) = Create(ctx);
        module.Setup<bool>("applyUpdate").SetResult(true);
        await service.StartAsync();

        await Assert.That(await service.ApplyUpdateAsync()).IsTrue();
    }

    [Test]
    public async Task ApplyUpdateAsync_Before_Start_Falls_Back()
    {
        using var ctx = new BunitContext();
        var (service, _) = Create(ctx);
        await Assert.That(await service.ApplyUpdateAsync()).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PollAsync_Passes_Whether_The_Host_Has_A_New_Build(bool hostHasNewBuild)
    {
        using var ctx = new BunitContext();
        var (service, module) = Create(ctx);
        module.SetupVoid("poll", _ => true).SetVoidResult();
        await service.StartAsync();

        await service.PollAsync(hostHasNewBuild);

        var polls = module.Invocations["poll"];
        await Assert.That(polls.Count).IsEqualTo(1);
        await Assert.That(polls[0].Arguments[0]).IsEqualTo(hostHasNewBuild);
    }

    [Test]
    public async Task A_Later_Successful_Install_Clears_The_Failure()
    {
        // Settings must not show "update failed" next to "Update ready".
        using var ctx = new BunitContext();
        var (service, _) = Create(ctx);
        service.OnInstallFailed("TypeError");

        service.OnUpdateReady();

        await Assert.That(service.InstallFailure).IsNull();
    }

    [Test]
    public async Task DisposeAsync_Stops_The_Js_Callbacks_First()
    {
        using var ctx = new BunitContext();
        var (service, module) = Create(ctx);
        module.SetupVoid("stopWatching").SetVoidResult();
        await service.StartAsync();

        await service.DisposeAsync();

        await Assert.That(module.Invocations["stopWatching"].Count).IsEqualTo(1);
    }

    [Test]
    public async Task OnInstallFailed_Records_The_Reason_And_Raises()
    {
        // The Settings note shows it; the next poll retries the update.
        using var ctx = new BunitContext();
        var (service, _) = Create(ctx);
        int changes = 0;
        service.OnChanged += () => changes++;
        await Assert.That(service.InstallFailure).IsNull();

        service.OnInstallFailed("QuotaExceededError");

        await Assert.That(service.InstallFailure).IsEqualTo("QuotaExceededError");
        await Assert.That(changes).IsEqualTo(1);
    }
}
