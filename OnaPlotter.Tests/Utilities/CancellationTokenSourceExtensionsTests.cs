using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Utilities;

public sealed class CancellationTokenSourceExtensionsTests
{
    [Test]
    public async Task CancelQuietly_ACallbackThrows_CancelsAndRunsTheOthers()
    {
        using var cts = new CancellationTokenSource();
        int ran = 0;
        cts.Token.Register(() => ran++);
        cts.Token.Register(() => throw new InvalidOperationException());
        cts.Token.Register(() => ran++);

        cts.CancelQuietly();

        await Assert.That(cts.IsCancellationRequested).IsTrue();
        await Assert.That(ran).IsEqualTo(2);
    }

    [Test]
    public async Task CancelQuietly_DisposedSource_DoesNotThrow()
    {
        var cts = new CancellationTokenSource();
        cts.Dispose();

        await Assert.That(cts.CancelQuietly).ThrowsNothing();
    }
}
