using OnaPlotter.Services.Bench;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Js;

/// <summary>
/// <see cref="IBenchApi"/> for a Leaflet map: the four calls go to the
/// <c>benchSet*</c> exports both Leaflet modules carry
/// (<c>historyMapLayer.js</c> for the History map, <c>leafletInterop.js</c>
/// for the chart page), which draw the scene through <c>leafletBench.js</c>.
/// On the History map <c>benchSetBearing</c> is a no-op (north-up only);
/// on the chart page it turns the chart (the Leaflet rotation baseline).
/// The track is coloured with the day palette of
/// <see cref="SpeedColor.PaletteFor"/>, as the own track is in day mode.
/// </summary>
public sealed class LeafletBenchJs : IBenchApi
{
    private readonly SafeJsModule _js;

    /// <param name="js">The owning wrapper's module handle; its disposal
    /// gates these calls too.</param>
    public LeafletBenchJs(SafeJsModule js)
    {
        _js = js ?? throw new ArgumentNullException(nameof(js));
    }

    public Task SetBearingAsync(double deg) => _js.InvokeVoidAsync("benchSetBearing", deg);

    public Task SetIconsAsync(double[] packedLatLonHeadingLabelIdx)
        => _js.InvokeVoidAsync("benchSetIcons", packedLatLonHeadingLabelIdx);

    public Task SetLabelsAsync(string[] labels) => _js.InvokeVoidAsync("benchSetLabels", (object)labels);

    public Task SetTrackAsync(double[] lonLat, byte[] bucket)
        => _js.InvokeVoidAsync("benchSetTrack", lonLat, bucket, SpeedColor.PaletteFor(nightMode: false));
}
