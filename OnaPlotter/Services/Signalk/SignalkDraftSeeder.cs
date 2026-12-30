using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// One-shot REST fetch of <c>design.draft</c> for the self vessel.
/// Draft is declared statically in vessel.json on almost every
/// install, so the delta stream never replays it after subscribe.
/// No v2 equivalent exists yet - v1 is the only source - so this
/// stays on the v1 REST surface.
///
/// <para>Started on every connect by
/// <see cref="SignalkConnectSeeding"/>, alongside the vessels,
/// course and self-context seeders; each owns one REST round-trip and
/// its parsing rules.</para>
/// </summary>
public sealed class SignalkDraftSeeder
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly NavigationData _data;
    private readonly ILogger<SignalkDraftSeeder> _logger;
    private readonly Action _onDataChanged;

    public SignalkDraftSeeder(
        HttpClient http,
        ISignalKBaseUrl baseUrl,
        NavigationData data,
        ILogger<SignalkDraftSeeder> logger,
        Action onDataChanged)
    {
        _http = http;
        _baseUrl = baseUrl;
        _data = data;
        _logger = logger;
        _onDataChanged = onDataChanged;
    }

    /// <summary>
    /// Fetch <c>/signalk/v1/api/vessels/self/design/draft</c> and
    /// feed the result into <see cref="NavigationData.Apply"/>.
    /// Best-effort: a non-2xx answer (no design data) stays at Debug
    /// level so an empty vessel.json doesn't spam the log; transport and
    /// malformed-body failures follow <see cref="ResourceHttp"/>'s
    /// Warning policy. Draft then falls back to the Settings override.
    /// </summary>
    /// <remarks>
    /// Response shape on signalk-server:
    /// <code>{"meta": {...}, "value": {"maximum": 1.25, "current": 1.0},
    ///         "$source": "...", "timestamp": "..."}</code>
    /// The {current, maximum} numbers live INSIDE the value envelope.
    /// Two fallbacks stay wired so the method still works on older or
    /// alternate server builds that emit sibling leaves or bare numbers.
    /// </remarks>
    public async Task SeedAsync(CancellationToken ct)
    {
        try
        {
            var url = _baseUrl.Combine("/signalk/v1/api/vessels/self/design/draft");
            var result = await ResourceHttp.GetJsonAsync(_http, url, _logger, static root => root.Clone(), ct);
            if (!result.Success)
            {
                _logger.LogDebug("design.draft endpoint {Url} failed: {Status} {Error}", url, result.StatusCode, result.Error);
                return;
            }

            var root = result.Value;
            if (root.ValueKind != JsonValueKind.Object) return;

            // Canonical shape: { value: {current, maximum}, ... }.
            // Older / alternate servers may put current+maximum at root
            // or as sibling leaves; the fallbacks keep both shapes wired.
            JsonElement source = root;
            if (root.TryGetProperty("value", out var valueEnvelope)
                && valueEnvelope.ValueKind == JsonValueKind.Object
                && (valueEnvelope.TryGetProperty("current", out _)
                    || valueEnvelope.TryGetProperty("maximum", out _)))
            {
                source = valueEnvelope;
            }

            // Prefer current over maximum to match Apply's delta-path
            // precedence. Each may be a bare value or a leaf of its own.
            bool seeded = TryApply("current", SkPaths.Design.DraftCurrent)
                || TryApply("maximum", SkPaths.Design.DraftMaximum);

            bool TryApply(string leaf, string path)
            {
                if (!source.TryGetProperty(leaf, out var property)) return false;
                var value = property.UnwrapValue();
                if (value.ValueKind != JsonValueKind.Number) return false;
                _data.Apply(path, value);
                return true;
            }

            if (seeded)
            {
                _onDataChanged.Invoke();
                _logger.LogInformation("Seeded design.draft from v1 REST (DraftFromSignalK = {Draft} m)",
                    _data.DraftFromSignalK);
            }
            else
            {
                _logger.LogDebug("design.draft REST response had no current/maximum leaf to seed");
            }
        }
        catch (OperationCanceledException) { }
    }
}
