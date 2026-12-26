using Microsoft.AspNetCore.Components;
using OnaPlotter.Services.State;

namespace OnaPlotter.Components.Shared;

/// <summary>
/// Holds the chart still while it is rendered (<see cref="ChartHold"/>). Goes
/// into the markup of whatever the helm reads, picks from or works with over the
/// chart, and shows nothing itself.
/// </summary>
/// <example>
/// <code>
/// @if (menuOpen)
/// {
///     &lt;HoldsChart /&gt;
///     &lt;div class="menu"&gt;...&lt;/div&gt;
/// }
/// </code>
/// </example>
public sealed class HoldsChart : ComponentBase, IDisposable
{
    [Inject] private ChartHold Chart { get; set; } = null!;

    protected override void OnInitialized() => Chart.Hold();

    public void Dispose() => Chart.Release();
}
