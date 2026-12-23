using OnaPlotter.Services.Resources;

namespace OnaPlotter.Services;

/// <summary>
/// Tells the helm of the routes, waypoints and notes that the server changed
/// to data Ona cannot use (<see cref="ResourceStore.Unusable"/>), so that
/// one does not leave the chart, or stay on it as it was, without a word.
/// One notice names them all, the latest first, and stays until it is tapped
/// away or no longer true; a tapped one comes back only for another. Of a
/// region, <see cref="RegionFlawNotices"/> does.
/// </summary>
public sealed class UnusableResourceNotices : IDisposable
{
    private readonly ResourceStore _resources;
    private readonly StandingNotice _notice;
    private HashSet<(string Kind, string Id)> _known = [];
    // Those in the notice, the latest first.
    private readonly List<(string Kind, string Id)> _named = [];

    public UnusableResourceNotices(ResourceStore resources, IToastService toasts)
    {
        _resources = resources;
        _notice = new StandingNotice(toasts);
        resources.OnUnusableChanged += Update;
        // The first load may be in already.
        Update();
    }

    private void Update()
    {
        if (_notice.ForgetTapped()) _named.Clear();
        var now = _resources.Unusable.ToDictionary(r => (r.Kind, r.Id));
        _named.RemoveAll(key => !now.ContainsKey(key));
        _named.InsertRange(0, now.Keys.Where(key => !_known.Contains(key)));
        _known = [.. now.Keys];
        _notice.Show(_named.Count == 0 ? ""
            : "Changed on the server to something Ona cannot show: "
                + StandingNotice.List([.. _named.Select(key => Text(now[key]))]));
    }

    private static string Text(UnusableResource r) =>
        $"{r.Kind} {r.Name} ({(r.IsShown ? "still shown as it was" : "no longer shown")})";

    public void Dispose() => _resources.OnUnusableChanged -= Update;
}
