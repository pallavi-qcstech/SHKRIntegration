using SHKRIntegration.Services;

namespace SHKRIntegration.Extensions;

public static class DeliveryServiceExtensions
{
    public static IServiceCollection AddDeliveries(this IServiceCollection services)
    {
        services.AddShkrSapHttpClientSyncRead(ShkrDeliveryService.ShkrSapClientName);
        services.AddScoped<ShkrDeliveryService>();

        return services;
    }
}
