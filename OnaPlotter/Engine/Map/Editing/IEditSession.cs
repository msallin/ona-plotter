namespace OnaPlotter.Engine.Map.Editing;

/// <summary>
/// What drawing, tapping and dragging need of an edit session, whatever its
/// vertices mean: whether it is on, its version, the tap that puts a point
/// down, and the drag of one vertex with
/// where that started. <see cref="RouteEditSession"/>,
/// <see cref="PolygonEditSession"/> and <see cref="MeasureSession"/>, whose
/// members say what each does.
/// </summary>
internal interface IEditSession
{
    bool IsActive { get; }
    long Version { get; }
    bool IsDragging { get; }
    int DragIndex { get; }
    double DragOriginLat { get; }
    double DragOriginLon { get; }
    double DragDeltaMeters { get; }
    bool Tap(double lat, double lon, bool onLine);
    bool BeginDrag(int index);
    bool DragTo(double lat, double lon);
    bool EndDrag();
    bool CancelDrag();
}
