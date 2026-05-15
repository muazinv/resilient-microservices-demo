using Microsoft.Extensions.DependencyInjection;
using OrderService.Configuration;
using OrderService.HttpClients;
using OrderService.Middleware;
using OrderService.Observability;
using OrderService.Resilience;
using Polly;
using Polly.Registry;

namespace OrderService.Extensions;

/// <summary>
/// IServiceCollection extensions that wire up resilience for the demo.
/// Kept in a dedicated extension to keep <c>Program.cs</c> clean and to
/// model how you would isolate resilience config per downstream dependency.
/// </summary>
public static class ResilienceServiceCollectionExtensions
{
    public static IServiceCollection AddPaymentServiceResilience(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // 1) Bind feature-flag style options from IConfiguration.
        services.Configure<ResilienceOptions>(configuration.GetSection(ResilienceOptions.SectionName));

        // 2) Register the in-memory metrics sink as a singleton so all
        //    pipeline callbacks share the same counters.
        services.AddSingleton<CircuitBreakerMetrics>();

        // 3) Build and register the named pipeline. Using
        //    ResiliencePipelineRegistry lets you keep multiple isolated
        //    pipelines (one per downstream service) and look them up by key.
        services.AddResiliencePipeline<string, HttpResponseMessage>(
            PaymentResiliencePipelineFactory.PipelineKey,
            (builder, context) =>
            {
                var sp = context.ServiceProvider;
                var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ResilienceOptions>>().Value;
                var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("PaymentResiliencePipeline");
                var metrics = sp.GetRequiredService<CircuitBreakerMetrics>();

                // Compose into the builder passed in by the registry.
                // (We reuse the factory's exact strategy ordering.)
                var src = PaymentResiliencePipelineFactory.Build(opts, logger, metrics);
                builder.AddPipeline(src);
            });

        // 4) The correlation propagation handler must be registered as transient
        //    because IHttpClientFactory creates a new handler chain per client.
        services.AddTransient<CorrelationIdPropagationHandler>();

        // 5) Typed HttpClient. Base address comes from configuration so
        //    the same image works in docker-compose (service DNS) and local dev.
        var baseUrl = configuration["PaymentService:BaseUrl"]
                      ?? throw new InvalidOperationException("PaymentService:BaseUrl is not configured.");

        services.AddHttpClient<PaymentApiClient>("payments", client =>
        {
            client.BaseAddress = new Uri(baseUrl);
            client.Timeout = Timeout.InfiniteTimeSpan; // Polly owns the timeout, not HttpClient.
            client.DefaultRequestHeaders.Add("Accept", "application/json");
        })
        .AddHttpMessageHandler<CorrelationIdPropagationHandler>();

        return services;
    }
}
