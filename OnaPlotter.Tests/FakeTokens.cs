using OnaPlotter.Services.Auth;

namespace OnaPlotter.Tests;

/// <summary>A login that never expires, or none. Only <see cref="Replace"/>
/// changes it.</summary>
internal sealed class FakeTokens(string? token = null) : ITokenStore
{
    public string? Token { get; private set; } = token;
    public DateTime? ExpiresAtUtc => Token is null ? null : DateTime.MaxValue;
    public bool IsValid => Token is not null;
    public event Action? OnTokenChanged;
    public bool HasSubscribers => OnTokenChanged is not null;

    /// <summary>A re-login: a new token, announced.</summary>
    public void Replace(string? next)
    {
        Token = next;
        OnTokenChanged?.Invoke();
    }

    public Task SetAsync(string server, string t, DateTime expiresAtUtc, bool persist, CancellationToken ct = default) => Task.CompletedTask;
    public Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
}
