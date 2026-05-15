namespace OrderService.Configuration;

/// <summary>
/// Strongly-typed config for the resilience pipeline that wraps calls to PaymentService.
/// Bound from the <c>Resilience:PaymentService</c> configuration section so each
/// downstream service can have its own tuned thresholds (conservative vs aggressive).
/// </summary>
public sealed class ResilienceOptions
{
    public const string SectionName = "Resilience:PaymentService";

    public TimeoutOptions Timeout { get; set; } = new();
    public RetryOptions Retry { get; set; } = new();
    public CircuitBreakerOptions CircuitBreaker { get; set; } = new();
    public BulkheadOptions Bulkhead { get; set; } = new();
}

public sealed class TimeoutOptions
{
    /// <summary>Per-attempt timeout. Each retry gets its own fresh timeout budget.</summary>
    public int PerAttemptSeconds { get; set; } = 5;
}

public sealed class RetryOptions
{
    /// <summary>Max number of *additional* retries after the first attempt.</summary>
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>Base delay for exponential backoff (delay = Base * 2^attempt + jitter).</summary>
    public int BaseDelayMilliseconds { get; set; } = 200;

    /// <summary>Whether to add jitter. Recommended ON to avoid the thundering herd.</summary>
    public bool UseJitter { get; set; } = true;
}

public sealed class CircuitBreakerOptions
{
    /// <summary>Failure ratio that trips the breaker (0.0 - 1.0). 0.4 = 40%.</summary>
    public double FailureRatio { get; set; } = 0.4;

    /// <summary>Sliding window over which the failure ratio is evaluated.</summary>
    public int SamplingDurationSeconds { get; set; } = 10;

    /// <summary>Minimum number of calls within the sampling window before the breaker may trip.</summary>
    public int MinimumThroughput { get; set; } = 10;

    /// <summary>How long the breaker stays Open before a single probe is allowed (Half-Open).</summary>
    public int BreakDurationSeconds { get; set; } = 30;
}

public sealed class BulkheadOptions
{
    /// <summary>Max concurrent in-flight calls. Excess calls go to queue or are rejected.</summary>
    public int MaxConcurrency { get; set; } = 20;

    /// <summary>Max number of calls queued while waiting for a permit.</summary>
    public int MaxQueue { get; set; } = 10;
}
