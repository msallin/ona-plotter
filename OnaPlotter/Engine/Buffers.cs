namespace OnaPlotter.Engine;

/// <summary>
/// Growth of the reused arrays the layers and the geometry build their data
/// in: to at least double, so a buffer that grows by one item at a time is
/// replaced a handful of times and then never again. The two differ only in
/// what they do with the content, so the call says which.
/// </summary>
internal static class Buffers
{
    private const int MinLength = 16;

    /// <summary>Makes <paramref name="buffer"/> at least
    /// <paramref name="length"/> long; its content is lost when it
    /// grows.</summary>
    public static void EnsureCapacityDiscarding<T>(ref T[] buffer, int length)
    {
        if (buffer.Length < length) buffer = new T[Grown(buffer.Length, length)];
    }

    /// <summary>Makes <paramref name="buffer"/> at least
    /// <paramref name="length"/> long, keeping its content.</summary>
    public static void EnsureCapacityKeeping<T>(ref T[] buffer, int length)
    {
        if (buffer.Length < length) Array.Resize(ref buffer, Grown(buffer.Length, length));
    }

    private static int Grown(int from, int needed) => Math.Max(Math.Max(needed, MinLength), 2 * from);
}
