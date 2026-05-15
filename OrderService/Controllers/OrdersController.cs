using Microsoft.AspNetCore.Mvc;
using OrderService.Models;
using OrderService.Observability;
using OrderService.Services;

namespace OrderService.Controllers;

/// <summary>
/// Demo endpoints that exercise the resilience pipeline against PaymentService.
/// Use Swagger to trigger different chaos modes via the <c>failureMode</c> query parameter.
/// </summary>
[ApiController]
[Route("api/orders")]
public class OrdersController : ControllerBase
{
    private readonly OrderService_ _orders;
    private readonly ILogger<OrdersController> _logger;

    public OrdersController(OrderService_ orders, ILogger<OrdersController> logger)
    {
        _orders = orders;
        _logger = logger;
    }

    /// <summary>
    /// Place a single order. <c>failureMode</c> values:
    /// <c>success | transient | persistent | slow | random</c>.
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<PlaceOrderResponse>> Place(
        [FromBody] PlaceOrderRequest request,
        [FromQuery] string? failureMode,
        CancellationToken ct)
    {
        var response = await _orders.PlaceOrderAsync(request, failureMode, ct);
        return response.DegradedResponse ? Accepted(response) : Ok(response);
    }

    /// <summary>
    /// Fire a burst of N orders concurrently. Useful to drive the breaker open:
    /// e.g. <c>POST /api/orders/burst?count=20&amp;failureMode=persistent</c>.
    /// </summary>
    [HttpPost("burst")]
    public async Task<IActionResult> Burst(
        [FromQuery] int count = 20,
        [FromQuery] string? failureMode = "transient",
        CancellationToken ct = default)
    {
        if (count is < 1 or > 200) return BadRequest("count must be between 1 and 200");

        var tasks = Enumerable.Range(0, count).Select(i =>
            _orders.PlaceOrderAsync(new PlaceOrderRequest($"cust-{i}", 9.99m), failureMode, ct));
        var results = await Task.WhenAll(tasks);

        return Ok(new
        {
            total = results.Length,
            confirmed = results.Count(r => !r.DegradedResponse),
            degraded = results.Count(r => r.DegradedResponse)
        });
    }
}

/// <summary>Exposes the in-memory circuit-breaker metrics for the dashboard.</summary>
[ApiController]
[Route("metrics")]
public class MetricsController : ControllerBase
{
    private readonly CircuitBreakerMetrics _metrics;

    public MetricsController(CircuitBreakerMetrics metrics) => _metrics = metrics;

    /// <summary>GET <c>/metrics/breaker</c> - current state, counters, recent transitions.</summary>
    [HttpGet("breaker")]
    public IActionResult Breaker() => Ok(_metrics.Snapshot());
}
