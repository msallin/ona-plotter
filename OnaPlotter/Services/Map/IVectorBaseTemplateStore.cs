namespace OnaPlotter.Services.Map;

/// <summary>Keeps the vector base map's last good tile address between
/// starts, so the map has one before the internet is there.</summary>
public interface IVectorBaseTemplateStore
{
    /// <summary>The address saved last, null for none.</summary>
    string? SavedTemplate { get; }

    Task SaveTemplateAsync(string template);
}
