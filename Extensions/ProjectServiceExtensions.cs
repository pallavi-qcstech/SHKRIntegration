using SHKRIntegration.Services;

namespace SHKRIntegration.Extensions;

public static class ProjectServiceExtensions
{
    public static IServiceCollection AddProjects(this IServiceCollection services)
    {
        services.AddShkrSapHttpClientSyncRead(ShkrProjectService.ShkrSapClientName);
        services.AddScoped<ShkrProjectService>();

        return services;
    }
}
