namespace OnaPlotter.Utilities;

public static class CancellationTokenSourceExtensions
{
    /// <summary>Cancels and never throws: neither a callback on the token
    /// that threw nor a source that is disposed already may stop the
    /// caller's teardown.</summary>
    public static void CancelQuietly(this CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch { /* see the summary */ }
    }
}
