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
    public NavigationData Data { get; init; } = new(TestClock.New());
    public bool IsConnected { get; private set; }
    public int LinkAttempt
    {
        get => IsLinkAttemptFaulty ? throw new InvalidOperationException("link attempt") : field;
        private set;
    }

    /// <summary>A fault of our own: <see cref="LinkAttempt"/> throws.</summary>
    public bool IsLinkAttemptFaulty { get; set; }
    public bool IsDataStale { get; set; }
    public const string OwnContext = "vessels.urn:mrn:signalk:uuid:00000000-0000-4000-8000-000000000000";

    /// <summary>This boat's context, null while the server has not said
    /// it.</summary>
    public string? SelfContext { get; set; } = OwnContext;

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

    public VesselIdentity OwnIdentity { get; set; } = new(null, null, null);

    public void RaiseDataChanged() => OnDataChanged?.Invoke();

    /// <summary>The server tells of a resource, "null" for one that is
    /// gone.</summary>
    public void RaiseResourceDelta(string type, string id, string json) =>
        OnResourceDelta?.Invoke(type, id, JsonDocument.Parse(json).RootElement);
}
