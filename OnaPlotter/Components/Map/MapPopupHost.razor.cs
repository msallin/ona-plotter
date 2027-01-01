using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using OnaPlotter.Components.Map.Popups;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map;

/// <summary>
/// The chart page's <see cref="IMapPopupHost"/>: one popup and one tooltip at
/// a time, each a box the engine places (<c>data-ona-anchor</c>, its id). The
/// popups' actions go to the page's own callbacks
/// (<see cref="IMapPageCallbacks"/>); a popup closes from its close button
/// (where it has one), from Escape inside it, from <see cref="ClosePopup()"/>
/// (the page's Esc, an action that closes it), or when the engine closes it
/// (a tap elsewhere, its feature gone). Focus is left where it is on open and
/// close.
/// <para>Calls from the engine come outside the renderer's dispatcher and
/// are taken onto it; after the page leaves (<see cref="Dispose"/>) they are
/// ignored.</para>
/// </summary>
public partial class MapPopupHost
{
    /// <summary>The page's callbacks: the popups' actions.</summary>
    [Parameter, EditorRequired] public IMapPageCallbacks Callbacks { get; set; } = null!;

    /// <summary>How the popups and the tooltip write a position.</summary>
    [Parameter, EditorRequired] public CoordinateFormat PositionFormat { get; set; }

    [CascadingParameter] public UnitSystem Units { get; set; } = UnitSystem.NauticalMetric;

    [Inject] private ILogger<MapPopupHost> Logger { get; set; } = null!;
    [Inject] private TimeProvider Time { get; set; } = null!;

    private IMapPopupControl? _control;
    private Shown<MapPopup>? _popup;
    private Shown<MapTooltip>? _tooltip;
    private bool _disposed;
    private bool _dirty;
    private (CoordinateFormat Format, UnitSystem Units) _drawnIn;

    /// <summary>The id of the popup shown, or null: an action that closes its
    /// popup once done takes it first (<see cref="ClosePopup(int?)"/>).</summary>
    public int? PopupId => _popup?.Id;

    /// <summary>What became of the popups' flag images.</summary>
    internal FlagCache Flags { get; } = new();

    // --- IMapPopupHost -----------------------------------------------------------------------

    public void Attach(IMapPopupControl control)
    {
        _ = Dispatch(() => _control = control);
    }

    public void Detach(IMapPopupControl control) => _ = Dispatch(() =>
    {
        if (!ReferenceEquals(_control, control)) return;
        _control = null;
        if (_popup is null && _tooltip is null) return;
        _popup = null;
        _tooltip = null;
        Render();
    });

    public void Show(int id, MapAnchored content)
    {
        _ = Dispatch(() =>
        {
            if (content is MapPopup popup) _popup = new Shown<MapPopup>(id, popup);
            else _tooltip = new Shown<MapTooltip>(id, (MapTooltip)content);
            Render();
        });
    }

    public void Hide(int id) => _ = Dispatch(() =>
    {
        if (_popup?.Id == id) _popup = null;
        else if (_tooltip?.Id == id) _tooltip = null;
        else return;
        Render();
    });

    // --- The popups' side ----------------------------------------------------------------------

    /// <summary>Closes the popup shown, and tells the engine (an action that
    /// closes it, the close button, Escape, the page's Esc).</summary>
    public void ClosePopup()
    {
        if (_popup is not { } shown) return;
        _popup = null;
        Render();
        // Only an attached engine shows a popup.
        _control!.Closed(shown.Id);
    }

    /// <summary>Closes popup <paramref name="id"/>, not one that replaced it
    /// while an action ran.</summary>
    public void ClosePopup(int? id)
    {
        if (id is not null && id == PopupId) ClosePopup();
    }

