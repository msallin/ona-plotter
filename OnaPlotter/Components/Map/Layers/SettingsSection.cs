using Microsoft.AspNetCore.Components;
using OnaPlotter.Services;

namespace OnaPlotter.Components.Map.Layers;

/// <summary>
/// A section of the Layers panel that reads and writes its settings itself. It
/// takes no parameters, so only the settings' change event renders it when one
/// changes elsewhere.
/// </summary>
public abstract class SettingsSection : ComponentBase, IDisposable
{
    [Inject] protected IAppSettings Settings { get; set; } = null!;

    protected override void OnInitialized() => Settings.OnSettingsChanged += Redraw;

    public void Dispose() => Settings.OnSettingsChanged -= Redraw;

    private void Redraw() => _ = InvokeAsync(StateHasChanged);
}
