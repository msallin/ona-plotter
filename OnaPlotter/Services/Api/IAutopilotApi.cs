namespace OnaPlotter.Services.Api;

/// <summary>Autopilot state control via the SignalK Autopilot API.</summary>
public interface IAutopilotApi
{
    Task<ApiResult> SetStateAsync(string state, CancellationToken ct = default);
    Task<ApiResult> AdjustHeadingAsync(double deltaDeg, CancellationToken ct = default);

    /// <summary>Whether the server says that no plugin offers it a pilot; false
    /// also when it could not be asked.</summary>
    Task<bool> HasNoProviderAsync(CancellationToken ct = default);
}