    /// <summary>Runs a popup action on the page's callbacks; one that throws
    /// is logged and never reaches the error UI.</summary>
    public async Task Call(Func<IMapPageCallbacks, Task> action, string what)
    {
        try { await action(Callbacks); }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Logger.LogHandledError($"[map] the popup's {what} failed", ex); }
    }

    /// <summary>A MOB's GO: the engine puts the position at the chart's
    /// centre at <paramref name="minZoom"/> or closer.</summary>
    public void ShowPosition(double lat, double lon, double minZoom) => _control?.ShowPosition(lat, lon, minZoom);

    private void OnKeyDown(KeyboardEventArgs e)
    {
        // Bare Escape, as the page's shortcuts take it.
        if (e is { Key: "Escape", CtrlKey: false, AltKey: false, MetaKey: false }) ClosePopup();
    }

    public void Dispose() => _disposed = true;

    protected override void OnParametersSet()
    {
        if (_drawnIn == (PositionFormat, Units)) return;
        _drawnIn = (PositionFormat, Units);
        _dirty = true;
    }

    // Only its own changes render the host: the page renders for many reasons
    // that do not concern the popup and passes the same callbacks, which would
    // re-render an open popup each time for nothing.
    protected override bool ShouldRender()
    {
        if (!_dirty) return false;
        _dirty = false;
        return true;
    }

    // Asked for on every change: a popup's own action closes it from the
    // child's event, which renders the child only.
    private void Render()
    {
        _dirty = true;
        StateHasChanged();
    }

    // Runs on the renderer's dispatcher; nothing after the page left. No
    // caller waits for it, so what fails is logged here.
    private async Task Dispatch(Action action)
    {
        try
        {
            await InvokeAsync(() =>
            {
                if (!_disposed) action();
            });
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { Logger.LogHandledError("[map] the popup host failed to show a change", ex); }
    }

    /// <summary>"12.4 nm · ETA 14:20"; without the time when the forecast says
    /// it. Null for a waypoint passed.</summary>
    private string? ProgressText(RouteWaypointTooltip waypoint)
    {
        var (meters, seconds) = Callbacks.ProgressTo(waypoint.RouteId, waypoint.Index);
        if (meters is null) return null;
        string distance = $"{Units.Distance.Text(meters)} {Units.Distance.Symbol}";
        return seconds is null || waypoint.TellsForecast || waypoint.Forecast is { Length: > 0 }
            ? distance
            : $"{distance} · ETA {Format.Eta(seconds, Time.GetLocalNow())}";
    }

    // --- Chrome --------------------------------------------------------------------------------

    /// <summary>A popup's outer box: its <c>data-ona-popup</c> kind, class,
    /// width limit, whether it has a close button, and the name
    /// a screen reader gives the dialog.</summary>
    internal readonly record struct Chrome(string Kind, string ClassName, int MaxWidthPx, bool CloseButton, string Label);

    internal static Chrome ChromeOf(MapPopup popup) => popup switch
    {
        AisPopup p => new("ais", "ais-popup", 420, false, p.Static.Title),
        OwnBoatPopup => new("own-boat", "ais-popup", 260, false, "Own boat"),
        WaypointPopup p => new("waypoint", "resource-popup", 320, false, ShortId.NameOr(p.Name, p.Id)),
        MobPopup => new("mob", "mob-popup", 280, true, "MOB"),
        RoutePopup p => new("route", "route-popup", 320, true, PopupText.RouteTitle(p)),
        NotePopup p => new("note", "resource-popup", 320, true, string.IsNullOrWhiteSpace(p.Title) ? "Note" : p.Title),
        RegionPopup p => new("region", "resource-popup region-popup", 280, true, string.IsNullOrWhiteSpace(p.Title) ? "Region" : p.Title),
        AtonPopup p => new("aton", "", 300, true, p.Aton.Title),
        ChartMarkPopup p => new("chart-mark", "", 300, true, ChartMarkText.TitleOf(p.Marks)),
        CrowsNestPopup p => new("crows-nest", "crows-nest-popup", 320, true, CrowsNestText.Title(p.Mark.Point)),
        // The last kind there is.
        _ => PoiChrome(((MarinePoiPopup)popup).Poi),
    };

    private static Chrome PoiChrome(MarinePoiPayload poi) =>
        new("marine-poi", "", 300, true, string.IsNullOrEmpty(poi.Name) ? poi.Category.ToString() : poi.Name);

    /// <summary>A tooltip's class.</summary>
    internal static string TooltipClassOf(MapTooltip tooltip) => tooltip switch
    {
        WaypointTooltip => "bearing-tooltip",
        RouteVertexTooltip => "bearing-tooltip route-vertex-tooltip",
        RouteWaypointTooltip => "route-wp-tooltip",
        _ => "",
    };

    private sealed record Shown<T>(int Id, T Content);
}
