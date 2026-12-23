using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Marks;

/// <summary>
/// The saved notes on the GL chart, after <c>noteLayer.js</c>: a pin per
/// note standing on its position, in the theme's note colours, with no name
/// on the chart (its title is the hover tooltip's and the popup's).
///
/// <para>The page adds and removes notes one by one; they are gathered here
/// and handed to the marks (<see cref="MarkSet{T}"/>) as one snapshot in the
/// next frame. So the page's redraw (remove, then add) of a note that did
/// not change is no change at all: the pin, its key and a popup open on it
/// stay, and nothing is allocated. <see cref="Add"/> of a note that shows is
/// a no-op, as on Leaflet.</para>
///
/// <para>Not thread safe: the frame loop and the page share the one WASM
/// thread.</para>
/// </summary>
internal sealed class NoteLayer : IFrameStage, IDisposable
{
    /// <summary>Draw order of the pins in <see cref="SceneSlot.Icons"/>:
    /// over the AtoNs and the POIs, under the AIS targets and every other
    /// mark of the helm's.</summary>
    public const int Order = -5;

    /// <summary>The pin's box and how far its centre stands above the
    /// position, CSS px (<c>iconAnchor: [11, 28]</c>): its tip is on it.</summary>
    public const float SizePx = 28;
    public const float LiftPx = SizePx / 2;

    public const string FillToken = "var(--ann-note, #c8892e)";
    public const string StrokeToken = "var(--ann-note-stroke, #7a5418)";

    private readonly GlEngineHost _host;
    private readonly ILogger _logger;
    private readonly ThemeColors _colors;
    private readonly MarkSet<NotePopup> _set;
    private readonly List<Note> _notes = [];
    private readonly Dictionary<string, Note> _byId = new(StringComparer.Ordinal);
    private readonly List<NotePopup> _shown = [];
    // The notes reported as without a position: the page's redraws add them
    // again and again.
    private readonly Dictionary<string, LogGate> _unplaced = new(StringComparer.Ordinal);
    private bool _dirty;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    /// <param name="logger">Where a note without a usable position is
    /// reported.</param>
    public NoteLayer(GlEngineHost host, GlyphAtlas glyphs, ILogger logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _colors = new ThemeColors(host, glyphs, OnColors, FillToken, StrokeToken);
        // Before the marks' own stage, so a note is drawn in the frame that
        // takes it.
        host.AddStage(FramePhase.Layers, this);
        _set = new MarkSet<NotePopup>(host, glyphs, new Reader(this), [Look.Sprite], Order, namePriority: null, visible: true);
    }

    /// <summary>The marks (tests).</summary>
    internal MarkSet<NotePopup> Set => _set;

    private MarkLook Look => new(SpriteShape.NotePin, SizePx, false, "", false, LiftPx, _colors[0], _colors[1]);

    /// <summary>Shows a note; ignored while its id shows already.</summary>
    public void Add(string id, double lat, double lon, string? title, string? description, string? createdAtIso)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (_disposed || _byId.TryGetValue(id, out var note) && note.Listed) return;
        if (!double.IsFinite(lat) || !double.IsFinite(lon))
        {
            if (_unplaced.ShouldLog(id)) _logger.LogWarning("[map] note {Id} has no usable position and is not drawn", id);
            return;
        }
        _unplaced.Recover(id);
        if (note is null)
        {
            note = new Note();
            _notes.Add(note);
            _byId.Add(id, note);
        }
        note.Listed = true;
        if (note.Popup is not { } was || was.Lat != lat || was.Lon != lon
            || !string.Equals(was.Title, title, StringComparison.Ordinal)
            || !string.Equals(was.Description, description, StringComparison.Ordinal)
            || !string.Equals(was.CreatedAtIso, createdAtIso, StringComparison.Ordinal))
            note.Popup = new NotePopup(id, title, description, lat, lon, createdAtIso);
        MarkDirty();
    }

    /// <summary>Takes a note off the chart in the next frame.</summary>
    public void Remove(string id)
    {
        if (_disposed || !_byId.TryGetValue(id, out var note) || !note.Listed) return;
        note.Listed = false;
        MarkDirty();
    }

    /// <summary>Takes every note off the chart in the next frame.</summary>
    public void Clear()
    {
        if (_disposed || _notes.Count == 0) return;
        foreach (var note in _notes) note.Listed = false;
        MarkDirty();
    }

    /// <summary>The key of the note shown as <paramref name="id"/>, one just
    /// added included; false for one not shown.</summary>
    public bool TryGetKey(string id, out long key)
    {
        Flush();
        return _set.TryGetKey(id, out key);
    }

    /// <summary>The note a hit landed on; false for anything else, and for a
    /// note just removed.</summary>
    public bool TryResolveHit(in HitResult hit, out NotePopup note) => _set.TryResolve(hit, out note) && IsListed(note);

    /// <summary>The note shown under a hit's key now, the same object until
    /// it changes, and where; false once it left.</summary>
    public bool TryGetShown(long key, out NotePopup note, out WorldPoint world) =>
        _set.TryGetShown(key, out note, out world) && IsListed(note);

    private bool IsListed(NotePopup note) => _byId.TryGetValue(note.Id, out var held) && held.Listed;

    // The Layers phase.
    void IFrameStage.Run(double t) => Flush();

    private void MarkDirty()
    {
        _dirty = true;
        _host.RequestFrame();
    }

    private void OnColors()
    {
        // The recoloured pin is made now, so the next frame has it to draw.
        _host.Atlas.Sprite(Look.Sprite);
        _dirty = _notes.Count > 0;
    }

    // Hands the notes to the marks and forgets the ones that left.
    private void Flush()
    {
        if (!_dirty || _disposed) return;
        _shown.Clear();
        int kept = 0;
        foreach (var note in _notes)
        {
            if (!note.Listed)
            {
                _byId.Remove(note.Popup.Id);
                continue;
            }
            _shown.Add(note.Popup);
            CollectionsMarshal.AsSpan(_notes)[kept++] = note;
        }
        _notes.RemoveRange(kept, _notes.Count - kept);
        _set.Replace(CollectionsMarshal.AsSpan(_shown));
        _dirty = false;
    }

    /// <summary>Takes the notes off the engine. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.RemoveStage(FramePhase.Layers, this);
        _colors.Dispose();
        _set.Dispose();
    }

    private sealed class Note
    {
        public NotePopup Popup = null!;
        public bool Listed;
    }

    private sealed class Reader(NoteLayer layer) : IMarkReader<NotePopup>
    {
        public bool TryRead(NotePopup item, out string id, out double lat, out double lon, out MarkLook look)
        {
            (id, lat, lon, look) = (item.Id, item.Lat, item.Lon, layer.Look);
            return true;
        }
    }
}
