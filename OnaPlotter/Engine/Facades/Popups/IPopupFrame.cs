using OnaPlotter.Engine.Map;

namespace OnaPlotter.Engine.Facades;

/// <summary>What the popup frame hears from the page: the size of each
/// anchored box the host rendered, and the HUD bands over the chart.</summary>
public interface IPopupSizeSink
{
    /// <summary>Box <paramref name="id"/> (its <c>data-ona-anchor</c>) is
    /// <paramref name="width"/> by <paramref name="height"/> CSS px now,
    /// without a popup's tip.</summary>
    void OnBoxSize(int id, double width, double height);

    /// <summary>The HUD's elements cover these bands of the chart now, all of
    /// them in the order of <see cref="HudBands"/>.</summary>
    void OnHudBands(ReadOnlySpan<double> bands);
}

/// <summary>
/// The anchored boxes on the page (<c>js/gl/glPopup.js</c>): the popup and
/// tooltip <c>MapPopupHost.razor</c> renders, which the popup layer moves
/// with a CSS transform on the frames their anchor moves, so following the
/// camera re-renders nothing. The page reports each box's size and the HUD
/// bands when they change (<see cref="IPopupSizeSink"/>).
/// </summary>
public interface IPopupFrame : IDisposable
{
    /// <summary>Starts the reports to <paramref name="sink"/>.</summary>
    void Attach(IPopupSizeSink sink);

    /// <summary>Moves box <paramref name="id"/> to <paramref name="box"/>
    /// and shows it; an id the page does not show is ignored.</summary>
    void Place(int id, in PopupBox box);
}

/// <summary>A frame with no page (outside the browser): boxes are never
/// measured, so none is placed.</summary>
public sealed class NoPopupFrame : IPopupFrame
{
    public static NoPopupFrame Instance { get; } = new();

    private NoPopupFrame()
    {
    }

    public void Attach(IPopupSizeSink sink)
    {
    }

    public void Place(int id, in PopupBox box)
    {
    }

    public void Dispose()
    {
    }
}
