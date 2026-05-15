using HealthChecks.UI.Client;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OrderService.Extensions;
using OrderService.Middleware;
using OrderService.Services;

namespace OrderService;

/// <summary>
/// OrderService entrypoint. Client side of the demo - owns the Polly v8
/// resilience pipeline that wraps every call to PaymentService.
/// </summary>
public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.IncludeScopes = true;
            o.SingleLine = false;
            o.TimestampFormat = "HH:mm:ss.fff ";
        });
        builder.Logging.AddDebug();

        builder.Services.AddControllers();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new()
            {
                Title = "OrderService (circuit-breaker demo)",
                Version = "v1",
                Description =
                    "Place an order to trigger a payment call through the Polly v8 resilience pipeline. " +
                    "Use `failureMode` (success|transient|persistent|slow|random) to drive chaos."
            });
        });

        builder.Services.AddScoped<OrderService_>();
        builder.Services.AddPaymentServiceResilience(builder.Configuration);
        builder.Services.AddHealthChecks();

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService("OrderService"))
            .WithTracing(t => t
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddConsoleExporter())
            .WithMetrics(m => m
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter("Polly")
                .AddConsoleExporter());

        var app = builder.Build();

        if (app.Environment.IsDevelopment())
        {
            app.UseSwagger();
            app.UseSwaggerUI();
        }

        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseAuthorization();
        app.MapControllers();

        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
        });

        app.Run();
    }
}
