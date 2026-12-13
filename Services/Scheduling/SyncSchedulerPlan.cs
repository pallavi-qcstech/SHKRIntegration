using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public static class SyncSchedulerPlan
{
    public static IReadOnlyList<string> Validate(ShkrSyncSchedulerOptions options, IEnumerable<string> knownIntegrations)
    {
        var errors = new List<string>();
        var known = new HashSet<string>(knownIntegrations, StringComparer.OrdinalIgnoreCase);
        var cycleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (options.Cycles.Count == 0)
        {
            errors.Add("no cycles are configured (SyncScheduler:Cycles)");
        }

        foreach (var (name, integration) in options.Integrations)
        {
            if (!known.Contains(name))
            {
                errors.Add($"SyncScheduler:Integrations has unknown integration '{name}'");
            }

            foreach (var dependency in integration.SkipWhenFailed.Where(d => !known.Contains(d)))
            {
                errors.Add($"integration '{name}': SkipWhenFailed names unknown integration '{dependency}'");
            }
        }

        foreach (var cycle in options.Cycles)
        {
            if (string.IsNullOrWhiteSpace(cycle.Name) || !cycleNames.Add(cycle.Name))
            {
                errors.Add($"cycle name '{cycle.Name}' is empty or used twice");
            }

            if (cycle.TimeUtc < TimeSpan.Zero || cycle.TimeUtc >= TimeSpan.FromDays(1))
            {
                errors.Add($"cycle '{cycle.Name}': TimeUtc {cycle.TimeUtc} is not a time of day");
            }

            if (cycle.Integrations.Count == 0)
            {
                errors.Add($"cycle '{cycle.Name}': no integrations listed");
            }

            var inCycle = new List<string>();
            foreach (var integration in cycle.Integrations)
            {
                if (!known.Contains(integration))
                {
                    errors.Add($"cycle '{cycle.Name}': unknown integration '{integration}'");
                    continue;
                }

                if (inCycle.Contains(integration, StringComparer.OrdinalIgnoreCase))
                {
                    errors.Add($"cycle '{cycle.Name}': integration '{integration}' appears twice");
                }

                inCycle.Add(integration);
            }

            var order = SyncStepNames.RequiredOrder.ToList();
            foreach (var (name, integration) in options.Integrations)
            {
                order.AddRange(integration.SkipWhenFailed.Select(d => (d, name)));
            }

            foreach (var (before, after) in order.Distinct())
            {
                var b = inCycle.FindIndex(s => s.Equals(before, StringComparison.OrdinalIgnoreCase));
                var a = inCycle.FindIndex(s => s.Equals(after, StringComparison.OrdinalIgnoreCase));
                if (b >= 0 && a >= 0 && a < b)
                {
                    errors.Add($"cycle '{cycle.Name}': '{after}' must run after '{before}'");
                }
            }
        }

        return errors;
    }

    public static IEnumerable<(ShkrSyncCycleOptions Cycle, DateTime OccurrenceUtc)> Occurrences(
        IEnumerable<ShkrSyncCycleOptions> cycles, DateTime nowUtc)
    {
        foreach (var cycle in cycles.Where(c => c.Enabled))
        {
            for (var dayOffset = -1; dayOffset <= 1; dayOffset++)
            {
                yield return (cycle, nowUtc.Date.AddDays(dayOffset) + cycle.TimeUtc);
            }
        }
    }

    public static (ShkrSyncCycleOptions Cycle, DateTime OccurrenceUtc)? LatestPast(
        IEnumerable<ShkrSyncCycleOptions> cycles, DateTime nowUtc)
    {
        var past = Occurrences(cycles, nowUtc).Where(o => o.OccurrenceUtc <= nowUtc).ToList();
        return past.Count == 0 ? null : past.MaxBy(o => o.OccurrenceUtc);
    }

    public static DateTime? NextFuture(IEnumerable<ShkrSyncCycleOptions> cycles, DateTime nowUtc)
    {
        var future = Occurrences(cycles, nowUtc).Where(o => o.OccurrenceUtc > nowUtc).ToList();
        return future.Count == 0 ? null : future.Min(o => o.OccurrenceUtc);
    }

    public static DateTime SapToday(DateTime nowUtc, int utcOffsetHours) => nowUtc.AddHours(utcOffsetHours).Date;

    public static DateTime? WindowStart(DateTime? lastGoodWindowTo, int overlapDays, DateTime? initialFromDate, DateTime today)
    {
        var from = lastGoodWindowTo is { } last
            ? last.Date.AddDays(-Math.Max(0, overlapDays))
            : initialFromDate?.Date;

        return from is { } f && f > today ? today : from;
    }
}
