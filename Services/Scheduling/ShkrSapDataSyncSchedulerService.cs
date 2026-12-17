using Microsoft.Extensions.Options;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public sealed class ShkrSapDataSyncSchedulerService(
    IOptions<ShkrSapDataSyncSchedulerOptions> schedulerOptions,
    IEnumerable<ISapDataSyncStep> steps,
    ISapDataSyncRunStore runStore,
    TimeProvider timeProvider,
    ILogger<ShkrSapDataSyncSchedulerService> logger) : BackgroundService
{
    public const string ScheduledStart = "Scheduled";
    public const string MissedRunStart = "MissedRun";

    private readonly ShkrSapDataSyncSchedulerOptions _options = schedulerOptions.Value;
    private readonly Dictionary<string, ISapDataSyncStep> _steps = steps.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Cycle, DateTime Occurrence)> _handled = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogWarning("SapDataSyncScheduler is OFF (SapDataSyncScheduler:Enabled = false) - ProcessId: {ProcessId}", Environment.ProcessId);
            return;
        }

        var configErrors = SapDataSyncSchedulerPlan.Validate(_options, _steps.Keys);
        if (configErrors.Count > 0)
        {
            logger.LogError("SapDataSyncScheduler NOT started, settings are invalid: {Errors}", string.Join(" | ", configErrors));
            return;
        }

        logger.LogInformation(
            "SapDataSyncScheduler started - cycles: {Cycles} - ProcessId: {ProcessId}",
            string.Join("; ", _options.Cycles.Select(c =>
                $"{c.Name} {c.TimeUtc:hh\\:mm} UTC ({(c.TimeUtc + TimeSpan.FromHours(_options.SapDateUtcOffsetHours)).ToString("hh\\:mm")} UTC+{_options.SapDateUtcOffsetHours}) " +
                $"[{string.Join(" -> ", c.Integrations)}]{(c.Enabled ? string.Empty : " OFF")}")),
            Environment.ProcessId);

        try
        {
            await Task.Delay(_options.CatchUpStartupDelay, timeProvider, stoppingToken);

            if (!await runStore.TableExistsAsync(stoppingToken))
            {
                logger.LogError("SapDataSyncScheduler NOT started: table {Table} does not exist.", ShkrSapDataSyncRunStore.TableName);
                return;
            }

            var startNow = UtcNow();
            foreach (var occurrence in SapDataSyncSchedulerPlan.Occurrences(_options.Cycles, startNow).Where(o => o.OccurrenceUtc <= startNow))
            {
                _handled.Add((occurrence.Cycle.Name, occurrence.OccurrenceUtc));
            }

            await RecoverInterruptedAsync(stoppingToken);

            if (_options.CatchUpOnStartup && SapDataSyncSchedulerPlan.LatestPast(_options.Cycles, startNow) is { } latest
                && !await runStore.HasCycleRunSinceAsync(latest.Cycle.Name, latest.OccurrenceUtc, stoppingToken))
            {
                logger.LogWarning(
                    "SapDataSyncScheduler: cycle {Cycle} of {Occurrence:yyyy-MM-dd HH:mm} UTC did not run (app was down) - running the missed cycle now.",
                    latest.Cycle.Name, latest.OccurrenceUtc);
                await RunCycleAsync(latest.Cycle, MissedRunStart, stoppingToken);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                var now = UtcNow();
                var due = SapDataSyncSchedulerPlan.Occurrences(_options.Cycles, now)
                    .Where(o => o.OccurrenceUtc <= now && !_handled.Contains((o.Cycle.Name, o.OccurrenceUtc)))
                    .OrderBy(o => o.OccurrenceUtc)
                    .FirstOrDefault();

                if (due.Cycle is not null)
                {
                    _handled.Add((due.Cycle.Name, due.OccurrenceUtc));
                    var late = now - due.OccurrenceUtc;
                    if (late > _options.MaxStartDelay)
                    {
                        logger.LogWarning(
                            "SapDataSyncScheduler: cycle {Cycle} of {Occurrence:yyyy-MM-dd HH:mm} UTC SKIPPED - it would start {Minutes:0} min late (limit {Limit}), the previous cycle ran too long.",
                            due.Cycle.Name, due.OccurrenceUtc, late.TotalMinutes, _options.MaxStartDelay);
                    }
                    else
                    {
                        await RunCycleAsync(due.Cycle, ScheduledStart, stoppingToken);
                    }

                    _handled.RemoveWhere(h => h.Occurrence < now.AddDays(-3));
                    continue;
                }

                var next = SapDataSyncSchedulerPlan.NextFuture(_options.Cycles, now);
                var wait = next is { } n ? n - now : TimeSpan.FromHours(1);
                await Task.Delay(wait > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : wait, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("SapDataSyncScheduler stopping.");
        }
    }

    public async Task<IReadOnlyList<(string Integration, SapDataSyncStepOutcome Outcome)>> RunCycleAsync(
        ShkrSapDataSyncCycleOptions cycle, string startReason, CancellationToken cancellationToken)
    {
        var outcomes = new List<(string Integration, SapDataSyncStepOutcome Outcome)>();
        var cycleRun = new CycleRun(cycle.Name, startReason);
        IDisposable? numberScope = null;

        try
        {
            cycleRun.ExpectedNumber = await runStore.PeekNextCycleRunIdAsync(cancellationToken);
            numberScope = BeginCycleScope(cycle.Name, cycleRun.ExpectedNumber);

            await RecoverInterruptedAsync(cancellationToken);

            var today = SapDataSyncSchedulerPlan.SapToday(UtcNow(), _options.SapDateUtcOffsetHours);
            logger.LogInformation("Cycle {Cycle} ({StartReason}) starting - SAP date {Today:yyyy-MM-dd}.", cycle.Name, startReason, today);

            var notClean = new List<string>();
            foreach (var integration in cycle.Integrations)
            {
                var step = _steps[integration];
                var integrationOptions = _options.Integrations.GetValueOrDefault(integration) ?? new ShkrSapDataSyncIntegrationOptions();

                SapDataSyncStepOutcome outcome;
                if (!integrationOptions.Enabled)
                {
                    logger.LogInformation("Integration {Integration} is OFF (SapDataSyncScheduler:Integrations:{Integration}:Enabled = false).", integration, integration);
                    await RecordSkippedAsync(cycleRun, integration,
                        $"skipped: switched off (SapDataSyncScheduler:Integrations:{integration}:Enabled = false)", cancellationToken);
                    outcomes.Add((integration, SapDataSyncStepOutcome.Skipped));
                    numberScope = RenumberScopeIfNeeded(cycle.Name, cycleRun, numberScope);
                    continue;
                }

                var blocking = integrationOptions.SkipWhenFailed.Intersect(notClean, StringComparer.OrdinalIgnoreCase).ToList();
                if (blocking.Count > 0)
                {
                    var reason = $"skipped: {string.Join(", ", blocking)} did not finish cleanly in this cycle";
                    logger.LogWarning("{Integration}: SKIPPED - {Blocking} did not finish cleanly in this cycle.", integration, string.Join(", ", blocking));
                    await RecordSkippedAsync(cycleRun, integration, reason, cancellationToken);
                    outcome = SapDataSyncStepOutcome.Skipped;
                }
                else
                {
                    if (notClean.Count > 0)
                    {
                        logger.LogWarning(
                            "{Integration} runs although {Others} did not finish cleanly in this cycle; records that need their data may go to E and are fetched again next cycle.",
                            integration, string.Join(", ", notClean));
                    }

                    outcome = await RunStepAsync(cycleRun, step, integrationOptions, today, cancellationToken);
                }

                numberScope = RenumberScopeIfNeeded(cycle.Name, cycleRun, numberScope);
                outcomes.Add((integration, outcome));
                if (!outcome.MovesWindow())
                {
                    notClean.Add(integration);
                }
            }

            logger.LogInformation(
                "Cycle {Cycle} (run {CycleRunId}) finished: {Outcomes}.",
                cycle.Name, cycleRun.Number, outcomes.Count == 0 ? "nothing ran" : string.Join(", ", outcomes.Select(o => $"{o.Integration} {o.Outcome.ToRunStatus()}")));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Cycle {Cycle} stopped by an unexpected error.", cycle.Name);
        }
        finally
        {
            numberScope?.Dispose();
        }

        return outcomes;
    }

    private async Task<SapDataSyncStepOutcome> RunStepAsync(
        CycleRun cycleRun, ISapDataSyncStep step, ShkrSapDataSyncIntegrationOptions integrationOptions,
        DateTime today, CancellationToken cancellationToken)
    {
        var lastGood = await runStore.GetLastGoodSyncToDateAsync(step.Name, cancellationToken);
        var from = SapDataSyncSchedulerPlan.WindowStart(lastGood, integrationOptions.OverlapDays, integrationOptions.InitialFromDate, today);
        if (from is not { } windowFrom)
        {
            logger.LogWarning(
                "{Integration}: SKIPPED - no earlier good run and no SapDataSyncScheduler:Integrations:{Integration}:InitialFromDate; set the first date.",
                step.Name, step.Name);
            await RecordSkippedAsync(cycleRun, step.Name,
                $"skipped: no earlier good run and no SapDataSyncScheduler:Integrations:{step.Name}:InitialFromDate", cancellationToken);
            return SapDataSyncStepOutcome.Skipped;
        }

        var started = await runStore.StartStepAsync(cycleRun.ToStart(step.Name, windowFrom), cancellationToken);
        cycleRun.Number = started.CycleRunId;

        try
        {
            var run = await step.RunAsync(new SapDataSyncStepContext(today, windowFrom, _options.VendorMaxDaysPerCall), cancellationToken);
            var (outcome, message) = SapDataSyncStepClassifier.Classify(step, run);

            await runStore.FinishStepAsync(started.RecordId, outcome, run.WindowFrom ?? windowFrom, run.WindowTo, run.Result, message, cancellationToken);
            LogOutcome(step, outcome, run.WindowFrom ?? windowFrom, run.WindowTo, message);

            var duplicateKeys = SapDataSyncStepClassifier.WbsDuplicateKeyErrors(step, run);
            if (duplicateKeys.Count > 0)
            {
                logger.LogError(
                    "{Integration}: {Procedure} wrote {Count} duplicate key error(s) to xx_int_ErrorLog (first: {ErrorMessage}). " +
                    "The SP skips its whole WBS section after this error, so WBS elements of this run may be missing for every project. " +
                    "Usual cause: a staged WBS row whose project is not in PMWeb (or not active); its WBS rows stay N, so every WBS run fails until that project is created or made active in PMWeb. " +
                    "The integration is Failed, so the next cycle fetches again from {From:yyyy-MM-dd}.",
                    step.Name, step.ProcedureName, duplicateKeys.Count, duplicateKeys[0].ErrorMessage, run.WindowFrom ?? windowFrom);
            }
            return outcome;
        }
        catch (Exception ex) when (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            await runStore.FinishStepAsync(started.RecordId, SapDataSyncStepOutcome.Failed, windowFrom, null, null, ShkrSapDataSyncRunStore.InterruptedMessage, CancellationToken.None);
            logger.LogError("{Integration}: {Outcome} - {Message}.", step.Name, SapDataSyncStepOutcome.Failed.ToRunStatus(), ShkrSapDataSyncRunStore.InterruptedMessage);
            throw;
        }
        catch (Exception ex)
        {
            await runStore.FinishStepAsync(started.RecordId, SapDataSyncStepOutcome.Failed, windowFrom, null, null, ex.Message, CancellationToken.None);
            logger.LogError(ex, "{Integration}: Failed - {Message}", step.Name, ex.Message);
            return SapDataSyncStepOutcome.Failed;
        }
    }

    private async Task RecordSkippedAsync(CycleRun cycleRun, string integration, string reason, CancellationToken cancellationToken)
    {
        var started = await runStore.InsertSkippedAsync(cycleRun.ToStart(integration, null), reason, cancellationToken);
        cycleRun.Number = started.CycleRunId;
    }

    private IDisposable? BeginCycleScope(string cycleName, int cycleRunId) =>
        logger.BeginScope(new Dictionary<string, object>
        {
            ["RunTag"] = $"[SapDataSync-{cycleName} {cycleRunId}] "
        });

    private IDisposable? RenumberScopeIfNeeded(string cycleName, CycleRun cycleRun, IDisposable? scope)
    {
        if (cycleRun.Number is not { } number || number == cycleRun.ExpectedNumber)
        {
            return scope;
        }

        logger.LogWarning(
            "Cycle {Cycle}: the run number is {Number}, not {Expected} as read at the start (another process wrote a cycle at the same time).",
            cycleName, number, cycleRun.ExpectedNumber);
        cycleRun.ExpectedNumber = number;
        scope?.Dispose();
        return BeginCycleScope(cycleName, number);
    }

    private void LogOutcome(ISapDataSyncStep step, SapDataSyncStepOutcome outcome, DateTime? from, DateTime? to, string message)
    {
        const string template = "{Integration} sync {From:yyyy-MM-dd} -> {To:yyyy-MM-dd}: {Outcome} - {Message}";
        var status = outcome.ToRunStatus();
        switch (outcome)
        {
            case SapDataSyncStepOutcome.Good:
                logger.LogInformation(template, step.Name, from, to, status, message);
                break;
            case SapDataSyncStepOutcome.Warning:
            case SapDataSyncStepOutcome.Skipped:
                logger.LogWarning(template, step.Name, from, to, status, message);
                break;
            default:
                logger.LogError(template, step.Name, from, to, status, message);
                break;
        }
    }

    private async Task RecoverInterruptedAsync(CancellationToken cancellationToken)
    {
        var marked = await runStore.MarkInterruptedAsync(cancellationToken);
        if (marked.Count > 0)
        {
            logger.LogError(
                "SapDataSyncScheduler: {Count} integration run(s) were interrupted by an app stop or recycle and are now marked Failed (fetched again next cycle): {Runs}",
                marked.Count, string.Join(" | ", marked));
        }
    }

    private DateTime UtcNow() => timeProvider.GetUtcNow().UtcDateTime;

    private sealed class CycleRun(string cycleName, string startReason)
    {
        public int ExpectedNumber { get; set; }

        public int? Number { get; set; }

        public SapDataSyncRunStart ToStart(string integration, DateTime? windowFrom) =>
            new(Number, cycleName, integration, startReason, windowFrom);
    }
}

