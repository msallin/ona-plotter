using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Models;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services.Js;

/// <summary>
/// Which engine a boot asked for and how the boot is counted.
/// </summary>
/// <param name="Requested">The engine to start.</param>
/// <param name="FromOverride">Picked by <c>?mapEngine=</c>, not the
/// persisted setting.</param>
/// <param name="Attempt">The boot as counted in
/// <see cref="IMapEngineSettings.MapEngineBootAttempts"/>, which clears once
/// the engine has settled; null for a boot that is not counted.</param>
public sealed record MapEngineBootDecision(MapEngineKind Requested, bool FromOverride, MapEngineBootAttempt? Attempt = null);

/// <summary>
/// The rollback rule for an iPad PWA with no URL bar: a persisted
/// non-Leaflet engine counts each boot before it starts and clears the
/// count once the engine has settled (<see cref="IMapEngineHealth.Settled"/>:
/// it drew and went on drawing); after <see cref="MaxFailedBoots"/> boots
/// that never did, the next boot reverts the setting to Leaflet and
/// says so in a pinned toast. A hidden page, and one left or reloaded right
/// after it was shown, is no failed boot (<see cref="MapEngineBootAttempt"/>).
/// A boot that cannot be counted (a full storage) is Leaflet and says so:
/// one that kills the page would repeat for good. The chart and the History
/// page share the one count: a good boot of either clears what the other's
/// failed ones left. The error bar's "Chart: use Leaflet" link
/// (<c>?mapEngine=leaflet&amp;rollback=1</c>) makes Leaflet the persisted
/// choice and clears the count before the engine starts, so the rollback
/// holds even when the page dies again before Leaflet draws. A plain
/// <c>?mapEngine=</c> override, Leaflet included, lasts one boot and
/// writes nothing.
/// <para>A plain Leaflet boot reads the persisted engine and writes
/// nothing.</para>
/// </summary>
public sealed class MapEngineBootGuard
{
    /// <summary>Consecutive boots that never settled before the
    /// guard reverts to Leaflet.</summary>
    public const int MaxFailedBoots = 2;

    public const string RevertedMessage = "Chart engine failed twice: back on Leaflet";

    public const string NotCountedMessage =
        "The browser's storage is full: using Leaflet, as the chosen chart engine can't start safely";

    private readonly IMapEngineSettings _settings;
    private readonly IToastService _toasts;
    private readonly ILogger _logger;
    private readonly IPageVisibility? _visibility;
    private readonly TimeProvider _time;
    // The last counted boot: the page's visibility is its business until the
    // next boot.
    private MapEngineBootAttempt? _last;

    /// <param name="visibility">Whether the page is hidden; null (outside a
    /// browser) counts it as shown.</param>
    public MapEngineBootGuard(IMapEngineSettings settings, IToastService toasts, ILogger logger,
        IPageVisibility? visibility, TimeProvider time)
    {
        _settings = settings;
        _toasts = toasts;
        _logger = logger;
        _visibility = visibility;
        _time = time;
    }

    /// <summary>Decide the engine for this boot. A rollback override
    /// persists Leaflet and clears the counter (writing only what
    /// differs). Any other override is used as is and touches neither
    /// setting, so neither a failing override nor browser Back to an
    /// override URL can change the helm's setting. A boot whose engine is
    /// still loading was left for this one: it is taken back first, as its
    /// page can only do so once the load is over.</summary>
    public async Task<MapEngineBootDecision> BeginAsync(MapEngineOverride? requested)
    {
        if (_last is { IsLoading: true } left) await AbandonAsync(left);
        _last?.End();
        if (requested is { } over)
        {
            if (over.Rollback && over.Kind == MapEngine.Fallback)
            {
                if (_settings.MapEngine != MapEngine.Fallback)
                    await _settings.SetMapEngineQuietAsync(MapEngine.Fallback);
                if (_settings.MapEngineBootAttempts != 0)
                    await _settings.SetMapEngineBootAttemptsAsync(0);
            }
            return new MapEngineBootDecision(over.Kind, FromOverride: true);
        }

        var persisted = _settings.MapEngine;
        if (persisted == MapEngine.Fallback)
            return new MapEngineBootDecision(MapEngine.Fallback, FromOverride: false);

        int attempts = _settings.MapEngineBootAttempts;
        if (attempts >= MaxFailedBoots)
        {
            await _settings.SetMapEngineBootAttemptsAsync(0);
            await _settings.SetMapEngineQuietAsync(MapEngine.Fallback);
            _logger.LogHandledError(
                $"[mapEngine] {MapEngine.DisplayName(persisted)} did not keep drawing in {attempts} boots in a row; reverted to Leaflet");
            _toasts.Pinned(RevertedMessage, ToastLevel.Warning);
            return new MapEngineBootDecision(MapEngine.Fallback, FromOverride: false);
        }

        // Persisted before the engine starts: a boot that crashes the
        // page never gets to write anything afterwards.
        var attempt = _last = new MapEngineBootAttempt(_settings, _time, _logger);
        if (await attempt.StartAsync(_visibility))
            return new MapEngineBootDecision(persisted, FromOverride: false, attempt);
        _logger.LogHandledError(
            $"[mapEngine] the boot of {MapEngine.DisplayName(persisted)} could not be stored; using Leaflet");
        _toasts.Pinned(NotCountedMessage, ToastLevel.Warning);
        return new MapEngineBootDecision(MapEngine.Fallback, FromOverride: false);
    }

