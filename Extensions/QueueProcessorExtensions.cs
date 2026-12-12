using Microsoft.Extensions.DependencyInjection.Extensions;
using SHKRIntegration.Options;
using SHKRIntegration.Services.Scheduling;

namespace SHKRIntegration.Extensions;

public static class QueueProcessorExtensions
{
    public static IServiceCollection AddQueueProcessor(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ShkrQueueProcessorOptions>(configuration.GetSection(ShkrQueueProcessorOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<ShkrQueueProcessorService>();
        return services;
    }
}
