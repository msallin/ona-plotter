using System.Globalization;

namespace OnaPlotter.Services.Bench;

/// <summary>
/// A bench run asked for in the page address: <c>?bench=loop|soak|ctxloss</c>
/// plus the optional <c>device</c> (the free-text device name in the
/// result, default <see cref="DefaultDevice"/>) and <c>run</c> (1..99,
/// default 1; the loop takes runs 1..3 for best of three). One URL per run, so the helm iPad and the
/// Pi need nothing but a bookmark:
/// <code>
/// /history?bench=loop&amp;device=helm-ipad&amp;run=2  -> (Loop, "helm-ipad", 2)
/// /map?bench=soak                                    -> (Soak, "unknown", 1)
/// /history?bench=LOOP&amp;run=0                        -> (Loop, "unknown", 1)  (run out of range: 1)
/// /history?bench=fast                                -> null                  (no such mode)
/// /history                                           -> null
/// </code>
/// </summary>
public sealed record BenchRequest(BenchRunMode Mode, string Device, int Run)
{
    public const string ModeParameter = "bench";
    public const string DeviceParameter = "device";
    public const string RunParameter = "run";

    public const string DefaultDevice = "unknown";

    /// <summary>Longest device name kept; a result is a document, not a
    /// place for an essay.</summary>
    public const int MaxDeviceLength = 40;

    /// <summary>The run in <paramref name="uri"/>, or null when it asks
    /// for none (no <c>bench</c> parameter, or a mode that does not
    /// exist).</summary>
    public static BenchRequest? FromUri(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return null;
        var query = System.Web.HttpUtility.ParseQueryString(parsed.Query);
        if (!TryParseMode(query[ModeParameter], out var mode)) return null;
        return new BenchRequest(mode, DeviceName(query[DeviceParameter]), RunOf(query[RunParameter]));
    }

    /// <summary>Case-insensitive; the spellings are the JSON's
    /// (<see cref="BenchRunMode"/>).</summary>
    public static bool TryParseMode(string? text, out BenchRunMode mode)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "loop": mode = BenchRunMode.Loop; return true;
            case "soak": mode = BenchRunMode.Soak; return true;
            case "ctxloss": mode = BenchRunMode.CtxLoss; return true;
            default: mode = default; return false;
        }
    }

    /// <summary>A device name as the result records it: lower case,
    /// letters, digits, '-', '_' and '.' only (runs of anything else
    /// become one '-'), at most <see cref="MaxDeviceLength"/>, so it is
    /// safe in the result's file name; <see cref="DefaultDevice"/> when
    /// nothing is left. "Helm iPad!" -> "helm-ipad".</summary>
    public static string DeviceName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return DefaultDevice;
        Span<char> buffer = stackalloc char[MaxDeviceLength];
        int n = 0;
        bool dash = false;
        foreach (char c in text.Trim().ToLowerInvariant())
        {
            if (n == MaxDeviceLength) break;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                buffer[n++] = c;
                dash = false;
            }
            else if (!dash && n > 0)
            {
                buffer[n++] = '-';
                dash = true;
            }
        }
        while (n > 0 && buffer[n - 1] == '-') n--;
        return n == 0 ? DefaultDevice : new string(buffer[..n]);
    }

    private static int RunOf(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int run) && run is >= 1 and <= 99
            ? run
            : 1;
}
