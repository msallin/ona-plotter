using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The notes, the regions and the region editor's circle on the GL chart
/// (<see cref="INotesRegionsLayer"/>, behind <see cref="GlResources"/>), and
/// the place-search pin the view sets: <see cref="NoteLayer"/>,
/// <see cref="RegionLayer"/>, <see cref="CirclePreviewLayer"/> and
/// <see cref="SearchPinLayer"/>. Its popups are <see cref="NotePopups"/> and
/// <see cref="RegionPopups"/>, which open one from the resources panel
/// through <see cref="NoteFocused"/> and <see cref="RegionFocused"/>.
/// </summary>
public sealed class NotesRegionsLayer : INotesRegionsLayer, IDisposable
{
    /// <summary>The highest zoom a focus on a region goes to
    /// (<c>focusRegion</c>'s <c>maxZoom: 14</c>).</summary>
    public const double FocusMaxZoom = 14;

    private readonly ViewLayer _view;
    private readonly CirclePreviewLayer _preview;
    private readonly SearchPinLayer _searchPin;

    /// <param name="host">The chart's engine.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    /// <param name="view">The view: a focus moves it, and it holds the
    /// search pin.</param>
    /// <param name="logger">Where a note or region that cannot be drawn is
    /// reported.</param>
    /// <param name="notify">Tells the helm that a hazard is not filled.</param>
    public NotesRegionsLayer(GlEngineHost host, GlyphAtlas glyphs, ViewLayer view, ILogger logger, Action<string>? notify = null)
    {
        _view = view ?? throw new ArgumentNullException(nameof(view));
        Regions = new RegionLayer(host, glyphs, logger, notify);
        _preview = new CirclePreviewLayer(host, glyphs);
        Notes = new NoteLayer(host, glyphs, logger);
        _searchPin = new SearchPinLayer(host, glyphs, view);
    }

    internal NoteLayer Notes { get; }

    internal RegionLayer Regions { get; }

    /// <summary>The editor's circle (tests).</summary>
    internal CirclePreviewLayer Preview => _preview;

    /// <summary>The place-search pin (tests).</summary>
    internal SearchPinLayer SearchPin => _searchPin;

    /// <summary>A note was asked for by its key: its popup opens.</summary>
    internal event Action<long>? NoteFocused;

    /// <summary>A region was asked for by its key, at its focus: its popup
    /// opens there.</summary>
    internal event Action<long, WorldPoint>? RegionFocused;

    public Task AddNoteMarkerAsync(string id, double lat, double lon, string? title, string? description, string? createdAtIso)
    {
        Notes.Add(id, lat, lon, title, description, createdAtIso);
        return Task.CompletedTask;
    }

    public Task RemoveNoteMarkerAsync(string id)
    {
        Notes.Remove(id);
        return Task.CompletedTask;
    }

    public Task ClearNotesAsync()
    {
        Notes.Clear();
        return Task.CompletedTask;
    }

    public Task OpenNotePopupAsync(string id)
    {
        if (Notes.TryGetKey(id, out long key)) NoteFocused?.Invoke(key);
        return Task.CompletedTask;
    }

    public Task AddRegionAsync(string id, IReadOnlyList<double[][]> rings, string? title, string? description, bool isHazard,
        double areaSqM, double? centerLat, double? centerLon, double? radiusMeters, string? createdAtIso)
    {
        Regions.Add(id, rings, title, description, isHazard, areaSqM, centerLat, centerLon, radiusMeters, createdAtIso);
        return Task.CompletedTask;
    }

    public Task RemoveRegionAsync(string id)
    {
        Regions.Remove(id);
        return Task.CompletedTask;
    }

    public Task ClearRegionsAsync()
    {
        Regions.Clear();
        return Task.CompletedTask;
    }

    /// <summary>Fits the first ring of the region that is drawn (the page's
    /// <paramref name="firstRing"/> only tells whether to move: empty for no)
    /// and opens its popup; nothing for a region not on the chart.</summary>
    public Task FocusRegionAsync(string id, double[][] firstRing, FitInsets insets)
    {
        if (!Regions.TryGetFocus(id, out long key, out var min, out var max, out var focus)) return Task.CompletedTask;
        if (firstRing is { Length: > 0 }) _view.Fit(min, max, FocusMaxZoom, insets);
        RegionFocused?.Invoke(key, focus);
        return Task.CompletedTask;
    }

    public Task SetCirclePreviewAsync(double lat, double lon, double radiusMeters)
    {
        _preview.Set(lat, lon, radiusMeters);
        return Task.CompletedTask;
    }

    public Task ClearCirclePreviewAsync()
    {
        _preview.Clear();
        return Task.CompletedTask;
    }

    /// <summary>Takes the layers off the engine. Idempotent.</summary>
    public void Dispose()
    {
        _searchPin.Dispose();
        Notes.Dispose();
        _preview.Dispose();
        Regions.Dispose();
    }
}
