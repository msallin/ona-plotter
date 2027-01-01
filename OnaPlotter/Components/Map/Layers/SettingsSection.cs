using Microsoft.AspNetCore.Components;
using OnaPlotter.Services;

namespace OnaPlotter.Components.Map.Layers;

/// <summary>
/// A section of the Layers panel that reads and writes its settings itself. The
/// settings' change event renders it when one changes elsewhere; what else it
/// shows it takes as a parameter or hears of itself.
/// </summary>
public abstract class SettingsSection : ComponentBase, IDisposable
{
    [Inject] protected IAppSettings Settings { get; set; } = null!;

    protected override void OnInitialized() => Settings.OnSettingsChanged += Redraw;

    public virtual void Dispose() => Settings.OnSettingsChanged -= Redraw;

    private void Redraw() => _ = InvokeAsync(StateHasChanged);
}
