using Microsoft.Extensions.Options;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public sealed class ShkrSyncSchedulerService(
    IOptions<ShkrSyncSchedulerOptions> schedulerOptions,
    IOptions<ShkrVendorOptions> vendorOptions,
    IEnumerable<ISyncStep> steps,
    ISyncRunStore runStore,
    TimeProvider timeProvider,
    ILogger<ShkrSyncSchedulerService> logger) : BackgroundService
{
    public const string SlotTrigger = "Slot";
    public const string CatchUpTrigger = "CatchUp";

    private readonly ShkrSyncSchedulerOptions _options = schedulerOptions.Value;
    private readonly Dictionary<string, ISyncStep> _steps = steps.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Cycle, DateTime Occurrence)> _handled = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogWarning("SyncScheduler is OFF (SyncScheduler:Enabled = false) - ProcessId: {ProcessId}", Environment.ProcessId);
            return;
        }

        var configErrors = SyncSchedulerPlan.Validate(_options, _steps.Keys);
        if (configErrors.Count > 0)
        {
            logger.LogError("SyncScheduler NOT started, settings are invalid: {Errors}", string.Join(" | ", configErrors));
            return;
        }

        logger.LogInformation(
            "SyncScheduler started - cycles: {Cycles} - ProcessId: {ProcessId}",
            string.Join("; ", _options.Cycles.Select(c =>
                $"{c.Name} {c.TimeUtc:hh\\:mm} UTC ({(c.TimeUtc + TimeSpan.FromHours(_options.SapDateUtcOffsetHours)).ToString("hh\\:mm")} UTC+{_options.SapDateUtcOffsetHours}) " +
                $"[{string.Join(" -> ", c.Jobs)}]{(c.Enabled ? string.Empty : " OFF")}")),
            Environment.ProcessId);

        if (VendorStepScheduled() && vendorOptions.Value.DailyRunEnabled)
        {
            logger.LogError(
                "SyncScheduler: the vendor step is scheduled but Vendor:DailyRunEnabled is true (ShkrVendorService runs its own daily sync). " +
                "The scheduler SKIPS its vendor step until Vendor:DailyRunEnabled is set to false.");
        }

        try
        {
            await Task.Delay(_options.CatchUpStartupDelay, timeProvider, stoppingToken);

            if (!await runStore.TableExistsAsync(stoppingToken))
            {
                logger.LogError("SyncScheduler NOT started: table {Table} does not exist.", ShkrSyncRunStore.TableName);
                return;
            }

            var startNow = UtcNow();
            foreach (var occurrence in SyncSchedulerPlan.Occurrences(_options.Cycles, startNow).Where(o => o.OccurrenceUtc <= startNow))
            {
                _handled.Add((occurrence.Cycle.Name, occurrence.OccurrenceUtc));
            }

            await RecoverInterruptedAsync(stoppingToken);

            if (_options.CatchUpOnStartup && SyncSchedulerPlan.LatestPast(_options.Cycles, startNow) is { } latest
                && !await runStore.HasCycleRunSinceAsync(latest.Cycle.Name, latest.OccurrenceUtc, stoppingToken))
            {
                logger.LogWarning(
                    "SyncScheduler: cycle {Cycle} of {Occurrence:yyyy-MM-dd HH:mm} UTC did not run (app was down) - catching up now.",
                    latest.Cycle.Name, latest.OccurrenceUtc);
                await RunCycleAsync(latest.Cycle, CatchUpTrigger, stoppingToken);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                var now = UtcNow();
                var due = SyncSchedulerPlan.Occurrences(_options.Cycles, now)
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
                            "SyncScheduler: cycle {Cycle} of {Occurrence:yyyy-MM-dd HH:mm} UTC SKIPPED - it would start {Minutes:0} min late (limit {Limit}), the previous cycle ran too long.",
                            due.Cycle.Name, due.OccurrenceUtc, late.TotalMinutes, _options.MaxStartDelay);
                    }
                    else
                    {
                        await RunCycleAsync(due.Cycle, SlotTrigger, stoppingToken);
                    }

                    _handled.RemoveWhere(h => h.Occurrence < now.AddDays(-3));
                    continue;
                }

                var next = SyncSchedulerPlan.NextFuture(_options.Cycles, now);
                var wait = next is { } n ? n - now : TimeSpan.FromHours(1);
                await Task.Delay(wait > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : wait, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("SyncScheduler stopping.");
        }
    }

    public async Task<IReadOnlyList<(string Job, string Step, SyncStepOutcome Outcome)>> RunCycleAsync(
        ShkrSyncCycleOptions cycle, string trigger, CancellationToken cancellationToken)
    {
        var cycleRunId = Guid.NewGuid();
        var outcomes = new List<(string Job, string Step, SyncStepOutcome Outcome)>();
        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["RunTag"] = $"[Sync-{cycle.Name} {cycleRunId.ToString("N")[..4]}] "
        });

        try
        {
            await RecoverInterruptedAsync(cancellationToken);

            var today = SyncSchedulerPlan.SapToday(UtcNow(), _options.SapDateUtcOffsetHours);
            logger.LogInformation("Cycle {Cycle} ({Trigger}) starting - SAP date {Today:yyyy-MM-dd}.", cycle.Name, trigger, today);

            var notGoodJobs = new List<string>();
            foreach (var jobName in cycle.Jobs)
            {
                var job = _options.Jobs[jobName];
                if (!job.Enabled)
                {
                    logger.LogInformation("Job {Job} is OFF (SyncScheduler:Jobs:{Job}:Enabled = false).", jobName, jobName);
                    continue;
                }

                var blockingJobs = job.SkipWhenFailed.Intersect(notGoodJobs, StringComparer.OrdinalIgnoreCase).ToList();
                if (blockingJobs.Count > 0)
                {
                    logger.LogWarning("Job {Job} SKIPPED: job(s) {Jobs} did not finish cleanly in this cycle.", jobName, string.Join(", ", blockingJobs));
                    notGoodJobs.Add(jobName);
                    continue;
                }

                if (notGoodJobs.Count > 0)
                {
                    logger.LogWarning(
                        "Job {Job} runs although job(s) {Jobs} did not finish cleanly in this cycle; records that need their data may go to E and are fetched again next cycle.",
                        jobName, string.Join(", ", notGoodJobs));
                }

                var jobGood = true;
                var stopRest = false;
                foreach (var stepName in job.Steps)
                {
                    var step = _steps[stepName];
                    var stepOptions = _options.Steps.GetValueOrDefault(stepName) ?? new ShkrSyncStepOptions();

                    if (!stepOptions.Enabled)
                    {
                        logger.LogInformation("Step {Step} is OFF (SyncScheduler:Steps:{Step}:Enabled = false).", stepName, stepName);
                        continue;
                    }

                    SyncStepOutcome outcome;
                    if (stopRest)
                    {
                        outcome = SyncStepOutcome.Skipped;
                        logger.LogWarning("{Job}/{Step}: SKIPPED - an earlier step of this job did not finish cleanly.", jobName, stepName);
                    }
                    else
                    {
                        outcome = await RunStepAsync(cycle, jobName, step, stepOptions, today, trigger, cycleRunId, cancellationToken);
                    }

                    outcomes.Add((jobName, stepName, outcome));
                    if (!outcome.MovesWindow())
                    {
                        jobGood = false;
                        stopRest |= !job.IndependentSteps;
                    }
                }

                if (!jobGood)
                {
                    notGoodJobs.Add(jobName);
                }
            }

            logger.LogInformation(
                "Cycle {Cycle} finished: {Outcomes}.",
                cycle.Name, outcomes.Count == 0 ? "no steps ran" : string.Join(", ", outcomes.Select(o => $"{o.Step} {o.Outcome}")));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Cycle {Cycle} stopped by an unexpected error.", cycle.Name);
        }

        return outcomes;
    }

    private async Task<SyncStepOutcome> RunStepAsync(
        ShkrSyncCycleOptions cycle, string jobName, ISyncStep step, ShkrSyncStepOptions stepOptions,
        DateTime today, string trigger, Guid cycleRunId, CancellationToken cancellationToken)
    {
        if (step.Name == SyncStepNames.Vendor && vendorOptions.Value.DailyRunEnabled)
        {
            logger.LogError("{Job}/{Step}: SKIPPED - Vendor:DailyRunEnabled is true; set it to false so only the scheduler runs Vendor.", jobName, step.Name);
            return SyncStepOutcome.Skipped;
        }

        DateTime? from = null;
        if (step.UsesDateWindow)
        {
            var lastGood = await runStore.GetLastGoodWindowToAsync(step.Name, cancellationToken);
            from = SyncSchedulerPlan.WindowStart(lastGood, stepOptions.OverlapDays, stepOptions.InitialFromDate, today);
            if (from is null)
            {
                logger.LogWarning(
                    "{Job}/{Step}: SKIPPED - no earlier good run and no SyncScheduler:Steps:{Step}:InitialFromDate; set the first date.",
                    jobName, step.Name, step.Name);
                return SyncStepOutcome.Skipped;
            }
        }

        var runId = await runStore.StartStepAsync(
            new SyncRunStart(cycleRunId, cycle.Name, jobName, step.Name, trigger, from), cancellationToken);

        try
        {
            var run = await step.RunAsync(new SyncStepContext(today, from, _options.VendorMaxDaysPerCall), cancellationToken);
            var (outcome, message) = SyncStepClassifier.Classify(step, run);
            var windowTo = step.UsesDateWindow ? today : run.WindowTo;

            await runStore.FinishStepAsync(runId, outcome, run.WindowFrom ?? from, windowTo, run.Result, message, cancellationToken);
            LogOutcome(jobName, step, outcome, run.WindowFrom ?? from, windowTo, message);

            var duplicateKeys = SyncStepClassifier.WbsDuplicateKeyErrors(step, run);
            if (duplicateKeys.Count > 0)
            {
                logger.LogError(
                    "{Job}/{Step}: {Procedure} wrote {Count} duplicate key error(s) to xx_int_ErrorLog (first: {ErrorMessage}). " +
                    "The SP skips its whole WBS section after this error, so WBS elements of this run may be missing for every project. " +
                    "Usual cause: a staged WBS row whose project is not in PMWeb (or not active); its WBS rows stay N, so every WBS run fails until that project is created or made active in PMWeb. " +
                    "The step is Failed, so the next cycle fetches again from {From:yyyy-MM-dd}.",
                    jobName, step.Name, step.ProcedureName, duplicateKeys.Count, duplicateKeys[0].ErrorMessage, run.WindowFrom ?? from);
            }
            return outcome;
        }
        catch (Exception ex) when (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            await runStore.FinishStepAsync(runId, SyncStepOutcome.Failed, from, null, null, ShkrSyncRunStore.InterruptedMessage, CancellationToken.None);
            logger.LogError("{Job}/{Step}: {Outcome} - {Message}.", jobName, step.Name, SyncStepOutcome.Failed, ShkrSyncRunStore.InterruptedMessage);
            throw;
        }
        catch (Exception ex)
        {
            await runStore.FinishStepAsync(runId, SyncStepOutcome.Failed, from, null, null, ex.Message, CancellationToken.None);
            logger.LogError(ex, "{Job}/{Step}: Failed - {Message}", jobName, step.Name, ex.Message);
            return SyncStepOutcome.Failed;
        }
    }

    private void LogOutcome(string jobName, ISyncStep step, SyncStepOutcome outcome, DateTime? from, DateTime? to, string message)
    {
        const string template = "{Job}/{Step} window {From:yyyy-MM-dd} -> {To:yyyy-MM-dd}: {Outcome} - {Message}";
        switch (outcome)
        {
            case SyncStepOutcome.Good:
                logger.LogInformation(template, jobName, step.Name, from, to, outcome, message);
                break;
            case SyncStepOutcome.Warning:
            case SyncStepOutcome.Skipped:
                logger.LogWarning(template, jobName, step.Name, from, to, outcome, message);
                break;
            default:
                logger.LogError(template, jobName, step.Name, from, to, outcome, message);
                break;
        }
    }

    private async Task RecoverInterruptedAsync(CancellationToken cancellationToken)
    {
        var marked = await runStore.MarkInterruptedAsync(cancellationToken);
        if (marked.Count > 0)
        {
            logger.LogError(
                "SyncScheduler: {Count} step run(s) were interrupted by an app stop or recycle and are now marked F (fetched again next cycle): {Runs}",
                marked.Count, string.Join(" | ", marked));
        }
    }

    private bool VendorStepScheduled() =>
        _options.Cycles.Where(c => c.Enabled)
            .SelectMany(c => c.Jobs)
            .Where(j => _options.Jobs.TryGetValue(j, out var job) && job.Enabled)
            .SelectMany(j => _options.Jobs[j].Steps)
            .Any(s => s.Equals(SyncStepNames.Vendor, StringComparison.OrdinalIgnoreCase));

    private DateTime UtcNow() => timeProvider.GetUtcNow().UtcDateTime;
}
