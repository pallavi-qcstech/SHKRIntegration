using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public static class SyncSchedulerPlan
{
    public static IReadOnlyList<string> Validate(ShkrSyncSchedulerOptions options, IEnumerable<string> knownSteps)
    {
        var errors = new List<string>();
        var known = new HashSet<string>(knownSteps, StringComparer.OrdinalIgnoreCase);
        var cycleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (options.Cycles.Count == 0)
        {
            errors.Add("no cycles are configured (SyncScheduler:Cycles)");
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

            var stepsInCycle = new List<string>();
            foreach (var jobName in cycle.Jobs)
            {
                if (!options.Jobs.TryGetValue(jobName, out var job))
                {
                    errors.Add($"cycle '{cycle.Name}': job '{jobName}' is not defined in SyncScheduler:Jobs");
                    continue;
                }

                foreach (var dependency in job.SkipWhenFailed.Where(d => !options.Jobs.ContainsKey(d)))
                {
                    errors.Add($"job '{jobName}': SkipWhenFailed names unknown job '{dependency}'");
                }

                foreach (var step in job.Steps)
                {
                    if (!known.Contains(step))
                    {
                        errors.Add($"job '{jobName}': unknown step '{step}'");
                        continue;
                    }

                    if (stepsInCycle.Contains(step, StringComparer.OrdinalIgnoreCase))
                    {
                        errors.Add($"cycle '{cycle.Name}': step '{step}' appears twice");
                    }

                    stepsInCycle.Add(step);
                }
            }

            foreach (var (before, after) in SyncStepNames.RequiredOrder)
            {
                var b = stepsInCycle.FindIndex(s => s.Equals(before, StringComparison.OrdinalIgnoreCase));
                var a = stepsInCycle.FindIndex(s => s.Equals(after, StringComparison.OrdinalIgnoreCase));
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
