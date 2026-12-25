using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The notes, the regions and the region editor's circle on the chart
/// (<see cref="INotesRegionsLayer"/>), and
/// the place-search pin the view sets: <see cref="NoteLayer"/>,
/// <see cref="RegionLayer"/>, <see cref="CirclePreviewLayer"/> and
/// <see cref="SearchPinLayer"/>. Its popups are <see cref="NotePopups"/> and
/// <see cref="RegionPopups"/>, which open one from the resources panel
/// through <see cref="NoteFocused"/> and <see cref="RegionFocused"/>.
/// </summary>
public sealed class NotesRegionsLayer : INotesRegionsLayer, IDisposable
{
    /// <summary>The highest zoom a focus on a region goes to.</summary>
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
    public NotesRegionsLayer(GlEngineHost host, GlyphAtlas glyphs, ViewLayer view, ILogger logger, Action<string> notify)
    {
        _view = view ?? throw new ArgumentNullException(nameof(view));
        Regions = new RegionLayer(host, logger, notify);
        _preview = new CirclePreviewLayer(host);
        Notes = new NoteLayer(host, glyphs, logger);
        _searchPin = new SearchPinLayer(host, view);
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

    public void AddNoteMarker(string id, double lat, double lon, string? title, string? description, string? createdAtIso)
    {
        Notes.Add(id, lat, lon, title, description, createdAtIso);
    }

    public void RemoveNoteMarker(string id)
    {
        Notes.Remove(id);
    }

    public void ClearNotes()
    {
        Notes.Clear();
    }

    public void OpenNotePopup(string id)
    {
        if (Notes.TryGetKey(id, out long key)) NoteFocused?.Invoke(key);
    }

    public void AddRegion(string id, IReadOnlyList<double[][]> rings, string? title, string? description, bool isHazard,
        double areaSqM, double? centerLat, double? centerLon, double? radiusMeters, string? createdAtIso)
    {
        Regions.Add(id, rings, title, description, isHazard, areaSqM, centerLat, centerLon, radiusMeters, createdAtIso);
    }

    public void RemoveRegion(string id)
    {
        Regions.Remove(id);
    }

    public void ClearRegions()
    {
        Regions.Clear();
    }

    /// <summary>Does nothing for a region not on the chart.</summary>
    public void FocusRegion(string id, FitInsets insets)
    {
        if (!Regions.TryGetFocus(id, out long key, out var min, out var max, out var focus)) return;
        _view.Fit(min, max, FocusMaxZoom, insets);
        RegionFocused?.Invoke(key, focus);
    }

    public void SetCirclePreview(double lat, double lon, double radiusMeters)
    {
        _preview.Set(lat, lon, radiusMeters);
    }

    public void ClearCirclePreview()
    {
        _preview.Clear();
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
