using System.Net;
using OrderService.Configuration;
using OrderService.Observability;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Timeout;

namespace OrderService.Resilience;

/// <summary>
/// Builds the Polly v8 <see cref="ResiliencePipeline{HttpResponseMessage}"/> used by
/// the typed <c>PaymentApiClient</c>.
///
/// IMPORTANT: Strategies added with <c>AddXxx</c> execute in the order they are added,
/// from OUTER to INNER. We want:
///
///   Fallback  (outermost, catches anything bubbling up incl. open-circuit)
///     -> Bulkhead (limit concurrency BEFORE hitting the breaker / network)
///        -> CircuitBreaker (decides if we even attempt the call right now)
///           -> Retry (re-attempts transient failures from inner Timeout)
///              -> Timeout (innermost, bounds a SINGLE attempt)
///
/// So the order we Add them below is exactly that.
/// </summary>
public static class PaymentResiliencePipelineFactory
{
    public const string PipelineKey = "PaymentService-Pipeline";

    public static ResiliencePipeline<HttpResponseMessage> Build(
        ResilienceOptions options,
        ILogger logger,
        CircuitBreakerMetrics metrics)
    {
        var builder = new ResiliencePipelineBuilder<HttpResponseMessage>();

        // ──────────────────────────────────────────────────────────────────
        // 1) FALLBACK (outermost). Triggers when:
        //    - Circuit is Open (BrokenCircuitException short-circuits the call)
        //    - All retries are exhausted
        //    - Bulkhead rejects (RateLimiterRejectedException)
        // Returns a synthesized 503 carrying a degraded payload so the
        // controller can return a graceful "we queued your order" response.
        // ──────────────────────────────────────────────────────────────────
        builder.AddFallback(new Polly.Fallback.FallbackStrategyOptions<HttpResponseMessage>
        {
            ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                .Handle<BrokenCircuitException>()
                .Handle<IsolatedCircuitException>()
                .Handle<TimeoutRejectedException>()
                .Handle<HttpRequestException>()
                .Handle<Polly.RateLimiting.RateLimiterRejectedException>()
                .HandleResult(r => !r.IsSuccessStatusCode),
            FallbackAction = args =>
            {
                metrics.RecordFallback();
                var reason = args.Outcome.Exception?.GetType().Name
                             ?? $"HTTP {(int?)args.Outcome.Result?.StatusCode}";
                logger.LogWarning("[Fallback] Returning degraded response. Reason: {Reason}", reason);

                var msg = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    ReasonPhrase = "Degraded (fallback)",
                    Content = new StringContent("{\"degraded\":true}", System.Text.Encoding.UTF8, "application/json")
                };
                return Outcome.FromResultAsValueTask(msg);
            },
            OnFallback = args =>
            {
                logger.LogWarning("[Fallback] Triggered. Outcome={Outcome}",
                    args.Outcome.Exception?.Message ?? args.Outcome.Result?.StatusCode.ToString());
                return ValueTask.CompletedTask;
            }
        });

        // ──────────────────────────────────────────────────────────────────
        // 2) BULKHEAD (concurrency limit). Polly v8 uses RateLimiter.
        //    Caps concurrent in-flight calls so a slow downstream service
        //    cannot exhaust this service's threads / sockets.
        // ──────────────────────────────────────────────────────────────────
        builder.AddConcurrencyLimiter(new System.Threading.RateLimiting.ConcurrencyLimiterOptions
        {
            PermitLimit = options.Bulkhead.MaxConcurrency,
            QueueLimit = options.Bulkhead.MaxQueue,
            QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst
        });

