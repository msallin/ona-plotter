using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Startup;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The helm's buddy list, kept by sbender9/signalk-buddylist-plugin: adds and
/// removes boats, and keeps <see cref="AisStore"/>'s tags in step with it.
/// <para>Safety: a buddy is exempt from the CPA alarm, so one that was removed
/// must not stay tagged, and only the list tags a boat, never the boat's own
/// word (<see cref="AisStore.BuddyHints"/>). The alarm runs on every page, so
/// the list is read whichever is open: on a new link, and on a hint. A read
/// that fails is made again while it may leave a boat tagged in error.</para>
/// </summary>
public sealed class BuddyFlow : IDisposable
{
    private const string ContextPrefix = "vessels.";
    /// <summary>How often it looks for a hint: a new link replays the flags of
    /// all buddies at once, which one read answers.</summary>
    internal static readonly TimeSpan HintInterval = TimeSpan.FromSeconds(3);
    /// <summary>A vessel that forges its buddy flag, or a list that cannot be
    /// read, costs one read in this time.</summary>
    internal static readonly TimeSpan HintReadInterval = TimeSpan.FromSeconds(30);

    private readonly IBuddyListApi _api;
    private readonly AisStore _ais;
    private readonly ISignalkClient _client;
    private readonly IToastService _toasts;
    private readonly TimeProvider _time;
    private readonly ILogger<BuddyFlow> _logger;
    private readonly ITimer _hintTimer;

    // The AisStore.BuddyHints that List has answered.
    private int _hintsAnswered;
    // The links there were, and those of them that List has answered.
    private int _links;
    private int _linksAnswered;
    private long? _hintReadAt;

    public BuddyFlow(IBuddyListApi api, AisStore ais, ISignalkClient client, IToastService toasts, TimeProvider time,
        ILogger<BuddyFlow> logger)
    {
        _api = api;
        _ais = ais;
        _client = client;
        _toasts = toasts;
        _time = time;
        _logger = logger;
        client.OnConnectionChanged += HandleConnectionChanged;
        _hintTimer = time.CreateTimer(_ => ReadOnHint(), null, HintInterval, HintInterval);
        // The link may be up already.
        HandleConnectionChanged();
    }

    /// <summary>The list as last read, with the helm's changes since.</summary>
    public IReadOnlyList<SignalkBuddy> List { get; private set; } = [];

    /// <summary><see cref="List"/> and the tags of the vessels are as read or
    /// changed just now.</summary>
    public event Action? Changed;

    // The list may have changed while no delta could tell.
    private void HandleConnectionChanged()
    {
        if (!_client.IsConnected) return;
        _links++;
        KickRead();
    }

    private void KickRead() => BackgroundKick.Run(ReadAsync, _logger, "buddy list");

    /// <summary>Reads the list when a delta tells that it may have changed on
    /// another plotter, or when the read on a new link failed; again until a
    /// read succeeds.</summary>
    private void ReadOnHint()
    {
        // Only a boat on the list can be tagged in error. Without one, a server
        // that lacks the plugin would be asked for ever.
        bool isLinkOpen = _links != _linksAnswered && List.Count > 0;
        if (_ais.BuddyHints == _hintsAnswered && !isLinkOpen) return;
        if (_hintReadAt is { } last && _time.GetElapsedTime(last) < HintReadInterval) return;
        _hintReadAt = _time.GetTimestamp();
        KickRead();
    }

    /// <summary>Adds a vessel to the list, or removes it, and tells the
    /// helm.</summary>
    /// <param name="context">The vessel's Signal K context, which begins with
    /// "vessels." (<see cref="AisSart.TrackedContext"/>).</param>
    /// <param name="mmsi">Its MMSI, if known.</param>
    /// <param name="name">Its name, if known.</param>
    /// <param name="isBuddy">Whether it is on the list, as the helm saw
    /// it.</param>
    public async Task ToggleAsync(string context, string? mmsi, string? name, bool isBuddy)
    {
        // The plugin takes the URN, "urn:mrn:imo:mmsi:NNN".
        string urn = context[ContextPrefix.Length..];
        string label = !string.IsNullOrWhiteSpace(name) ? name : mmsi is not null ? $"MMSI {mmsi}" : urn;

        var r = isBuddy ? await _api.RemoveAsync(urn) : await _api.AddAsync(urn, label);
        if (r.Success)
        {
            // Not only once the list is read again: that can fail.
            _ais.SetBuddy(context, !isBuddy);
            var others = List.Where(b => b.Urn != urn);
            List = isBuddy ? [.. others] : [.. others, new SignalkBuddy(urn, label)];
            Changed?.Invoke();
        }
        else
        {
            // The plugin refuses what another plotter did already, so its
            // list tells whether the helm got what was asked for.
            var list = await ReadAsync();
            if (list is null || list.Any(b => b.Urn == urn) == isBuddy)
            {
                bool noPlugin = list is null && r.StatusCode == (int)HttpStatusCode.NotFound;
                string reason = noPlugin ? "buddy-list plugin not installed"
                    : r.Error ?? "buddy-list plugin missing or you're not signed in.";
                _toasts.Error($"Buddy update failed: {reason}");
                return;
            }
        }
        _toasts.Success(isBuddy ? $"Removed {label} from buddies" : $"Added {label} to buddies");
        if (r.Success) await ReadAsync();
    }

    /// <summary>Reads the list and tags the vessels by it.</summary>
    /// <returns>The list; null when it could not be read, which leaves the
    /// buddies as they are.</returns>
    private async Task<IReadOnlyList<SignalkBuddy>?> ReadAsync()
    {
        int hints = _ais.BuddyHints;
        int links = _links;
        int read = _ais.BeginBuddyRead();
        var list = await _api.GetAllAsync();
        // The answer to a later read, or a change of the helm, may be in already.
        if (list is null || !_ais.UpdateBuddies(list.Select(b => ContextPrefix + b.Urn), read)) return list;
        _hintsAnswered = hints;
        _linksAnswered = links;
        List = list;
        Changed?.Invoke();
        return list;
    }

    public void Dispose()
    {
        _client.OnConnectionChanged -= HandleConnectionChanged;
        _hintTimer.Dispose();
    }
}
