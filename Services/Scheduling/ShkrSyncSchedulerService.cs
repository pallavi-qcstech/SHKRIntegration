using Microsoft.Extensions.Options;
using SHKRIntegration.Options;

namespace SHKRIntegration.Services.Scheduling;

public sealed class ShkrSyncSchedulerService(
    IOptions<ShkrSyncSchedulerOptions> schedulerOptions,
    IEnumerable<ISyncStep> steps,
    ISyncRunStore runStore,
    TimeProvider timeProvider,
    ILogger<ShkrSyncSchedulerService> logger) : BackgroundService
{
    public const string ScheduledStart = "Scheduled";
    public const string MissedRunStart = "MissedRun";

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
                $"[{string.Join(" -> ", c.Integrations)}]{(c.Enabled ? string.Empty : " OFF")}")),
            Environment.ProcessId);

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
                    "SyncScheduler: cycle {Cycle} of {Occurrence:yyyy-MM-dd HH:mm} UTC did not run (app was down) - running the missed cycle now.",
                    latest.Cycle.Name, latest.OccurrenceUtc);
                await RunCycleAsync(latest.Cycle, MissedRunStart, stoppingToken);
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
                        await RunCycleAsync(due.Cycle, ScheduledStart, stoppingToken);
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

    public async Task<IReadOnlyList<(string Integration, SyncStepOutcome Outcome)>> RunCycleAsync(
        ShkrSyncCycleOptions cycle, string startReason, CancellationToken cancellationToken)
    {
        var outcomes = new List<(string Integration, SyncStepOutcome Outcome)>();
        var cycleRun = new CycleRun(cycle.Name, startReason);
        IDisposable? numberScope = null;

        try
        {
            cycleRun.ExpectedNumber = await runStore.PeekNextCycleRunIdAsync(cancellationToken);
            numberScope = BeginCycleScope(cycle.Name, cycleRun.ExpectedNumber);

            await RecoverInterruptedAsync(cancellationToken);

            var today = SyncSchedulerPlan.SapToday(UtcNow(), _options.SapDateUtcOffsetHours);
            logger.LogInformation("Cycle {Cycle} ({StartReason}) starting - SAP date {Today:yyyy-MM-dd}.", cycle.Name, startReason, today);

            var notClean = new List<string>();
            foreach (var integration in cycle.Integrations)
            {
                var step = _steps[integration];
                var integrationOptions = _options.Integrations.GetValueOrDefault(integration) ?? new ShkrSyncIntegrationOptions();

                SyncStepOutcome outcome;
                if (!integrationOptions.Enabled)
                {
                    logger.LogInformation("Integration {Integration} is OFF (SyncScheduler:Integrations:{Integration}:Enabled = false).", integration, integration);
                    await RecordSkippedAsync(cycleRun, integration,
                        $"skipped: switched off (SyncScheduler:Integrations:{integration}:Enabled = false)", cancellationToken);
                    outcomes.Add((integration, SyncStepOutcome.Skipped));
                    numberScope = RenumberScopeIfNeeded(cycle.Name, cycleRun, numberScope);
                    continue;
                }

                var blocking = integrationOptions.SkipWhenFailed.Intersect(notClean, StringComparer.OrdinalIgnoreCase).ToList();
                if (blocking.Count > 0)
                {
                    var reason = $"skipped: {string.Join(", ", blocking)} did not finish cleanly in this cycle";
                    logger.LogWarning("{Integration}: SKIPPED - {Blocking} did not finish cleanly in this cycle.", integration, string.Join(", ", blocking));
                    await RecordSkippedAsync(cycleRun, integration, reason, cancellationToken);
                    outcome = SyncStepOutcome.Skipped;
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

    private async Task<SyncStepOutcome> RunStepAsync(
        CycleRun cycleRun, ISyncStep step, ShkrSyncIntegrationOptions integrationOptions,
        DateTime today, CancellationToken cancellationToken)
    {
        var lastGood = await runStore.GetLastGoodSyncToDateAsync(step.Name, cancellationToken);
        var from = SyncSchedulerPlan.WindowStart(lastGood, integrationOptions.OverlapDays, integrationOptions.InitialFromDate, today);
        if (from is not { } windowFrom)
        {
            logger.LogWarning(
                "{Integration}: SKIPPED - no earlier good run and no SyncScheduler:Integrations:{Integration}:InitialFromDate; set the first date.",
                step.Name, step.Name);
            await RecordSkippedAsync(cycleRun, step.Name,
                $"skipped: no earlier good run and no SyncScheduler:Integrations:{step.Name}:InitialFromDate", cancellationToken);
            return SyncStepOutcome.Skipped;
        }

        var started = await runStore.StartStepAsync(cycleRun.ToStart(step.Name, windowFrom), cancellationToken);
        cycleRun.Number = started.CycleRunId;

        try
        {
            var run = await step.RunAsync(new SyncStepContext(today, windowFrom, _options.VendorMaxDaysPerCall), cancellationToken);
            var (outcome, message) = SyncStepClassifier.Classify(step, run);

            await runStore.FinishStepAsync(started.RecordId, outcome, run.WindowFrom ?? windowFrom, run.WindowTo, run.Result, message, cancellationToken);
            LogOutcome(step, outcome, run.WindowFrom ?? windowFrom, run.WindowTo, message);

            var duplicateKeys = SyncStepClassifier.WbsDuplicateKeyErrors(step, run);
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
            await runStore.FinishStepAsync(started.RecordId, SyncStepOutcome.Failed, windowFrom, null, null, ShkrSyncRunStore.InterruptedMessage, CancellationToken.None);
            logger.LogError("{Integration}: {Outcome} - {Message}.", step.Name, SyncStepOutcome.Failed.ToRunStatus(), ShkrSyncRunStore.InterruptedMessage);
            throw;
        }
        catch (Exception ex)
        {
            await runStore.FinishStepAsync(started.RecordId, SyncStepOutcome.Failed, windowFrom, null, null, ex.Message, CancellationToken.None);
            logger.LogError(ex, "{Integration}: Failed - {Message}", step.Name, ex.Message);
            return SyncStepOutcome.Failed;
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
            ["RunTag"] = $"[Sync-{cycleName} {cycleRunId}] "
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

    private void LogOutcome(ISyncStep step, SyncStepOutcome outcome, DateTime? from, DateTime? to, string message)
    {
        const string template = "{Integration} sync {From:yyyy-MM-dd} -> {To:yyyy-MM-dd}: {Outcome} - {Message}";
        var status = outcome.ToRunStatus();
        switch (outcome)
        {
            case SyncStepOutcome.Good:
                logger.LogInformation(template, step.Name, from, to, status, message);
                break;
            case SyncStepOutcome.Warning:
            case SyncStepOutcome.Skipped:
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
                "SyncScheduler: {Count} integration run(s) were interrupted by an app stop or recycle and are now marked Failed (fetched again next cycle): {Runs}",
                marked.Count, string.Join(" | ", marked));
        }
    }

    private DateTime UtcNow() => timeProvider.GetUtcNow().UtcDateTime;

    private sealed class CycleRun(string cycleName, string startReason)
    {
        public int ExpectedNumber { get; set; }

        public int? Number { get; set; }

        public SyncRunStart ToStart(string integration, DateTime? windowFrom) =>
            new(Number, cycleName, integration, startReason, windowFrom);
    }
}
