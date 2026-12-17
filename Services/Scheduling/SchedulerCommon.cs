using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace SHKRIntegration.Services.Scheduling;

public abstract class ShkrClockSchedulerOptions
{
    public bool Enabled { get; set; }

    public int IntervalMinutes { get; set; }

    public int LockWaitSeconds { get; set; } = 120;

    public int CommandTimeoutSeconds { get; set; } = 600;
}

public sealed class ShkrSapIntegrationSchedulerOptions : ShkrClockSchedulerOptions
{
    public const string SectionName = "SapIntegrationScheduler";

    public ShkrSapIntegrationSchedulerOptions() => IntervalMinutes = 5;

    public string StartProcedure { get; set; } = "SHK_INT_START_INTEGRATION";

    public List<string> AllowedProcedures { get; set; } = [];
}

public sealed class ShkrSapApprovalSchedulerOptions : ShkrClockSchedulerOptions
{
    public const string SectionName = "SapApprovalScheduler";

    public ShkrSapApprovalSchedulerOptions() => IntervalMinutes = 30;

    public List<string> Procedures { get; set; } = [];
}

public sealed class ShkrSapDataSyncSchedulerOptions
{
    public const string SectionName = "SapDataSyncScheduler";

    public bool Enabled { get; set; }

    public bool CatchUpOnStartup { get; set; } = true;

    public TimeSpan CatchUpStartupDelay { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan MaxStartDelay { get; set; } = TimeSpan.FromHours(2);

    public int SapDateUtcOffsetHours { get; set; } = 3;

    public int VendorMaxDaysPerCall { get; set; } = 7;

    public List<ShkrSapDataSyncCycleOptions> Cycles { get; set; } = [];

    public Dictionary<string, ShkrSapDataSyncIntegrationOptions> Integrations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ShkrSapDataSyncCycleOptions
{
    public string Name { get; set; } = string.Empty;

    public TimeSpan TimeUtc { get; set; }

    public bool Enabled { get; set; } = true;

    public List<string> Integrations { get; set; } = [];
}

public sealed class ShkrSapDataSyncIntegrationOptions
{
    public bool Enabled { get; set; } = true;

    public int OverlapDays { get; set; } = 1;

    public DateTime? InitialFromDate { get; set; }

    public List<string> SkipWhenFailed { get; set; } = [];
}

public abstract class ShkrClockScheduler(ShkrClockSchedulerOptions options, TimeProvider timeProvider, ILogger logger) : BackgroundService
{
    protected ShkrClockSchedulerOptions Settings { get; } = options;

    protected TimeProvider Clock { get; } = timeProvider;

    protected ILogger Logger { get; } = logger;

    protected abstract string Name { get; }

    protected abstract string SectionName { get; }

    protected abstract string Describe();

    protected abstract IReadOnlyList<string> CheckSettings();

    protected abstract Task RunScheduledAsync(CancellationToken cancellationToken);

    public static DateTime NextRunUtc(DateTime nowUtc, int intervalMinutes)
    {
        var hourStart = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, nowUtc.Hour, 0, 0, DateTimeKind.Utc);
        var slotsPassed = (int)((nowUtc - hourStart).Ticks / TimeSpan.FromMinutes(intervalMinutes).Ticks);
        return hourStart.AddMinutes((slotsPassed + 1) * intervalMinutes);
    }

    public static List<string> ValidateClock(ShkrClockSchedulerOptions options, string sectionName)
    {
        var errors = new List<string>();
        if (options.IntervalMinutes is < 5 or > 60 || 60 % options.IntervalMinutes != 0)
        {
            errors.Add($"{sectionName}:IntervalMinutes {options.IntervalMinutes} must divide 60 and be 5-60 (5, 6, 10, 12, 15, 20, 30 or 60).");
        }

        if (options.LockWaitSeconds is < 0 or > 600)
        {
            errors.Add($"{sectionName}:LockWaitSeconds {options.LockWaitSeconds} must be 0-600.");
        }

        if (options.CommandTimeoutSeconds < 30)
        {
            errors.Add($"{sectionName}:CommandTimeoutSeconds {options.CommandTimeoutSeconds} is shorter than 30.");
        }

        return errors;
    }

    public static void ValidateProcedures(List<string> errors, string settingName, IEnumerable<string> procedures)
    {
        var list = procedures.ToList();
        if (list.Count == 0 || list.Any(p => ShkrSql.NormalizeProcedureName(p).Length == 0))
        {
            errors.Add($"{settingName} is empty or has an empty name.");
        }

        foreach (var name in list)
        {
            var normalized = ShkrSql.NormalizeProcedureName(name);
            if (normalized.Length > 0 && !ShkrSql.IsSafeProcedureName(normalized))
            {
                errors.Add($"{settingName}: procedure name '{name}' may only contain letters, digits and _.");
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Settings.Enabled)
        {
            Logger.LogWarning("{Scheduler} is OFF ({Section}:Enabled = false) - ProcessId: {ProcessId}", Name, SectionName, Environment.ProcessId);
            return;
        }

        var errors = CheckSettings();
        if (errors.Count > 0)
        {
            Logger.LogError("{Scheduler} NOT started, settings are invalid: {Errors}", Name, string.Join(" | ", errors));
            return;
        }

        Logger.LogInformation(
            "{Scheduler} started - every {Interval} minutes on the clock from the full hour (UTC), {Details} - ProcessId: {ProcessId}",
            Name, Settings.IntervalMinutes, Describe(), Environment.ProcessId);

        try
        {
            var lastDue = DateTime.MinValue;
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = Clock.GetUtcNow().UtcDateTime;
                var due = NextRunUtc(now > lastDue ? now : lastDue, Settings.IntervalMinutes);
                lastDue = due;
                var wait = due - Clock.GetUtcNow().UtcDateTime;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, Clock, stoppingToken);
                }

                try
                {
                    await RunScheduledAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    Logger.LogError(ex, "{Scheduler} run failed: {Message}", Name, ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        Logger.LogInformation("{Scheduler} stopping - ProcessId: {ProcessId}", Name, Environment.ProcessId);
    }
}

public sealed class ShkrSqlLock(SqlConnection connection, string resource, ILogger logger) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        try
        {
            await ShkrSql.ReleaseLockAsync(connection, resource);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not release the lock {Lock}: {Message}", resource, ex.Message);
        }

        await connection.DisposeAsync();
    }
}

public static class ShkrSql
{
    public const string SchedulerLock = "SHKRIntegration_QueueProcessor";

