using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// Hand-driven <see cref="ISignalkClient"/>: tests flip
/// <see cref="IsConnected"/> through <see cref="Connect"/> /
/// <see cref="Disconnect"/> (which raise the connection edge like the
/// receive loop does) and push data / resource events explicitly.
/// </summary>
internal sealed class FakeSignalkClient : ISignalkClient
{
    public NavigationData Data { get; } = new();
    public bool IsConnected { get; private set; }
    public int LinkAttempt { get; private set; }
    public bool IsDataStale { get; set; }
    public string? OwnMmsi { get; set; }
    public string? OwnCallsign { get; set; }
    public const string OwnContext = "vessels.urn:mrn:signalk:uuid:00000000-0000-4000-8000-000000000000";

    /// <summary>This boat's context, null while the server has not said
    /// it.</summary>
    public string? SelfContext { get; set; } = OwnContext;
    public int ReconnectNowCalls { get; private set; }

    public event Action? OnDataChanged;
    public event Action? OnConnectionChanged;

    /// <summary>True while anything listens for connection edges, so a
    /// test can pin that an owner unsubscribed.</summary>
    public bool HasConnectionListeners => OnConnectionChanged is not null;
    public event Action<string, string, JsonElement>? OnResourceDelta;

    public void Connect()
    {
        IsConnected = true;
        OnConnectionChanged?.Invoke();
    }

    public void Disconnect()
    {
        IsConnected = false;
        LinkAttempt++;
        OnConnectionChanged?.Invoke();
    }

    public bool? IsOwnVessel(string? context) =>
        string.IsNullOrEmpty(context) || context == "vessels.self" ? true
        : SelfContext is null ? null : context == SelfContext;

    public void RaiseDataChanged() => OnDataChanged?.Invoke();

    public void RaiseResourceDelta(string type, string id, JsonElement value) =>
        OnResourceDelta?.Invoke(type, id, value);

    public void ReconnectNow() => ReconnectNowCalls++;
}
