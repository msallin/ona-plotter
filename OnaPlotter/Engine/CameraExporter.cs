namespace OnaPlotter.Engine;

/// <summary>
/// The per-frame camera export of Engine A: the
/// <see cref="CameraExport.Length"/> doubles the renderer builds its matrix
/// from, sent only when <see cref="MapCamera.Version"/> changed since the
/// last one sent. The host asks once per frame, after
/// <see cref="MapFrame.Tick"/>, and hands what it gets to the bridge; a
/// frame with an unmoved camera sends nothing.
/// </summary>
public sealed class CameraExporter
{
    private readonly MapCamera _camera;
    private readonly double[] _export = new double[CameraExport.Length];
    private long _exportedVersion = -1;

    public CameraExporter(MapCamera camera) => _camera = camera ?? throw new ArgumentNullException(nameof(camera));

    /// <summary>The export to send when the camera changed since the last
    /// one; false (and nothing to send) otherwise. The span aliases a
    /// reused buffer, valid until the next call.</summary>
    public bool TryExport(out ReadOnlySpan<double> export)
    {
        if (_camera.Version == _exportedVersion)
        {
            export = default;
            return false;
        }
        _camera.WriteExport(_export);
        _exportedVersion = _camera.Version;
        export = _export;
        return true;
    }

    /// <summary>The renderer holds no camera any more (a context restore):
    /// the next <see cref="TryExport"/> sends one whatever the version.</summary>
    public void Invalidate() => _exportedVersion = -1;
}
