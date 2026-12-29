namespace OnaPlotter.Services.Api;

/// <summary>The resources of one type that the server has and Ona can
/// use.</summary>
public sealed class ResourceList<T>(int capacity = 0) : List<T>(capacity)
{
    /// <summary>The ids of the others: the server has them, so they are not
    /// deleted, but with data that is of no use.</summary>
    public HashSet<string> Unusable { get; } = new(StringComparer.Ordinal);
}
