using System.Collections.Concurrent;
using Polly.CircuitBreaker;

namespace OrderService.Observability;

/// <summary>
/// In-memory metrics sink for the demo's <c>/metrics/breaker</c> endpoint.
/// In production you would emit these as OpenTelemetry counters/gauges and
/// scrape via Prometheus / forward to Application Insights, etc.
/// </summary>
public sealed class CircuitBreakerMetrics
{
    private long _totalCalls;
    private long _successfulCalls;
    private long _failedCalls;
    private long _retries;
    private long _timeouts;
    private long _fallbacks;
    private long _shortCircuited;
    private long _bulkheadRejections;
    private long _breakerOpened;
    private long _breakerClosed;
    private long _breakerHalfOpened;

    private readonly ConcurrentQueue<StateTransition> _transitions = new();
    private const int MaxTransitionsKept = 50;

    public CircuitState CurrentState { get; private set; } = CircuitState.Closed;
    public DateTimeOffset? LastStateChangeUtc { get; private set; }

    public void RecordCall() => Interlocked.Increment(ref _totalCalls);
    public void RecordSuccess() => Interlocked.Increment(ref _successfulCalls);
    public void RecordFailure() => Interlocked.Increment(ref _failedCalls);
    public void RecordRetry() => Interlocked.Increment(ref _retries);
    public void RecordTimeout() => Interlocked.Increment(ref _timeouts);
    public void RecordFallback() => Interlocked.Increment(ref _fallbacks);
    public void RecordShortCircuit() => Interlocked.Increment(ref _shortCircuited);
    public void RecordBulkheadRejection() => Interlocked.Increment(ref _bulkheadRejections);

    public void RecordBreakerOpened(TimeSpan breakDuration)
    {
        Interlocked.Increment(ref _breakerOpened);
        SetState(CircuitState.Open, $"break for {breakDuration.TotalSeconds:N0}s");
    }

    public void RecordBreakerClosed()
    {
        Interlocked.Increment(ref _breakerClosed);
        SetState(CircuitState.Closed, "reset");
    }

    public void RecordBreakerHalfOpened()
    {
        Interlocked.Increment(ref _breakerHalfOpened);
        SetState(CircuitState.HalfOpen, "probing");
    }

    private void SetState(CircuitState state, string reason)
    {
        CurrentState = state;
        var now = DateTimeOffset.UtcNow;
        LastStateChangeUtc = now;
        _transitions.Enqueue(new StateTransition(now, state, reason));
        while (_transitions.Count > MaxTransitionsKept && _transitions.TryDequeue(out _)) { }
    }

    public object Snapshot() => new
    {
        state = CurrentState.ToString(),
        lastStateChangeUtc = LastStateChangeUtc,
        counters = new
        {
            totalCalls = Interlocked.Read(ref _totalCalls),
            successfulCalls = Interlocked.Read(ref _successfulCalls),
            failedCalls = Interlocked.Read(ref _failedCalls),
            retries = Interlocked.Read(ref _retries),
            timeouts = Interlocked.Read(ref _timeouts),
            fallbacks = Interlocked.Read(ref _fallbacks),
            shortCircuited = Interlocked.Read(ref _shortCircuited),
            bulkheadRejections = Interlocked.Read(ref _bulkheadRejections),
            breakerOpened = Interlocked.Read(ref _breakerOpened),
            breakerHalfOpened = Interlocked.Read(ref _breakerHalfOpened),
            breakerClosed = Interlocked.Read(ref _breakerClosed)
        },
        recentTransitions = _transitions.ToArray()
    };

    public record StateTransition(DateTimeOffset TimestampUtc, CircuitState State, string Reason);
}
