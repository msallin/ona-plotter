using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>What <see cref="HarborModeFlow"/> does where the chart page can't
/// show it: no chart yet, and a chart that refuses.</summary>
public class HarborModeFlowTests
{
    private readonly FakeSettings _settings = new();
    private readonly FakeToastService _toasts = new();
    private readonly PauseApi _plugin = new();
    private readonly HarborModeFlow _flow;
    private int _applied;

    public HarborModeFlowTests()
    {
        var client = new FakeSignalkClient();
        client.Connect();
        var pause = new CollisionAlertsPauseService(
            new FakeCollisionAlertSource { Presence = CollisionAlertsPresence.Active },
            _plugin, client, _settings, _toasts, NullLogger<CollisionAlertsPauseService>.Instance);
        _flow = new HarborModeFlow(_settings, pause, _toasts, NullLogger<HarborModeFlow>.Instance);
    }

    private Task SetAsync(bool on, IMapAisJs? chart) => _flow.SetAsync(on, chart, () => _applied++);

    [Test]
    public async Task Without_A_Chart_The_Setting_And_The_Plugin_Follow()
    {
        await SetAsync(true, chart: null);

        await Assert.That(_settings.HarborMode).IsTrue();
        await Assert.That(_plugin.Paused).IsEquivalentTo([true]);
        await Assert.That(_applied).IsEqualTo(1);
    }

    [Test]
    public async Task A_Refused_Switch_Is_Not_Reported_As_Applied()
    {
        var chart = new Chart(refuses: 1);

        await SetAsync(true, chart);

        await Assert.That(_settings.HarborMode).IsFalse();
        await Assert.That(chart.Told).IsEquivalentTo([true, false], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(_applied).IsEqualTo(0);
        await Assert.That(_plugin.Paused).IsEmpty();
    }

    [Test]
    public async Task A_Chart_That_Refuses_To_Leave_Harbor_Mode_Does_Not_Keep_The_Alarms_Muted()
    {
        await SetAsync(true, chart: null);

        await SetAsync(false, new Chart(refuses: 2));

        await Assert.That(_settings.HarborMode).IsFalse();
        await Assert.That(_plugin.Paused).IsEquivalentTo([true, false],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(_toasts.Shown.Select(t => t.Message)).IsEquivalentTo([HarborModeFlow.ChartRefusedMessage]);
    }

    [Test]
    public async Task A_Late_Refusal_Of_An_Older_Switch_Does_Not_Leave_The_Alarms_Muted()
    {
        var chart = new Chart();
        await SetAsync(true, chart);
        var answer = chart.HoldNext();
        var off = SetAsync(false, chart);
        await SetAsync(true, chart);

        answer.SetException(new JSException("chart broken"));
        await off;

        await Assert.That(_settings.HarborMode).IsFalse();
        await Assert.That(_plugin.Paused.Last()).IsFalse();
        await Assert.That(chart.Told.Last()).IsFalse();
    }

    private sealed class PauseApi : ICollisionAlertsApi
    {
        public List<bool> Paused { get; } = [];

        public Task<ApiResult> SetPausedAsync(bool paused, CancellationToken ct = default)
        {
            Paused.Add(paused);
            return Task.FromResult(ApiResult.Ok);
        }
    }

    /// <summary>A chart that refuses its first <paramref name="refuses"/>
    /// Harbor switches.</summary>
    private sealed class Chart(int refuses = 0) : IMapAisJs
    {
        private TaskCompletionSource? _held;

        public List<bool> Told { get; } = [];

        /// <summary>The next switch waits for the returned answer.</summary>
        public TaskCompletionSource HoldNext() => _held = new();

        public Task SetHarborModeAsync(bool enabled)
        {
            Told.Add(enabled);
            if (refuses-- > 0) return Task.FromException(new JSException("chart broken"));
            var held = _held;
            _held = null;
            return held?.Task ?? Task.CompletedTask;
        }

        public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update) => Task.FromResult(true);
        public Task SetAtonsAsync(AtonPayload[] atons) => Task.CompletedTask;
        public Task SetAtonsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetAisLabelsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetOwnMmsiAsync(string mmsi) => Task.CompletedTask;
        public Task SetOwnCallsignAsync(string callsign) => Task.CompletedTask;
        public Task<bool> FocusVesselAsync(string context) => Task.FromResult(false);
    }
}
