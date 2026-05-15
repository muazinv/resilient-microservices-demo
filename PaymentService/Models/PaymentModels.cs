namespace PaymentService.Models;

/// <summary>Payment request DTO sent by OrderService.</summary>
public record PaymentRequest(string OrderId, decimal Amount, string Currency = "USD");

/// <summary>Successful payment response returned to OrderService.</summary>
public record PaymentResponse(
    string OrderId,
    string TransactionId,
    decimal Amount,
    string Currency,
    string Status,
    DateTimeOffset ProcessedAt);
