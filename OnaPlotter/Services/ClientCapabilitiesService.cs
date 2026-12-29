using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.JSInterop;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Services;

/// <summary>
/// JS-interop-backed implementation of <see cref="IClientCapabilities"/>.
/// Reads <c>navigator.hardwareConcurrency</c> + <c>navigator.userAgent</c>
/// once per bootstrap and decides on the C# side, so the Map page's
/// rendering choices and the rest of the C# logic share one answer.
/// </summary>
public sealed partial class ClientCapabilitiesService : IClientCapabilities
{
    private readonly IJSRuntime _js;

    public ClientCapabilitiesService(IJSRuntime js) => _js = js;

    public bool IsSlowClient { get; private set; }

    /// <summary>Matches "arm", "armv6"/"armv7"/"armv8", or "raspberry"
    /// case-insensitively.
    /// <para>
    /// Example UAs that match: <c>Raspbian armv7l</c>,
    /// <c>Mozilla/5.0 (Linux; ARM; Tizen ...)</c>.
    /// </para></summary>
    [GeneratedRegex(@"\barm\b|\barmv|raspberry", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SlowUaPattern { get; }

    /// <summary>Pure heuristic: maps a (hardwareConcurrency, userAgent)
    /// pair to the slow-client flag. Exposed as a static helper so the
    /// rule can be unit-tested without standing up a JS runtime.
    /// <para>Returns true on either signal: 4-or-fewer logical cores
    /// (Pi-class hardware) OR an ARM / Raspberry UA. Either alone is
    /// enough; both signals confirm but neither is necessary alone.
    /// </para>
    /// <para>Example: <c>(2, "Mozilla/5.0 ...")</c> -> true (low cores);
    /// <c>(8, "... armv7l ...")</c> -> true (ARM UA); <c>(8, "Chrome
    /// on x86_64")</c> -> false; <c>(0, "")</c> -> false (no signal).
    /// </para></summary>
    public static bool ResolveIsSlowClient(int hardwareConcurrency, string? userAgent)
    {
        bool fewCores = hardwareConcurrency > 0 && hardwareConcurrency <= 4;
        bool armUa = !string.IsNullOrEmpty(userAgent)
                     && SlowUaPattern.IsMatch(userAgent);
        return fewCores || armUa;
    }

    public async Task InitializeAsync()
    {
        // Both signals in one round-trip (js/pageHelpers.js). Any interop error
        // leaves the desktop-class default (IsSlowClient = false).
        try
        {
            var answer = await _js.InvokeAsync<JsonElement>("readNavigator");
            if (answer.ReadObject(OnaJsonContext.Default.NavigatorProbe) is not { } probe) return;
            IsSlowClient = ResolveIsSlowClient(probe.HardwareConcurrency, probe.UserAgent);
        }
        catch (JSException) { /* leave at default */ }
        catch (JSDisconnectedException) { /* page tore down mid-bootstrap */ }
    }
}

/// <summary>What <c>readNavigator</c> in js/pageHelpers.js returns.</summary>
internal sealed record NavigatorProbe(int HardwareConcurrency, string UserAgent);
