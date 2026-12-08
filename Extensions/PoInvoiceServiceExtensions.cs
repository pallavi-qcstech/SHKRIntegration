using SHKRIntegration.Services;

namespace SHKRIntegration.Extensions;

public static class PoInvoiceServiceExtensions
{
    public static IServiceCollection AddPoInvoice(this IServiceCollection services)
    {
        services.AddShkrSapHttpClientNoRetry(ShkrPoInvoiceService.ShkrSapClientName);
        services.AddScoped<ShkrPoInvoiceService>();

        return services;
    }
}
