using Microsoft.AspNetCore.Components;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Resources;

/// <summary>
/// The tab of one kind of resource on the Resources page: the rows that match
/// the filter, and what a row's buttons do alike for every kind. A tab says
/// which <see cref="Kind"/> it is, what a row is called and how it reads.
/// </summary>
public abstract class ResourceTab<T> : ComponentBase where T : class
{
    private const string FormatGpx = "GPX";
    private const string FormatGeoJson = "GeoJSON";
    private static readonly string[] s_formats = [FormatGpx, FormatGeoJson];

    [Inject] protected IToastService Toasts { get; set; } = default!;
    [Inject] protected IConfirmationService Confirmations { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private FileDownload Downloads { get; set; } = default!;
    [Inject] private ISignalkClient Boat { get; set; } = default!;
    [Inject] private TimeProvider Time { get; set; } = default!;
    // Every tab takes it, so that its module is loaded before a Share is tapped.
    [Inject] private ShareService Sharing { get; set; } = default!;

    /// <summary>Every resource of the kind, whatever the filter shows.</summary>
    [Parameter, EditorRequired] public IReadOnlyList<T> All { get; set; } = [];

    [Parameter, EditorRequired] public string Filter { get; set; } = default!;

    /// <summary>What to say when no row is shown.</summary>
    [Parameter, EditorRequired] public string EmptyMessage { get; set; } = default!;

    protected abstract ResourceKind Kind { get; }

    /// <summary>What the filter matches: the name the helm knows, not the id.</summary>
    protected abstract string? NameOf(T row);

    /// <summary>The resource as the store has it; null when it is gone.</summary>
    protected abstract T? Find(string id);

    protected List<T> Matching() =>
        [.. All.Where(row => Filter.Length == 0 || NameOf(row)?.Contains(Filter, StringComparison.OrdinalIgnoreCase) == true)];

    private string Word => Kind.Names().Word;

    protected void OpenOnMap(string id, bool edit) => Nav.NavigateTo(MapDeepLink.Href(Kind, id, edit));

    /// <summary>The chart shows the resource and sets the course to it: it
    /// asks before one that runs is replaced.</summary>
    protected void NavigateTo(string id) => Nav.NavigateTo(MapDeepLink.Href(Kind, id, edit: false),
        new NavigationOptions { HistoryEntryState = MapDeepLink.NavigateState });

    /// <summary>Confirm, delete, toast. The row goes when the store has it
    /// off. The parameters are those of
    /// <see cref="ResourceDeletion.ConfirmDeleteAsync"/>.</summary>
    protected Task DeleteAsync(string id, Func<T, string> labelOf, Func<string, Task<ApiResult>> delete,
        Func<T, string, bool>? refuses = null, Func<T, string, string?>? questionOf = null) =>
        Toasts.ConfirmDeleteAsync(Confirmations, Kind, () => Find(id), labelOf, () => delete(id), refuses, questionOf);

    /// <summary>Asks for a new name and writes it; the row shows it once the
    /// store has it.</summary>
    /// <param name="field">What the kind calls its name.</param>
    protected async Task RenameAsync<TWritten>(string field, string? current,
        Func<string, Task<ResourceWriteResult<TWritten>>> write) where TWritten : class
    {
        // Answered trimmed and never empty; null for Cancel.
        var updated = await Confirmations.PromptAsync($"New {Word} {field}:", "Rename", current ?? "");
        if (updated is null || updated == current) return;
        await Toasts.CommandAsync("Rename", () => write(updated), success: $"Renamed to '{updated}'");
    }

    /// <summary>Saves a resource as a file, in the format the helm picks.</summary>
    /// <param name="name">What the resource and its file are called.</param>
    /// <param name="gpx">Null for a kind that GPX has no shape for: it is
    /// saved as GeoJSON without a question.</param>
    /// <param name="geoJson">Like <paramref name="gpx"/>, null when the
    /// resource cannot be exported.</param>
    protected async Task ExportAsync(string name, Func<string?>? gpx, Func<string?> geoJson)
    {
        var format = gpx is null
            ? FormatGeoJson
            : await Confirmations.ChooseAsync($"Export {Word} '{name}' as:", s_formats);
        if (format is null) return;
        try
        {
            var content = format == FormatGpx ? gpx!() : geoJson();
            if (content is null)
            {
                Toasts.Error("Nothing to export - its position or line is missing or not valid.");
                return;
            }
            if (await Downloads.SaveAsync(name, format.ToLowerInvariant(), content) is not null)
                Toasts.Success($"Exported '{name}' as {format}");
        }
        catch (Exception ex)
        {
            Toasts.LogException(ex, "Export");
        }
    }

    protected ShareStamp Stamp() => ShareStamp.Now(Boat, Time);

    /// <summary>Hands over the text another plotter can paste
    /// (<see cref="SharedPin"/>), as the popup's Share.</summary>
    protected Task ShareAsync(string title, double? latitude, double? longitude, Func<double, double, string> text)
    {
        if (latitude is { } lat && longitude is { } lon && ChartPosition.IsValid(lat, lon))
            return Sharing.ShareTextAsync(title, text(lat, lon));
        Toasts.Error($"Nothing to share - this {Word} has no position.");
        return Task.CompletedTask;
    }
}