        // ──────────────────────────────────────────────────────────────────
        // 3) CIRCUIT BREAKER (the star of the show).
        //    Sliding window counts successes vs failures. If the failure
        //    *ratio* in the window exceeds the threshold AND we have at
        //    least MinimumThroughput calls, the breaker trips Open and
        //    short-circuits subsequent calls for BreakDuration. After that,
        //    Polly puts it Half-Open: a single probe call is permitted.
        //    Success -> Closed. Failure -> Open again.
        // ──────────────────────────────────────────────────────────────────
        builder.AddCircuitBreaker(new CircuitBreakerStrategyOptions<HttpResponseMessage>
        {
            FailureRatio = options.CircuitBreaker.FailureRatio,
            SamplingDuration = TimeSpan.FromSeconds(options.CircuitBreaker.SamplingDurationSeconds),
            MinimumThroughput = options.CircuitBreaker.MinimumThroughput,
            BreakDuration = TimeSpan.FromSeconds(options.CircuitBreaker.BreakDurationSeconds),
            ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                .Handle<HttpRequestException>()
                .Handle<TimeoutRejectedException>()
                .HandleResult(r => (int)r.StatusCode >= 500),
            OnOpened = args =>
            {
                metrics.RecordBreakerOpened(args.BreakDuration);
                logger.LogError(
                    "[CB:OPEN] Breaker opened for {Duration}s after failure. LastOutcome={Outcome}",
                    args.BreakDuration.TotalSeconds,
                    args.Outcome.Exception?.Message ?? args.Outcome.Result?.StatusCode.ToString());
                return ValueTask.CompletedTask;
            },
            OnClosed = args =>
            {
                metrics.RecordBreakerClosed();
                logger.LogInformation("[CB:CLOSED] Breaker reset to Closed - downstream healthy again.");
                return ValueTask.CompletedTask;
            },
            OnHalfOpened = args =>
            {
                metrics.RecordBreakerHalfOpened();
                logger.LogWarning("[CB:HALF-OPEN] Breaker is probing - one trial call will be allowed through.");
                return ValueTask.CompletedTask;
            }
        });

        // ──────────────────────────────────────────────────────────────────
        // 4) RETRY with exponential backoff + jitter.
        //    Jitter spreads retries across clients to prevent the
        //    "thundering herd" stampede when a downstream recovers.
        //    Polly v8 builds in decorrelated jitter when UseJitter = true.
        // ──────────────────────────────────────────────────────────────────
        builder.AddRetry(new RetryStrategyOptions<HttpResponseMessage>
        {
            MaxRetryAttempts = options.Retry.MaxRetryAttempts,
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = options.Retry.UseJitter,
            Delay = TimeSpan.FromMilliseconds(options.Retry.BaseDelayMilliseconds),
            ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                .Handle<HttpRequestException>()
                .Handle<TimeoutRejectedException>()
                .HandleResult(r => (int)r.StatusCode >= 500 || r.StatusCode == HttpStatusCode.RequestTimeout),
            OnRetry = args =>
            {
                metrics.RecordRetry();
                logger.LogWarning(
                    "[Retry] Attempt {Attempt} after {Delay}ms. Reason={Reason}",
                    args.AttemptNumber + 1,
                    args.RetryDelay.TotalMilliseconds,
                    args.Outcome.Exception?.Message ?? args.Outcome.Result?.StatusCode.ToString());
                return ValueTask.CompletedTask;
            }
        });

        // ──────────────────────────────────────────────────────────────────
        // 5) TIMEOUT (innermost). Bounds a SINGLE attempt. If exceeded, a
        //    TimeoutRejectedException is raised. Retry sees it and tries again
        //    (with backoff). CircuitBreaker counts it as a failure.
        // ──────────────────────────────────────────────────────────────────
        builder.AddTimeout(new TimeoutStrategyOptions
        {
            Timeout = TimeSpan.FromSeconds(options.Timeout.PerAttemptSeconds),
            OnTimeout = args =>
            {
                metrics.RecordTimeout();
                logger.LogWarning("[Timeout] Attempt timed out after {Timeout}s", args.Timeout.TotalSeconds);
                return ValueTask.CompletedTask;
            }
        });

        return builder.Build();
    }
}
