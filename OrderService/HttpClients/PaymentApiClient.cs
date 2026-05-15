using System.Net.Http.Json;
using OrderService.Models;
using OrderService.Observability;
using Polly.Registry;

namespace OrderService.HttpClients;

/// <summary>
/// Typed HttpClient for PaymentService. We deliberately wrap the call inside
/// the named Polly pipeline so the controller stays oblivious to resilience
/// concerns - classic separation between business logic and resilience policy.
/// </summary>
public sealed class PaymentApiClient
{
    private readonly HttpClient _http;
    private readonly ResiliencePipelineProvider<string> _pipelineProvider;
    private readonly CircuitBreakerMetrics _metrics;
    private readonly ILogger<PaymentApiClient> _logger;

    public PaymentApiClient(
        HttpClient http,
        ResiliencePipelineProvider<string> pipelineProvider,
        CircuitBreakerMetrics metrics,
        ILogger<PaymentApiClient> logger)
    {
        _http = http;
        _pipelineProvider = pipelineProvider;
        _metrics = metrics;
        _logger = logger;
    }

    /// <summary>
    /// Calls <c>POST /api/payments/process</c> through the resilience pipeline.
    /// </summary>
    /// <param name="failureMode">
    /// Forwarded to PaymentService via query string for chaos testing
    /// (success | transient | persistent | slow | random).
    /// </param>
    public async Task<PaymentResponse?> ProcessPaymentAsync(PaymentRequest request, string? failureMode, CancellationToken ct)
    {
        var pipeline = _pipelineProvider.GetPipeline<HttpResponseMessage>(Resilience.PaymentResiliencePipelineFactory.PipelineKey);
        _metrics.RecordCall();

        var url = string.IsNullOrWhiteSpace(failureMode)
            ? "/api/payments/process"
            : $"/api/payments/process?failureMode={Uri.EscapeDataString(failureMode)}";

        var response = await pipeline.ExecuteAsync(async token =>
        {
            _logger.LogInformation("Calling PaymentService for order {OrderId} (mode={Mode})", request.OrderId, failureMode ?? "success");
            return await _http.PostAsJsonAsync(url, request, token);
        }, ct);

        if (!response.IsSuccessStatusCode)
        {
            _metrics.RecordFailure();
            _logger.LogWarning("PaymentService returned {Status} for order {OrderId}", (int)response.StatusCode, request.OrderId);
            return null;
        }

        _metrics.RecordSuccess();
        return await response.Content.ReadFromJsonAsync<PaymentResponse>(cancellationToken: ct);
    }
}
