using Microsoft.Extensions.Hosting;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Auth;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>What is known of the server's unit preference.</summary>
public enum ServerUnitsState
{
    /// <summary>Not answered yet.</summary>
    Unknown,
    /// <summary><see cref="IUnitPreferences.Server"/> is what it answered.</summary>
    Offered,
    /// <summary>The server has no unit preferences.</summary>
    NotOffered,
    /// <summary>The last question got no answer. An earlier one still
    /// counts.</summary>
    Failed,
}

/// <summary>The units this device shows and takes.</summary>
public interface IUnitPreferences
{
    /// <summary>The units now. A component takes them as its
    /// <c>[CascadingParameter]</c> instead, which draws it again when they
    /// change.</summary>
    UnitSystem Current { get; }

    /// <summary>The server's preference, whether or not this device follows
    /// it; null while none is known.</summary>
    ServerUnits? Server { get; }

    ServerUnitsState State { get; }

    /// <summary>Any of the above changed.</summary>
    event Action? Changed;

    /// <summary>Asks the server again. Never throws.</summary>
    Task RefreshAsync();
}

/// <summary>
/// Decides the units: the helm's choice on this device
/// (<see cref="Settings.IMapDisplaySettings.Units"/>), or the server's
/// preference, or Ona's own (<see cref="UnitSystem.NauticalMetric"/>) until the
/// server has told and when it has none.
/// <para>The server is asked on every connect (a login reconnects), when the
/// login seen in another tab changes, and every <see cref="RereadInterval"/>. A
/// question without an answer, or answered as if there were no preferences after
/// all, changes nothing: a weak link must not turn feet into metres. It is asked again after <see cref="RetryInterval"/>. Another
/// server's preference ends with the change of server.</para>
/// </summary>
public sealed class UnitPreferences : IUnitPreferences, IHostedService, IDisposable
{
    internal static readonly TimeSpan RereadInterval = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);

    private readonly IUnitPreferencesApi _api;
    private readonly IAppSettings _settings;
    private readonly ISignalkClient _client;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly LoginStatusPoller _login;
    private readonly ILogger<UnitPreferences> _logger;
    private readonly ITimer _timer;
    private bool _reading;
    private bool _readAgain;
    private bool _disposed;

    public UnitPreferences(IUnitPreferencesApi api, IAppSettings settings, ISignalkClient client,
        ISignalKBaseUrl baseUrl, LoginStatusPoller login, TimeProvider time, ILogger<UnitPreferences> logger)
    {
        _api = api;
        _settings = settings;
        _client = client;
        _baseUrl = baseUrl;
        _login = login;
        _logger = logger;
        _timer = time.CreateTimer(_ => RefreshIfConnected(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Current = Resolve();
        _settings.OnSettingsChanged += HandleSettingsChanged;
        _client.OnConnectionChanged += RefreshIfConnected;
        _baseUrl.OnBaseUrlChanged += ForgetServer;
        _login.OnChanged += RefreshIfConnected;
    }

    public UnitSystem Current { get; private set; }

    public ServerUnits? Server { get; private set; }

    public ServerUnitsState State { get; private set; }

    public event Action? Changed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        RefreshIfConnected();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    private void RefreshIfConnected()
    {
        if (_client.IsConnected) _ = RefreshAsync();
    }

    /// <inheritdoc/>
    public async Task RefreshAsync()
    {
        // One question at a time; what happened meanwhile (a login, another
        // server) may have made its answer old.
        _readAgain = true;
        if (_reading || _disposed) return;
        _reading = true;
        try
        {
            while (_readAgain && !_disposed)
            {
                _readAgain = false;
                string server = _baseUrl.BaseUrl;
                var answer = await _api.GetAsync();
                if (server == _baseUrl.BaseUrl) Take(answer);
                else _readAgain = true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[units] the server's unit preference was not read");
            Set(Server, ServerUnitsState.Failed);
        }
        finally
        {
            _reading = false;
            if (!_disposed)
                _timer.Change(State == ServerUnitsState.Failed ? RetryInterval : RereadInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void Take(ApiResult<ServerUnits> answer)
    {
        // A server that had preferences does not lose them: a proxy, or a server
        // that is starting, answered for it.
        if (!answer.Success || answer.Value is null && Server is not null)
        {
            Set(Server, ServerUnitsState.Failed);
            return;
        }
        if (answer.Value is { Unknown.Length: > 0 } offer && offer != Server)
            _logger.LogWarning("[units] the server's preset {Preset} asks for units Ona does not have: {Units}",
                offer.Name, offer.Unknown);
        Set(answer.Value, answer.Value is null ? ServerUnitsState.NotOffered : ServerUnitsState.Offered);
    }

    private void ForgetServer() => Set(null, ServerUnitsState.Unknown);

    private void HandleSettingsChanged() => Set(Server, State);

    private void Set(ServerUnits? server, ServerUnitsState state)
    {
        if (_disposed) return;
        bool told = server != Server || state != State;
        Server = server;
        State = state;
        var units = Resolve();
        if (!told && units == Current) return;
        Current = units;
        Changed?.Invoke();
    }

    private UnitSystem Resolve() => _settings.Units.Units() ?? Server?.Units ?? UnitSystem.NauticalMetric;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settings.OnSettingsChanged -= HandleSettingsChanged;
        _client.OnConnectionChanged -= RefreshIfConnected;
        _baseUrl.OnBaseUrlChanged -= ForgetServer;
        _login.OnChanged -= RefreshIfConnected;
        _timer.Dispose();
    }
}
