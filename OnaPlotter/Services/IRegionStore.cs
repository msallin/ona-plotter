using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// The regions currently known to the client, for the alarm rules that need
/// them per evaluation tick (notably <c>HazardousRegionAlarmRule</c>). Rules
/// don't get regions threaded through <see cref="AlarmEvaluationContext"/>
/// because regions only matter to one rule today, and the rule injecting its
/// own dependency keeps the context shape minimal for every other rule.
/// <para><see cref="OnaPlotter.Services.Resources.ResourceStore"/> is it: the
/// alarm reads the very list the chart is drawn from, whichever page is
/// open.</para>
/// </summary>
public interface IRegionStore
{
    /// <summary>Latest snapshot of the loaded regions: the same reference
    /// until one changes, and a list handed out does not change.</summary>
    IReadOnlyList<SignalkRegion> Regions { get; }
}
