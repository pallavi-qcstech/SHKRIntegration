using Microsoft.Extensions.DependencyInjection.Extensions;
using SHKRIntegration.Options;
using SHKRIntegration.Services;
using SHKRIntegration.Services.Scheduling;

namespace SHKRIntegration.Extensions;

public static class SyncSchedulerExtensions
{
    public static IServiceCollection AddSyncScheduler(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ShkrSyncSchedulerOptions>(configuration.GetSection(ShkrSyncSchedulerOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ISyncRunStore, ShkrSyncRunStore>();
        services.AddSingleton<ISyncStep>(sp => new VendorSyncStep(sp.GetRequiredService<ShkrVendorService>()));

        foreach (var definition in DateWindowSyncStep.Definitions)
        {
            services.AddSingleton<ISyncStep>(sp => new DateWindowSyncStep(definition, sp.GetRequiredService<IServiceScopeFactory>()));
        }

        services.AddHostedService<ShkrSyncSchedulerService>();
        return services;
    }
}
