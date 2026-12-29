using System.Text;
using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services;

/// <summary>
/// Saves a text as a file on the helm's device
/// (<c>triggerFileDownload</c> of <c>fileTransfer.js</c>).
/// </summary>
public sealed class FileDownload(IJSRuntime js)
{
    private readonly JsModule _module = new(js, "./js/platform/fileTransfer.js");

    /// <summary>Downloads <paramref name="content"/> and returns the file's
    /// name; null when the page is going and nothing was saved. A JS failure
    /// reaches the caller.</summary>
    /// <param name="name">What the file is of, as the helm knows it.</param>
    /// <param name="extension">Without the dot.</param>
    public async Task<string?> SaveAsync(string name, string extension, string content)
    {
        string fileName = FileName(name, extension);
        try
        {
            var module = await _module.GetAsync();
            await module.InvokeVoidAsync("triggerFileDownload", fileName, content);
            return fileName;
        }
        catch (JSDisconnectedException) { return null; }
    }

    // Only letters, digits, '-', '_' and spaces are safe in a save dialog
    // everywhere: "Trip 2026-05-01 14:30" + "gpx" -> "Trip 2026-05-01 14_30.gpx".
    internal static string FileName(string name, string extension)
    {
        var safe = new StringBuilder(name.Length);
        foreach (var ch in name)
            safe.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or ' ' ? ch : '_');
        string stem = safe.ToString().Trim();
        return $"{(stem.Length == 0 ? "resource" : stem)}.{extension}";
    }
}
