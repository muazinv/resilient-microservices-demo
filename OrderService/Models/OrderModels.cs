namespace OrderService.Models;

/// <summary>The request POSTed to <c>/api/orders</c>.</summary>
public record PlaceOrderRequest(string CustomerId, decimal Amount, string Currency = "USD");

/// <summary>The response returned by the orchestrator after attempting payment.</summary>
public record PlaceOrderResponse(
    string OrderId,
    string Status,
    string? TransactionId,
    decimal Amount,
    string Currency,
    bool DegradedResponse,
    string? Message);

/// <summary>Payment request sent to PaymentService.</summary>
public record PaymentRequest(string OrderId, decimal Amount, string Currency);

/// <summary>Payment response received from PaymentService.</summary>
public record PaymentResponse(
    string OrderId,
    string TransactionId,
    decimal Amount,
    string Currency,
    string Status,
    DateTimeOffset ProcessedAt);
