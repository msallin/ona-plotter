using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Engine.Layers.OwnShip;

/// <summary>
/// The range-scale chip's page element (<c>js/gl/glRangeScale.js</c>): the
/// <c>.ona-range-scale</c> DOM chip, laid out and faded by CSS. Each call
/// writes only what differs from the last.
/// </summary>
public interface IRangeScaleChip : IDisposable
{
    /// <summary>The chip's reading: the label ("0.5 nm"), the bar's width in
    /// CSS px and the camera zoom (shown rounded; the title shows it whole).</summary>
    void Update(string label, double widthPx, double zoom);

    /// <summary>Shows the chip and cancels a pending fade.</summary>
    void Show();

    /// <summary>Fades the chip <paramref name="ms"/> from now.</summary>
    void Linger(double ms);

    /// <summary>Hides the chip whatever else asks (an active route card in
    /// its place).</summary>
    void SetHidden(bool hidden);
}

/// <summary>A chip with no page to show on (outside the browser).</summary>
public sealed class NoRangeScaleChip : IRangeScaleChip
{
    public static NoRangeScaleChip Instance { get; } = new();

    private NoRangeScaleChip()
    {
    }

    public void Update(string label, double widthPx, double zoom)
    {
    }

    public void Show()
    {
    }

    public void Linger(double ms)
    {
    }

    public void SetHidden(bool hidden)
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// The range scale on the chart: the chip shows from a zoom's first frame,
/// follows the camera while it shows with the nice-round reading for it
/// (<see cref="RangeScale.ForCamera"/>, the ground distance at the centre's
/// latitude, which a pan changes too), and fades <see cref="LingerMs"/> after
/// the camera comes to rest (<see cref="MapCamera.BoundsChanged"/>). The page
/// hides it while a card holds its place
/// (<see cref="ViewLayer.RangeScaleHidden"/>). The chip is DOM over the
/// canvas, so it stays upright whatever the chart's bearing.
/// <para>A Layers stage: a frame with the chip faded or the camera unmoved
/// sends nothing, and a camera move sends only a reading that shows
/// differently (its label, bar or whole zoom), the exact zoom of the chip's
/// title once at the rest; the labels are one string per ladder step.
/// Allocation free.</para>
/// </summary>
public sealed class RangeScaleLayer : IFrameStage, IDisposable
{
    /// <summary>The chip's stay after a zoom ends (<c>PINCH_PREVIEW_LINGER_MS</c>).</summary>
    public const double LingerMs = 700;

    private readonly GlEngineHost _host;
    private readonly ViewLayer _view;
    private readonly IRangeScaleChip _chip;
    private readonly Action<GeoBounds> _onRest;
    private double _zoom;
    private long _cameraVersion;
    // When a lingering chip is gone.
    private double _fadedMs;
    private bool _shown;
    private bool _lingering;
    private bool _rested;
    private bool _hidden;
    private RangeScale _scale;
    private string? _label;
    private double _widthPx = double.NaN;
    private double _zoomSent = double.NaN;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="view">The view, which holds the page's hide flag.</param>
    /// <param name="chip">The page element.</param>
    public RangeScaleLayer(GlEngineHost host, ViewLayer view, IRangeScaleChip chip)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _view = view ?? throw new ArgumentNullException(nameof(view));
        _chip = chip ?? throw new ArgumentNullException(nameof(chip));
        _zoom = host.Camera.Zoom;
        _cameraVersion = host.Camera.Version;
        _hidden = view.RangeScaleHidden;
        _scale = new RangeScale(view.Units.Distance);
        if (_hidden) chip.SetHidden(true);
        // The reading is there before the first zoom.
        Send(exact: true);
        _onRest = OnRest;
        host.Camera.BoundsChanged += _onRest;
        host.AddStage(FramePhase.Layers, this);
    }

    void IFrameStage.Run(double t)
    {
        if (_view.RangeScaleHidden != _hidden)
        {
            _hidden = _view.RangeScaleHidden;
            _chip.SetHidden(_hidden);
        }
        if (_view.Units.Distance != _scale.Unit)
        {
            _scale = new RangeScale(_view.Units.Distance);
            Send(exact: false);
        }
        if (_lingering && t >= _fadedMs) _shown = _lingering = false;
        var camera = _host.Camera;
        if (camera.Zoom != _zoom)
        {
            _zoom = camera.Zoom;
            if (!_shown || _lingering)
            {
                _chip.Show();
                _shown = true;
                _lingering = false;
            }
        }
        if (_shown && camera.Version != _cameraVersion) Send(exact: false);
        _cameraVersion = camera.Version;
        // A rest seen in this frame ends the zoom; a rest before any zoom
        // (a pan) is nothing to the chip.
        if (_rested)
        {
            _rested = false;
            if (_shown && !_lingering)
            {
                Send(exact: true);
                _chip.Linger(LingerMs);
                _lingering = true;
                _fadedMs = t + LingerMs;
            }
        }
    }

    // The camera came to rest: the frame this asks for fades the chip. A
    // programmatic move rests before its first frame, so the rest is kept
    // for the frame that sees the zoom change.
    private void OnRest(GeoBounds bounds)
    {
        _rested = true;
        if (_shown && !_lingering || _host.Camera.Zoom != _zoom) _host.RequestFrame();
    }

    private void Send(bool exact)
    {
        var pick = _scale.ForCamera(_host.Camera);
        double zoom = _host.Camera.Zoom;
        if (ReferenceEquals(pick.Label, _label) && pick.WidthPx == _widthPx
            && (exact ? zoom == _zoomSent : WholeZoom(zoom) == WholeZoom(_zoomSent))) return;
        _label = pick.Label;
        _widthPx = pick.WidthPx;
        _zoomSent = zoom;
        _chip.Update(pick.Label, pick.WidthPx, zoom);
    }

    // The zoom as the chip shows it (Math.round in glRangeScale.js).
    private static double WholeZoom(double zoom) => Math.Floor(zoom + 0.5);

    /// <summary>Takes the stage off the engine and the chip off the page.
    /// Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Camera.BoundsChanged -= _onRest;
        _host.RemoveStage(FramePhase.Layers, this);
        _chip.Dispose();
    }
}