    /// <summary>The engine this boot started has settled: the count
    /// clears.</summary>
    public async Task RecordSettledAsync(MapEngineBootDecision decision)
    {
        // Entry point of fire-and-forget work (the Settled event): a
        // failure here must not go unobserved, and must not reach the page.
        try
        {
            if (decision.Attempt is not { } attempt) return;
            attempt.End();
            await _settings.SetMapEngineBootAttemptsAsync(0);
        }
        catch (Exception ex)
        {
            _logger.LogHandledError("[mapEngine] recording the good boot failed", ex);
        }
    }

    /// <summary>The Map page left before the engine could start (the
    /// helm tapped away during the import): take back the attempt this
    /// boot counted, so quick page switches never revert the setting.
    /// A null decision is a no-op.</summary>
    public async Task AbandonAsync(MapEngineBootDecision? decision)
    {
        if (decision?.Attempt is { } attempt) await AbandonAsync(attempt);
    }

    private static async Task AbandonAsync(MapEngineBootAttempt attempt)
    {
        attempt.End();
        await attempt.TakeBackAsync();
    }

    /// <summary>The engine failed to start and Leaflet stands in for it: the
    /// attempt stays as it is, however soon the page is hidden.</summary>
    public void KeepAttempt(MapEngineBootDecision decision) => decision.Attempt?.End();

    /// <summary>A fire-and-forget <see cref="AbandonAsync"/> (a page's
    /// dispose): a failure is logged, never thrown or left unobserved.</summary>
    public async Task AbandonQuietlyAsync(MapEngineBootDecision? decision)
    {
        try { await AbandonAsync(decision); }
        catch (Exception ex) { _logger.LogHandledError("[mapEngine] taking back the boot attempt failed", ex); }
    }

    /// <summary>The engine this boot started stopped drawing for good
    /// (<see cref="IMapEngineHealth.Failed"/>: frames that keep failing, a
    /// restore that cannot rebuild, a start that threw), perhaps after it
    /// had settled and cleared the count. That is no flaky boot the count
    /// should give a second chance: the persisted engine goes back to
    /// Leaflet at once, so the next boot (the "reload to use Leaflet" the
    /// toast promises) is Leaflet even after a settled one, until the
    /// helm picks the engine again. An override boot persists nothing and
    /// changes nothing. Fire and forget: a failure is logged.</summary>
    public async Task RecordFailureAsync(MapEngineBootDecision decision)
    {
        try
        {
            if (decision.FromOverride || decision.Requested == MapEngine.Fallback) return;
            decision.Attempt?.End();
            if (_settings.MapEngineBootAttempts != 0) await _settings.SetMapEngineBootAttemptsAsync(0);
            if (_settings.MapEngine != MapEngine.Fallback) await _settings.SetMapEngineQuietAsync(MapEngine.Fallback);
            _logger.LogHandledError(
                $"[mapEngine] {MapEngine.DisplayName(decision.Requested)} stopped drawing; the next boot is Leaflet");
        }
        catch (Exception ex)
        {
            _logger.LogHandledError("[mapEngine] recording the engine failure failed", ex);
        }
    }
}
