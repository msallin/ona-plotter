using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

internal static class AlarmRuleTestExtensions
{
    /// <summary>The alarm of a rule that can raise several, where a test
    /// expects one at most.</summary>
    public static AlarmInfo? Only(this IAlarmRule rule, AlarmEvaluationContext ctx) =>
        rule.CheckMany(ctx).SingleOrDefault();
}
