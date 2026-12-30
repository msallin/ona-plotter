using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.JSInterop;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.State;

namespace OnaPlotter.Components.Shared;

/// <summary>
/// Holds the chart still while it is rendered and shown (<see cref="ChartHold"/>).
/// Goes into the markup of whatever the helm reads, picks from or works with over
/// the chart.
/// <para>CSS may hide an overlay that is open, on another layout tier. The hold
/// ends then, and <see cref="OnHidden"/> lets the overlay close. For that it
/// stands inside what CSS hides, as an element of a pixel that nobody sees
/// (<c>js/holdsChart.js</c>). Without the script it holds for as long as it is
/// rendered.</para>
/// </summary>
/// <example>
/// <code>
/// @if (menuOpen)
/// {
///     &lt;div class="menu"&gt;
///         &lt;HoldsChart OnHidden="CloseMenu" /&gt;
///         ...
///     &lt;/div&gt;
/// }
/// </code>
/// </example>
public sealed class HoldsChart : ComponentBase, IAsyncDisposable
{
    /// <summary>Module path below the app base.</summary>
    public const string ModulePath = "./js/holdsChart.js";

    [Inject] private ChartHold Chart { get; set; } = null!;
    [Inject] private IJSRuntime Js { get; set; } = null!;
    [Inject] private ILogger<HoldsChart> Logger { get; set; } = null!;

    /// <summary>CSS hid the overlay. One that CSS may hide closes itself
    /// here, so it is not there again, unasked, with the old layout.</summary>
    [Parameter] public EventCallback OnHidden { get; set; }

    private ElementReference _marker;
    private JsModule _script = null!;
    private DotNetObjectReference<HoldsChart>? _self;
    private bool _holds;
    private bool _disposed;

    protected override void OnInitialized()
    {
        _script = new JsModule(Js, ModulePath);
        Hold(true);
    }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenElement(0, "span");
        builder.AddAttribute(1, "class", "holds-chart");
        builder.AddAttribute(2, "aria-hidden", "true");
        builder.AddElementReferenceCapture(3, marker => _marker = marker);
        builder.CloseElement();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        try
        {
            var module = await _script.GetAsync();
            _self = DotNetObjectReference.Create(this);
            await module.InvokeVoidAsync("watchShown", _marker, _self);
        }
        catch (JSDisconnectedException) { }
        catch (ObjectDisposedException) { }   // closed while the module loaded
        catch (JSException ex)
        {
            // Closed meanwhile: there is nothing to tell of any more.
            if (!_disposed) Logger.LogHandledError("An overlay cannot tell when it is hidden; it holds the chart until it closes", ex);
        }
    }

    /// <summary>CSS hid the overlay or shows it again
    /// (<c>watchShown</c>).</summary>
    [JSInvokable]
    public Task OnShown(bool shown) => InvokeAsync(async () =>
    {
        if (_disposed) return;
        Hold(shown);
        if (!shown) await OnHidden.InvokeAsync();
    });

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        Hold(false);
        _self?.Dispose();
        return _script.DisposeAsync();
    }

    private void Hold(bool holds)
    {
        if (holds == _holds) return;
        _holds = holds;
        if (holds) Chart.Hold();
        else Chart.Release();
    }
}