public static class SapDataSyncSchedulerPlan
{
    public static IReadOnlyList<string> Validate(ShkrSapDataSyncSchedulerOptions options, IEnumerable<string> knownIntegrations)
    {
        var errors = new List<string>();
        var known = new HashSet<string>(knownIntegrations, StringComparer.OrdinalIgnoreCase);
        var cycleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (options.Cycles.Count == 0)
        {
            errors.Add("no cycles are configured (SapDataSyncScheduler:Cycles)");
        }

        foreach (var (name, integration) in options.Integrations)
        {
            if (!known.Contains(name))
            {
                errors.Add($"SapDataSyncScheduler:Integrations has unknown integration '{name}'");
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

            var order = SapDataSyncStepNames.RequiredOrder.ToList();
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

    public static IEnumerable<(ShkrSapDataSyncCycleOptions Cycle, DateTime OccurrenceUtc)> Occurrences(
        IEnumerable<ShkrSapDataSyncCycleOptions> cycles, DateTime nowUtc)
    {
        foreach (var cycle in cycles.Where(c => c.Enabled))
        {
            for (var dayOffset = -1; dayOffset <= 1; dayOffset++)
            {
                yield return (cycle, nowUtc.Date.AddDays(dayOffset) + cycle.TimeUtc);
            }
        }
    }

    public static (ShkrSapDataSyncCycleOptions Cycle, DateTime OccurrenceUtc)? LatestPast(
        IEnumerable<ShkrSapDataSyncCycleOptions> cycles, DateTime nowUtc)
    {
        var past = Occurrences(cycles, nowUtc).Where(o => o.OccurrenceUtc <= nowUtc).ToList();
        return past.Count == 0 ? null : past.MaxBy(o => o.OccurrenceUtc);
    }

    public static DateTime? NextFuture(IEnumerable<ShkrSapDataSyncCycleOptions> cycles, DateTime nowUtc)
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
