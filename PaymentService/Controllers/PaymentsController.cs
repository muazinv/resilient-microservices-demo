using Microsoft.AspNetCore.Mvc;
using PaymentService.Models;

namespace PaymentService.Controllers;

/// <summary>
/// PaymentsController is the chaos-engineering surface of this demo.
/// It accepts a <c>failureMode</c> via query string or <c>X-Failure-Mode</c>
/// header so callers (or Swagger) can drive a specific failure pattern.
///
/// Supported modes:
/// <list type="bullet">
///   <item><term>success</term><description>always returns 200 OK</description></item>
///   <item><term>transient</term><description>~50% chance of 503 ServiceUnavailable</description></item>
///   <item><term>persistent</term><description>always returns 500</description></item>
///   <item><term>slow</term><description>sleeps 8s (longer than OrderService's 5s timeout)</description></item>
///   <item><term>random</term><description>randomly picks one of the above each call</description></item>
/// </list>
/// </summary>
[ApiController]
[Route("api/payments")]
public class PaymentsController : ControllerBase
{
    private static readonly string[] RandomModes = { "success", "transient", "persistent", "slow" };
    private readonly ILogger<PaymentsController> _logger;

    public PaymentsController(ILogger<PaymentsController> logger)
    {
        _logger = logger;
    }

    /// <summary>Processes a payment, optionally injecting a failure mode for chaos testing.</summary>
    [HttpPost("process")]
    [ProducesResponseType(typeof(PaymentResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Process(
        [FromBody] PaymentRequest request,
        [FromQuery] string? failureMode,
        [FromHeader(Name = "X-Failure-Mode")] string? failureModeHeader,
        CancellationToken ct)
    {
        var mode = (failureMode ?? failureModeHeader ?? "success").ToLowerInvariant();

        if (mode == "random")
        {
            mode = RandomModes[Random.Shared.Next(RandomModes.Length)];
            _logger.LogInformation("Random failure mode resolved to '{Mode}' for order {OrderId}", mode, request.OrderId);
        }

        _logger.LogInformation("Processing payment for order {OrderId} amount {Amount} {Currency} (mode={Mode})",
            request.OrderId, request.Amount, request.Currency, mode);

        switch (mode)
        {
            case "transient":
                // ~50% chance of failing. Perfect for driving the failure ratio
                // of the circuit breaker without permanently breaking it.
                if (Random.Shared.NextDouble() < 0.5)
                {
                    _logger.LogWarning("Transient failure injected for order {OrderId}", request.OrderId);
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Transient outage (injected)" });
                }
                break;

            case "persistent":
                _logger.LogError("Persistent failure injected for order {OrderId}", request.OrderId);
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = "Persistent outage (injected)" });

            case "slow":
                // Longer than OrderService's 5s timeout strategy so that the
                // request bubbles up as a TimeoutRejectedException -> retry -> break.
                _logger.LogWarning("Slow response injected (8s) for order {OrderId}", request.OrderId);
                await Task.Delay(TimeSpan.FromSeconds(8), ct);
                break;

            case "success":
            default:
                break;
        }

        var response = new PaymentResponse(
            OrderId: request.OrderId,
            TransactionId: Guid.NewGuid().ToString("N"),
            Amount: request.Amount,
            Currency: request.Currency,
            Status: "Approved",
            ProcessedAt: DateTimeOffset.UtcNow);

        return Ok(response);
    }
}
