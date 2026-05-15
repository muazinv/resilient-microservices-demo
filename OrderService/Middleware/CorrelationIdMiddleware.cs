namespace OrderService.Middleware;

/// <summary>
/// Reads or generates an <c>X-Correlation-Id</c> for every inbound request,
/// places it on an <see cref="AsyncLocal{T}"/> so the typed HttpClient handler
/// can propagate it to PaymentService, and exposes it on the response.
/// </summary>
public sealed class CorrelationIdMiddleware
{
    public const string HeaderName = "X-Correlation-Id";
    private static readonly AsyncLocal<string?> _current = new();

    /// <summary>Current correlation id for the in-flight request (or null if outside one).</summary>
    public static string? Current => _current.Value;

    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationIdMiddleware> _logger;

    public CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = context.Request.Headers[HeaderName].FirstOrDefault()
            ?? Guid.NewGuid().ToString("N");

        _current.Value = correlationId;
        context.Response.Headers[HeaderName] = correlationId;

        using (_logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
        {
            await _next(context);
        }
    }
}

/// <summary>
/// Outbound <see cref="DelegatingHandler"/> that forwards the ambient correlation id
/// to the downstream PaymentService. This is what makes end-to-end log stitching work.
/// </summary>
public sealed class CorrelationIdPropagationHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var cid = CorrelationIdMiddleware.Current ?? Guid.NewGuid().ToString("N");
        if (!request.Headers.Contains(CorrelationIdMiddleware.HeaderName))
        {
            request.Headers.Add(CorrelationIdMiddleware.HeaderName, cid);
        }
        return base.SendAsync(request, ct);
    }
}
