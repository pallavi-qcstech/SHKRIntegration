using System.Net;
using System.Net.Http.Headers;
using System.Text;

using Microsoft.Extensions.Options;
using SHKRIntegration.Handlers;
using SHKRIntegration.Options;

namespace SHKRIntegration.Extensions;


public static class ShkrSapIntegrationExtensions
{
    public static readonly TimeSpan NoRetryTimeout = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan SyncReadTimeout = TimeSpan.FromMinutes(5);

    public static IServiceCollection AddShkrSapApiOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ShkrSapApiOptions>(configuration.GetSection(ShkrSapApiOptions.SectionName));
        services.AddTransient<ShkrSapCsrfTokenHandler>();
        services.AddTransient<ShkrSapRequestResponseLoggingHandler>();
        return services;
    }


    public static IHttpClientBuilder AddShkrSapHttpClient(this IServiceCollection services, string clientName)
    {
        var builder = services.AddHttpClient(clientName, ConfigureShkrSapClient)
            .ConfigurePrimaryHttpMessageHandler(CreateShkrSapHandler)
            .AddHttpMessageHandler<ShkrSapCsrfTokenHandler>()
            .AddHttpMessageHandler<ShkrSapRequestResponseLoggingHandler>();

        builder.AddStandardResilienceHandler();

        return builder;
    }

    public static IHttpClientBuilder AddShkrSapHttpClientNoRetry(this IServiceCollection services, string clientName)
    {
        return services.AddHttpClient(clientName, ConfigureShkrSapClient)
            .ConfigureHttpClient(c => c.Timeout = NoRetryTimeout)
            .ConfigurePrimaryHttpMessageHandler(CreateShkrSapHandler)
            .AddHttpMessageHandler<ShkrSapCsrfTokenHandler>()
            .AddHttpMessageHandler<ShkrSapRequestResponseLoggingHandler>();
    }

    public static IHttpClientBuilder AddShkrSapHttpClientLargeRead(this IServiceCollection services, string clientName, TimeSpan timeout)
    {
        return services.AddHttpClient(clientName, ConfigureShkrSapClient)
            .ConfigureHttpClient(c => c.Timeout = timeout)
            .ConfigurePrimaryHttpMessageHandler(CreateShkrSapHandler)
            .AddHttpMessageHandler<ShkrSapCsrfTokenHandler>();
    }

    public static IHttpClientBuilder AddShkrSapHttpClientSyncRead(this IServiceCollection services, string clientName)
    {
        return services.AddHttpClient(clientName, ConfigureShkrSapClient)
            .ConfigureHttpClient(c => c.Timeout = SyncReadTimeout)
            .ConfigurePrimaryHttpMessageHandler(CreateShkrSapHandler)
            .AddHttpMessageHandler<ShkrSapCsrfTokenHandler>()
            .AddHttpMessageHandler<ShkrSapRequestResponseLoggingHandler>();
    }

    private static void ConfigureShkrSapClient(IServiceProvider sp, HttpClient client)
    {
        var options = sp.GetRequiredService<IOptions<ShkrSapApiOptions>>().Value;

        client.BaseAddress = new Uri(options.BaseUrl);

        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(options.Username))
        {
            var credentials = Convert.ToBase64String(
                Encoding.ASCII.GetBytes($"{options.Username}:{options.Password}"));

            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", credentials);
        }
    }

    private static HttpClientHandler CreateShkrSapHandler() => new()
    {
        UseCookies = true,
        CookieContainer = new CookieContainer()
    };
}
