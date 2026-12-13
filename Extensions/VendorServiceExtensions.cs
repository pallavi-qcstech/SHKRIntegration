using SHKRIntegration.Services;

namespace SHKRIntegration.Extensions;

public static class VendorServiceExtensions
{
    public static IServiceCollection AddVendors(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddShkrSapHttpClientSyncRead(ShkrVendorService.ShkrSapClientName);

        services.AddSingleton<ShkrVendorService>();

        return services;
    }
}
