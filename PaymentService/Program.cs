
using HealthChecks.UI.Client;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using PaymentService.Middleware;

namespace PaymentService;

/// <summary>
/// PaymentService entrypoint - the DOWNSTREAM service in the Circuit Breaker demo.
/// It deliberately supports failure-injection modes to drive OrderService's
/// circuit breaker through Closed -> Open -> Half-Open transitions.
/// </summary>
public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Services.AddControllers();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new() { Title = "PaymentService (chaos-enabled)", Version = "v1" });
        });
        builder.Services.AddHealthChecks();

        var app = builder.Build();

        if (app.Environment.IsDevelopment())
        {
            app.UseSwagger();
            app.UseSwaggerUI();
        }

        // Correlation IDs flow from OrderService -> PaymentService so logs
        // on both sides can be stitched together.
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
