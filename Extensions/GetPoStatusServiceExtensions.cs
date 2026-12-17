using Microsoft.Extensions.DependencyInjection.Extensions;
using SHKRIntegration.Services;
using SHKRIntegration.Services.Scheduling;

namespace SHKRIntegration.Extensions;

public static class GetPoStatusServiceExtensions
{
    public static IServiceCollection AddGetPoStatus(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddShkrSapHttpClientNoRetry(ShkrGetPoStatusServiceBase.ShkrSapClientName);

        services.TryAddSingleton<ShkrApprovalMonitor>();
        services.AddSingleton<ShkrGetPoStatusService>();

        return services;
    }
}