    public static string NormalizeProcedureName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var value = name.Trim().Replace("[", string.Empty).Replace("]", string.Empty);
        if (value.StartsWith("dbo.", StringComparison.OrdinalIgnoreCase))
        {
            value = value[4..];
        }

        return value.Trim();
    }

    public static bool IsSafeProcedureName(string normalizedName) =>
        normalizedName.Length > 0 && normalizedName.All(c => char.IsLetterOrDigit(c) || c == '_');

    public static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public static async Task ExecuteProcedureAsync(
        string connectionString, string procedure, int commandTimeoutSeconds, long? tranId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(connectionString, cancellationToken);
        await using var command = new SqlCommand("dbo." + procedure, connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = commandTimeoutSeconds
        };
        if (tranId is { } id)
        {
            command.Parameters.Add("@TRAN_ID", SqlDbType.BigInt).Value = id;
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task<ShkrSqlLock?> TakeLockAsync(
        string connectionString, string resource, int waitSeconds, ILogger logger, CancellationToken cancellationToken)
    {
        var connection = await OpenAsync(connectionString, cancellationToken);
        try
        {
            if (await TryTakeLockAsync(connection, resource, waitSeconds * 1000, cancellationToken))
            {
                return new ShkrSqlLock(connection, resource, logger);
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        await connection.DisposeAsync();
        return null;
    }

    public static async Task<bool> TryTakeLockAsync(SqlConnection connection, string resource, int waitMilliseconds, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("sp_getapplock", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = waitMilliseconds / 1000 + 30
        };
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource;
        command.Parameters.Add("@LockMode", SqlDbType.VarChar, 32).Value = "Exclusive";
        command.Parameters.Add("@LockOwner", SqlDbType.VarChar, 32).Value = "Session";
        command.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = waitMilliseconds;
        var result = command.Parameters.Add("@Result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (int)result.Value >= 0;
    }

    public static async Task ReleaseLockAsync(SqlConnection connection, string resource)
    {
        await using var command = new SqlCommand("sp_releaseapplock", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource;
        command.Parameters.Add("@LockOwner", SqlDbType.VarChar, 32).Value = "Session";
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}

public static class SchedulingExtensions
{
    public static IServiceCollection AddSapDataSyncScheduler(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ShkrSapDataSyncSchedulerOptions>(configuration.GetSection(ShkrSapDataSyncSchedulerOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ISapDataSyncRunStore, ShkrSapDataSyncRunStore>();
        services.AddSingleton<ISapDataSyncStep>(sp => new SapDataSyncVendorStep(sp.GetRequiredService<ShkrVendorService>()));

        foreach (var definition in SapDataSyncDateWindowStep.Definitions)
        {
            services.AddSingleton<ISapDataSyncStep>(sp => new SapDataSyncDateWindowStep(definition, sp.GetRequiredService<IServiceScopeFactory>()));
        }

        services.AddHostedService<ShkrSapDataSyncSchedulerService>();
        return services;
    }

    public static IServiceCollection AddSapIntegrationScheduler(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ShkrSapIntegrationSchedulerOptions>(configuration.GetSection(ShkrSapIntegrationSchedulerOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<ShkrSapIntegrationSchedulerService>();
        return services;
    }

    public static IServiceCollection AddSapApprovalScheduler(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ShkrSapApprovalSchedulerOptions>(configuration.GetSection(ShkrSapApprovalSchedulerOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ShkrApprovalMonitor>();
        services.AddHostedService<ShkrSapApprovalSchedulerService>();
        return services;
    }
}
