using OnaPlotter.Models;
using OnaPlotter.Services.Resources;

namespace OnaPlotter.Services;

/// <summary>
/// Tells the helm of the hazard areas the server has but Ona cannot use,
/// whole or in part: they are not on the chart, on either map engine, and
/// the hazard alarm does not cover them. One notice names them all and stays
/// until it is tapped away or no longer true. A tapped one comes back only
/// for a hazard that has lost more than when last read, however often the
/// regions are read again. Of a region that is no hazard only the log says
/// so. Another notice stays while the regions cannot be read at all: a hazard
/// that is not here cannot be named. A tapped one comes back while that goes
/// on (<see cref="ReadsPerReminder"/>).
/// </summary>
public sealed class RegionFlawNotices : IDisposable
{
    public const string NeverRead = "Hazard areas could not be read from the server: "
        + "they are NOT on the chart and give NO alarm. Trying again every minute";

    /// <summary>What was read before a failure is still here.</summary>
    public const string NotRead = "Hazard areas could not be read from the server: "
        + "new or changed ones are not on the chart and give no alarm. Trying again every minute";

    /// <summary>After as many failed reads, mostly one a minute, the notice of
    /// them is there again.</summary>
    public const int ReadsPerReminder = 10;

    private readonly ResourceStore _resources;
    private readonly StandingNotice _notice;
    private readonly StandingNotice _notRead;
    private readonly ILogger<RegionFlawNotices> _logger;
    // The regions with a flaw, as last seen.
    private readonly Dictionary<string, Flaw> _flaws = new(StringComparer.Ordinal);
    // The hazards, and those that were one until their outline was lost: the
    // mark may have been lost with it, not taken off.
    private readonly HashSet<string> _hazards = new(StringComparer.Ordinal);
    private int _failedReads;
    // The hazards in the notice, the latest first.
    private readonly List<string> _named = [];

    private readonly record struct Flaw(bool IsMissing, bool IsHazard, string Name, IReadOnlyList<string> Unread)
    {
        public static Flaw? Of(SignalkRegion? region, bool isHazard) =>
            region is { OuterRings.Count: 0 } or { IsPartial: true }
                ? new(region.OuterRings.Count == 0, isHazard,
                    region.DisplayName, region.UnreadOutlines)
                : null;

        // Whether it leaves out something the earlier one did not. Outlines
        // may be alike (empty ones are), so each counts as often as it is there.
        public bool IsMoreThan(Flaw earlier) =>
            !earlier.IsMissing && (IsMissing || Unread.CountBy(o => o).Any(now =>
                now.Value > earlier.Unread.Count(o => o == now.Key)));
    }

    public RegionFlawNotices(ResourceStore resources, IToastService toasts, ILogger<RegionFlawNotices> logger)
    {
        _resources = resources;
        _notice = new StandingNotice(toasts);
        _notRead = new StandingNotice(toasts);
        _logger = logger;
        // The first load may be in already.
        foreach (var region in resources.Regions) Check(region.Id, region);
        CheckRead("regions");
        resources.OnRegionChanged += HandleChanged;
        resources.OnRegionRemoved += HandleRemoved;
        resources.FailedLoadsUpdated += CheckRead;
    }

    private void CheckRead(string type)
    {
        if (type != "regions") return;
        if (!_resources.FailedLoads.Contains(type))
        {
            _failedReads = 0;
            _notRead.Show("");
            return;
        }
        if (++_failedReads % ReadsPerReminder == 0) _notRead.ForgetTapped();
        _notRead.Show(_resources.HasReadRegions ? NotRead : NeverRead);
    }

    private void HandleChanged(string id) => Check(id, _resources.GetRegion(id));

    private void HandleRemoved(string id) => Check(id, null);

    private void Check(string id, SignalkRegion? region)
    {
        bool isHazard = region is not null
            && (region.IsHazard || region.OuterRings.Count == 0 && _hazards.Contains(id));
        if (isHazard) _hazards.Add(id);
        else _hazards.Remove(id);

        Flaw? was = _flaws.TryGetValue(id, out var held) ? held : null;
        var now = Flaw.Of(region, isHazard);
        if (was is null && now is null) return;
        if (_notice.ForgetTapped()) _named.Clear();

        if (now is { } flaw)
        {
            _flaws[id] = flaw;
            bool isMore = was is not { } earlier || flaw.IsMoreThan(earlier);
            if (isMore)
            {
                _logger.LogWarning("[resources] {What} of region '{Id}' is not valid: not on the chart, no hazard alarm",
                    flaw.IsMissing ? "the outline" : "part of the outline", id);
            }
            bool isNews = flaw.IsHazard && (isMore || !was!.Value.IsHazard);
            if (isNews || !flaw.IsHazard) _named.Remove(id);
            if (isNews) _named.Insert(0, id);
        }
        else
        {
            _flaws.Remove(id);
            _named.Remove(id);
        }
        _notice.Show(Message());
    }

    private string Message()
    {
        if (_named.Count == 0) return "";
        if (_named.Count == 1)
        {
            var only = _flaws[_named[0]];
            return $"{(only.IsMissing ? "The" : "Part of the")} hazard area {only.Name} is not on the chart and gives no alarm: its data is not valid";
        }
        return "Hazard areas not on the chart and without an alarm, as their data is not valid: "
            + StandingNotice.List([.. _named.Select(id => _flaws[id]).Select(f => f.IsMissing ? f.Name : $"{f.Name} (in part)")])
            + (_named.Count > StandingNotice.MaxNames ? ", marked in the regions list" : "");
    }

    public void Dispose()
    {
        _resources.OnRegionChanged -= HandleChanged;
        _resources.OnRegionRemoved -= HandleRemoved;
        _resources.FailedLoadsUpdated -= CheckRead;
    }
}
