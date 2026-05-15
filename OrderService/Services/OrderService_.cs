using OrderService.HttpClients;
using OrderService.Models;
using OrderService.Observability;

namespace OrderService.Services;

/// <summary>
/// Orchestrator service for the "Place Order -> Process Payment" flow.
/// Demonstrates how a domain service can stay free of resilience concerns:
/// it just calls <see cref="PaymentApiClient"/> and handles the two outcomes
/// (success vs degraded/null) returning a graceful response either way.
/// </summary>
public sealed class OrderService_
{
    private readonly PaymentApiClient _payments;
    private readonly CircuitBreakerMetrics _metrics;
    private readonly ILogger<OrderService_> _logger;

    public OrderService_(PaymentApiClient payments, CircuitBreakerMetrics metrics, ILogger<OrderService_> logger)
    {
        _payments = payments;
        _metrics = metrics;
        _logger = logger;
    }

    public async Task<PlaceOrderResponse> PlaceOrderAsync(PlaceOrderRequest request, string? failureMode, CancellationToken ct)
    {
        var orderId = Guid.NewGuid().ToString("N");
        _logger.LogInformation("Placing order {OrderId} for {Customer} amount {Amount} {Currency}",
            orderId, request.CustomerId, request.Amount, request.Currency);

        var paymentRequest = new PaymentRequest(orderId, request.Amount, request.Currency);

        try
        {
            var payment = await _payments.ProcessPaymentAsync(paymentRequest, failureMode, ct);

            if (payment is null)
            {
                // Pipeline returned the fallback's 503 -> degraded path.
                return Degraded(orderId, request, "Payment service is degraded - order queued for later processing.");
            }

            return new PlaceOrderResponse(
                OrderId: orderId,
                Status: "Confirmed",
                TransactionId: payment.TransactionId,
                Amount: request.Amount,
                Currency: request.Currency,
                DegradedResponse: false,
                Message: null);
        }
        catch (Exception ex)
        {
            // Defensive net: if something escapes the pipeline, still degrade gracefully.
            _logger.LogError(ex, "Unexpected error placing order {OrderId}", orderId);
            return Degraded(orderId, request, "Unexpected error - order queued for later processing.");
        }
    }

    private PlaceOrderResponse Degraded(string orderId, PlaceOrderRequest request, string message)
    {
        // In production you'd enqueue to Service Bus / SQS / Kafka here so the
        // intent isn't lost. For the demo we simply log it.
        _logger.LogWarning("Order {OrderId} entering degraded path: {Message}", orderId, message);
        return new PlaceOrderResponse(
            OrderId: orderId,
            Status: "Queued",
            TransactionId: null,
            Amount: request.Amount,
            Currency: request.Currency,
            DegradedResponse: true,
            Message: message);
    }
}
