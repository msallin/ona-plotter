using System.Diagnostics.CodeAnalysis;

namespace OnaPlotter.Services.Api;

/// <summary>What became of a write of a resource.</summary>
public enum WriteOutcome
{
    /// <summary>The server has it.</summary>
    Stored,

    /// <summary>The server does not have it: it said no, or was not
    /// asked.</summary>
    Refused,

    /// <summary>It was sent and no answer came: the server may have
    /// it.</summary>
    Unknown,

    /// <summary>Nothing was sent, for the resource to change is not on the
    /// server.</summary>
    Gone,

    /// <summary>Nothing was sent, for another client made something else of
    /// the resource, which the write would undo.</summary>
    Changed,
}

/// <summary>The result of a write of a resource.</summary>
/// <param name="Outcome">What became of it.</param>
/// <param name="Value">The resource as the server has it now, or may have it
/// (<see cref="WriteOutcome.Unknown"/>), or what another client made of it where
/// the write tells (<see cref="WriteOutcome.Changed"/>); null for the
/// others.</param>
/// <param name="Error">Why it was not stored, for the helm.</param>
/// <param name="StatusCode">HTTP status of a write the server
/// refused.</param>
public sealed record ResourceWriteResult<T>(
    WriteOutcome Outcome, T? Value = null, string? Error = null, int? StatusCode = null)
    where T : class
{
    [MemberNotNullWhen(true, nameof(Value))]
    [MemberNotNullWhen(false, nameof(Error))]
    public bool Success => Outcome == WriteOutcome.Stored;

    public static ResourceWriteResult<T> Stored(T value) => new(WriteOutcome.Stored, value);

    public static ResourceWriteResult<T> Refused(string error) => new(WriteOutcome.Refused, Error: error);

    public static ResourceWriteResult<T> Changed(string error, T? now = null) => new(WriteOutcome.Changed, now, error);

    /// <summary>For a request with <paramref name="sent"/> that failed with
    /// <paramref name="status"/>, null without an answer
    /// (<see cref="ApiResult.IsNoAnswer"/>).</summary>
    public static ResourceWriteResult<T> Failed(T sent, string? error, int? status) =>
        ApiResult.IsNoAnswer(status)
            ? new(WriteOutcome.Unknown, sent, $"no answer from the server ({error}); it may have been saved")
            : new(WriteOutcome.Refused, Error: error ?? "server rejected", StatusCode: status);
}
