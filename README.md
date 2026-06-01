# Resilience .NET App

A heavily-commented, **production-grade educational** .NET 8 solution that teaches the
**Circuit Breaker pattern** end-to-end using **Polly v8 Resilience Pipelines**,
`IHttpClientFactory`, `OpenTelemetry`, correlation IDs, health checks and Docker.

> **Scenario in one sentence:** an e-commerce **OrderService** must call a flaky
> **PaymentService** to confirm an order. We want OrderService to keep working
> *gracefully* even when PaymentService is broken, slow, or overloaded.

---

## Table of contents

1. [Why does a circuit breaker even exist?](#1-why-does-a-circuit-breaker-even-exist)
2. [The end-to-end request flow](#2-the-end-to-end-request-flow)
3. [Walkthrough of the architecture diagram](#3-walkthrough-of-the-architecture-diagram)
4. [The three breaker states, explained slowly](#4-the-three-breaker-states-explained-slowly)
5. [How to run it](#5-how-to-run-it)
6. [Step-by-step: drive the breaker through every state](#6-step-by-step-drive-the-breaker-through-every-state)
7. [Production best practices](#7-production-best-practices)
8. [Common mistakes & anti-patterns](#8-common-mistakes--anti-patterns)
9. [Tradeoffs](#9-tradeoffs)
10. [Suggested experiments](#10-suggested-experiments)
11. [Appendix — Lesson-by-lesson code walkthrough](#11-appendix--lesson-by-lesson-code-walkthrough)

---

## 1. Why does a circuit breaker even exist?

Imagine OrderService is calling PaymentService 1,000 times per second. Suddenly
PaymentService starts taking 30 seconds to respond instead of 100 ms (database
deadlock, GC storm, deployment, whatever). What happens *without* a circuit
breaker?

- Each OrderService request now holds an HTTP socket open for 30 seconds.
- Threads pile up waiting for responses.
- The OrderService thread pool runs out → **OrderService also stops responding**, even for requests that have nothing to do with payments.
- Now your *whole site* is down because *one* downstream blipped. This is called a **cascading failure**.

A circuit breaker prevents this by *failing fast* once it notices the
downstream is unhealthy. Instead of waiting 30 seconds for each call, it
returns an immediate "I'm not even going to try right now" response, and your
service keeps its threads free to do other work (or to return a graceful
"degraded" response to the user).

> Mental model: it works exactly like the breaker in your house's electrical
> panel. Too much current? It trips. Everything downstream goes dark
> *deliberately*, so the wiring doesn't melt. After a while you flip it back on
> and check whether the appliance is still misbehaving.

---

## 2. The end-to-end request flow

Here's what happens when a client calls `POST /api/orders`:

1. **Client** sends `POST /api/orders` to **OrderService** (port 5202).
2. `CorrelationIdMiddleware` reads `X-Correlation-Id` (or generates one) and
   stamps it on the response and on the logging scope.
3. `OrdersController.Place(...)` deserializes the request and calls
   `OrderService_.PlaceOrderAsync(...)`.
4. The orchestrator builds a `PaymentRequest` and calls `PaymentApiClient.ProcessPaymentAsync(...)`.
5. The typed HttpClient looks up the named **Polly v8 resilience pipeline**
   (`"PaymentService-Pipeline"`) from the `ResiliencePipelineProvider`.
6. The pipeline executes the actual HTTP call **wrapped** in 5 layers (Fallback,
   Bulkhead, Circuit Breaker, Retry, Timeout — see §11).
7. The `CorrelationIdPropagationHandler` adds the correlation header to the
   outbound HTTP request.
8. **PaymentService** receives `POST /api/payments/process`. Its own
   middleware reads the correlation id and pushes it on its log scope.
9. `PaymentsController.Process(...)` looks at `?failureMode=` and decides
   whether to return success, fail, sleep, etc.
10. Response bubbles back through the pipeline. Each layer inspects it:
    - Was it a 5xx? Retry layer may try again.
    - Did too many calls fail recently? Circuit Breaker may trip.
    - Did everything fail? Fallback returns a synthesized "degraded" response.
11. `OrderService_` interprets the result: success → return `Confirmed (200)`;
    fallback → return `Queued (202, degradedResponse=true)`.
12. Client gets either a confirmed order with a transaction id, or a graceful
    "we've queued your order, come back later" response. **Either way, no 500.**

That last bullet is the entire point of this demo.

---

## 3. Walkthrough of the architecture diagram

```mermaid
flowchart LR
    Client[HTTP Client / Swagger] -->|POST /api/orders| OS[OrderService :5202]
    OS -->|POST /api/payments/process| PS[PaymentService :5255]
    OS -.->|metrics| Metrics["/metrics/breaker"]
    OS -.->|health| H1["/health"]
    PS -.->|health| H2["/health"]

    subgraph Pipeline["OrderService Resilience Pipeline (outer → inner)"]
      F[Fallback] --> B[Bulkhead]
      B --> CB[Circuit Breaker]
      CB --> R[Retry + jitter]
      R --> T[Timeout]
    end
```

Reading the diagram:

- **Top row** — the runtime architecture. Two ASP.NET Core Web APIs talking
  HTTP. The dashed arrows are *observability* endpoints (not part of the
  business call).
- **`Client`** — anything that can make HTTP. We use Swagger UI in the demo,
  but it could be a browser, Postman, another service, etc.
- **`OrderService :5202`** — owns the resilience pipeline. From the *outside*
  it is just a normal Web API. From the *inside*, every outbound call to
  PaymentService is wrapped.
- **`PaymentService :5255`** — deliberately fragile. It supports
  `?failureMode=...` so we can simulate any outage we want without breaking
  anything for real.
- **`/metrics/breaker`** — a tiny in-memory dashboard showing the breaker's
  current state and historical counters. In production you'd ship these to
  Prometheus / App Insights instead of polling JSON.
- **`/health`** — used by Docker Compose / Kubernetes to know whether to
  route traffic to the container.
- **The `Pipeline` subgraph** — the conceptual layering of resilience
  strategies. **Outer wraps inner**. A request enters from the left and tries
  to make it all the way to the actual HTTP call on the right; a response (or
  an exception) bubbles back left. Each layer decides whether to let it
  through, retry it, time it out, short-circuit it, or replace it with a
  fallback. §11 explains every layer with the actual code.

---

## 4. The three breaker states, explained slowly

```mermaid
stateDiagram-v2
    [*] --> Closed
    Closed --> Open : failure ratio ≥ 40%\nover sampling window\n(min 10 calls)
    Open --> HalfOpen : after BreakDuration (30s)
    HalfOpen --> Closed : probe call succeeds
    HalfOpen --> Open : probe call fails
```

A circuit breaker is a *small state machine* that lives in memory and watches
calls. There are exactly three states. Let's walk through each one as if you
were the breaker.

### Closed (everything is fine — calls flow through)

- "Closed" is the normal, healthy state. The circuit is **closed** in the
  electrical sense: current flows, calls happen.
- Every call's outcome (success or failure) is recorded in a **sliding window**
  of the last `SamplingDurationSeconds` (10 s in our default config).
- After every call I check two conditions:
  1. Have I seen at least `MinimumThroughput` calls in the window? (10 by default)
  2. If yes — is the *failure ratio* over `FailureRatio`? (40% by default)
- If both are true, I trip to **Open**.
- The minimum-throughput rule is critical: it prevents you from tripping after
  a single bad call when traffic is low (1 failure out of 1 = 100% — but
  meaningless).

> Concrete example: in a 10-second window I see 12 calls. 5 of them failed.
> 5/12 = 41.7% > 40%, and 12 ≥ 10. **Trip!**

### Open (downstream is unhealthy — fail fast)

- Now I refuse to forward *any* call. Every attempt is rejected immediately
  with a `BrokenCircuitException`. **No HTTP request is even sent.**
- This is the whole magic: the caller's threads are freed up *immediately*
  instead of waiting for slow timeouts. The downstream gets *zero* extra load
  (it's struggling — let it recover).
- I stay Open for `BreakDurationSeconds` (30 s by default).
- All calls that get rejected here are counted as "short-circuited". From the
  *caller's* perspective they look like failures, but they didn't cost anything
  on the network.

> Concrete example: 200 requests come in over the next 30s. The breaker is
> Open. None of them touch PaymentService. All 200 either flow into the
> Fallback (graceful "queued" response) or bubble up as exceptions to the
> caller — your choice.

### Half-Open (let's tentatively check if downstream recovered)

- After the break duration expires, I move to **Half-Open**.
- I let through *exactly one* trial call — a "probe".
- All other concurrent calls are still rejected (or queued, depending on
  Polly's internals — but conceptually: only one probe).
- Possibilities:
  - **Probe succeeds** → I move back to **Closed**, traffic flows normally,
    the sliding window starts counting fresh.
  - **Probe fails** → I move *straight back to* **Open** for another full
    `BreakDurationSeconds`. I don't give it five chances. One probe.
- This is the *graceful self-healing* part. The breaker never needs human
  intervention to come back; but it also never floods a recovering downstream.

> Watch the logs in this demo. You will see, in order:
> `[CB:OPEN]` → (30 s pause) → `[CB:HALF-OPEN]` → `[CB:CLOSED]` *or*
> `[CB:OPEN]` again.

### Why not just count failures (instead of a ratio)?

Counting raw failures sounds simpler but it's bad. Imagine a service that
normally gets 10,000 requests/sec with a 0.5% baseline error rate. That's 50
errors/sec at perfect health. If your breaker trips after "5 failures" it will
trip every 100 ms forever. A **ratio with a minimum throughput** is robust to
both low- and high-traffic scenarios.

---

## 5. How to run it

### Option A — two terminals, no Docker

```powershell
# Terminal 1 (PaymentService)
cd PaymentService
dotnet run
# listens on http://localhost:5255

# Terminal 2 (OrderService)
cd OrderService
dotnet run
# listens on http://localhost:5202
```

Open Swagger:

- OrderService → <http://localhost:5202/swagger>
- PaymentService → <http://localhost:5255/swagger>

### Option B — Docker Compose

```powershell
docker compose up --build
```

Same URLs (`5202` and `5255`) work from your host. Inside Docker, OrderService
calls PaymentService via the service-name DNS (`http://paymentservice:8080`)
because of the env var override in `docker-compose.yml`.

### Make a real call

```http
POST http://localhost:5202/api/orders?failureMode=success
Content-Type: application/json

{ "customerId": "alice", "amount": 49.99 }
```

Response:

```json
{
  "orderId": "8b1c…",
  "status": "Confirmed",
  "transactionId": "f3…",
  "amount": 49.99,
  "currency": "USD",
  "degradedResponse": false,
  "message": null
}
```

---

## 6. Step-by-step: drive the breaker through every state

This is the experiment that makes the whole pattern click. Follow it
sequentially.

### Step 1 — confirm Closed (healthy)

1. `POST /api/orders?failureMode=success` a few times.
2. `GET /metrics/breaker` → `state: "Closed"`, `successfulCalls > 0`, no
   transitions yet.

### Step 2 — drive it to Open (cascading failure simulation)

1. `POST /api/orders/burst?count=20&failureMode=persistent`.
2. Watch OrderService logs. You'll see, in roughly this order:
   - `[Retry] Attempt 2 after 250ms. Reason=InternalServerError`
   - several more retries
   - `[CB:OPEN] Breaker opened for 15s after failure.`
   - `[Fallback] Triggered. Outcome=BrokenCircuitException` (now firing for every subsequent call)
3. `GET /metrics/breaker` → `state: "Open"`, `breakerOpened: 1`, lots of
   `fallbacks` and `shortCircuited` counters.
4. Notice that **all subsequent calls are rejected in microseconds**. PaymentService
   gets zero traffic. *This is the value of the breaker.*

### Step 3 — observe Half-Open

1. Wait `BreakDurationSeconds` (15 s in Development, 30 s in default).
2. Send **one** order with `?failureMode=success`.
3. Logs:
   - `[CB:HALF-OPEN] Breaker is probing - one trial call will be allowed through.`
   - then either `[CB:CLOSED] Breaker reset to Closed` (probe succeeded) or
     `[CB:OPEN] Breaker opened for 15s` (probe failed → straight back to Open).
4. `GET /metrics/breaker` shows the transition history with timestamps and reasons.

### Step 4 — recovery

1. Once Closed, fire `POST /api/orders/burst?count=20&failureMode=success`.
2. Notice: no retries, no fallbacks, all 20 succeed.
3. The system has self-healed without any human action.

### Step 5 — the slow-failure scenario

1. `POST /api/orders/burst?count=15&failureMode=slow`.
2. PaymentService sleeps 8 s — longer than the 5 s timeout.
3. You will see `[Timeout]` → `[Retry]` → eventually `[CB:OPEN]`.
4. The breaker protects PaymentService from your *retries* (which would
   otherwise pile up and make the slow service slower).

### Step 6 — bulkhead in action

1. Fire two huge bursts in parallel: `count=50` each, `failureMode=slow`.
2. After 20 are in-flight + 10 queued, additional calls are immediately
   rejected with a `RateLimiterRejectedException`, which the Fallback turns
   into a degraded 503.
3. `bulkheadRejections` in `/metrics/breaker` increases.

---

## 7. Production best practices

- **One pipeline per *downstream dependency***. Different services have
  different SLOs, latencies, and failure modes. Don't share.
- **Bulkhead before breaker.** Concurrency caps protect *your* threads/sockets;
  the breaker decides whether the call is worth attempting.
- **Make timeouts < SLAs.** Each retry has to fit inside the upstream's
  promise. If you advertise p99 < 1 s, you can't afford 4 × 5 s retries.
- **Idempotency matters.** Only retry calls that are safe to retry. POSTs need
  an idempotency key.
- **Surface degradation, don't fake successes.** Our fallback returns
  `status: "Queued"` with `degradedResponse: true` and HTTP 202 — the caller
  knows something's up.
- **Persist the intent.** A real fallback enqueues to Service Bus / SQS / Kafka
  so the work eventually happens.
- **Alarm on breaker state, not just error rate.** A breaker that flaps every
  few minutes is a louder, more actionable signal than "errors went up 2%".
- **Metrics first.** You can't tune a breaker you can't see.
- **Test the breaker in CI.** Spin up a stub downstream that always returns
  500; assert that your service returns the degraded response (not 500) and
  that the breaker counter increments.

---

## 8. Common mistakes & anti-patterns

| Anti-pattern                                                | Why it's bad                                                          |
|-------------------------------------------------------------|----------------------------------------------------------------------|
| Retry **outside** the breaker.                              | Retries reopen a half-closed breaker; defeats the breaker entirely.  |
| `HttpClient.Timeout = X` **and** Polly Timeout = Y.         | Two timeouts race; Polly can't observe HttpClient cancellation cleanly. We set `HttpClient.Timeout = Infinite` and let Polly own it. |
| Retrying non-idempotent POSTs without an idempotency key.   | Duplicate charges. Don't.                                            |
| `MinimumThroughput = 0` or `1`.                             | One unlucky call trips the breaker; useless in production.           |
| `SamplingDuration = 1 s`.                                   | Noisy; trips on micro-bursts.                                        |
| `BreakDuration` longer than the user is willing to wait.    | Customers see a long outage even after recovery.                     |
| No fallback.                                                | When the breaker opens, callers get raw 5xx — same UX as no breaker. |
| Shared singleton `HttpClient` without `IHttpClientFactory`. | Socket exhaustion / stale DNS.                                       |
| Catching `BrokenCircuitException` and returning 200 OK.     | Silent data loss. Make degradation visible (202 + flag).             |
| One global pipeline shared across all downstreams.          | A breaker tripped on Service A blocks calls to Service B.            |

---

## 9. Tradeoffs

- **Aggressive thresholds** catch issues faster but cause more false positives during normal load spikes.
- **Long `BreakDuration`** protects the downstream more, but extends the perceived outage on the client.
- **Bulkhead too small** → you start rejecting normal traffic. **Too large** → no protection.
- **Fallback returning cached/queued data** trades *freshness* for *availability* — make sure this is acceptable for the *specific* operation. (Showing a stale price might be fine; processing a stale withdrawal is not.)
- **Per-instance breakers vs distributed.** This demo uses an in-process breaker per service instance. With 50 pods, each maintains its own state. That's usually what you want (each pod can independently decide), but it does mean the *first* failures on each fresh pod aren't shared. Distributed breakers exist (Redis-backed) and are an advanced topic.

---

## 10. Suggested experiments

1. Drop `FailureRatio` to `0.1` and re-run a `transient` burst. How often does the breaker trip on *healthy* traffic?
2. Disable jitter (`UseJitter: false`) and launch two clients simultaneously — observe retries colliding.
3. Set `MinimumThroughput: 1` — one bad call trips the breaker. Watch the false positives.
4. Set `BreakDuration: 60` and `failureMode=slow`; watch how the breaker *protects PaymentService from your retries* even while it's struggling.
5. Increase the concurrency on `/api/orders/burst` past `MaxConcurrency + MaxQueue` → see bulkhead rejections.
6. Add a second downstream "InventoryService" with its **own** isolated pipeline — verify Payment failures don't impact Inventory traffic.
7. Stop PaymentService entirely (`docker compose stop paymentservice`) and watch OrderService stay responsive thanks to the breaker + fallback.

---

## 11. Appendix — Lesson-by-lesson code walkthrough

> **The conceptual sections above explain the *what* and the *why*. This
> appendix is the *how*** — the project layout, the configuration knobs, the
> quick comparison of strategies, the layer ordering rationale, and the
> actual C# code that wires it all together. Read it top-to-bottom for a
> guided tour, or jump to a specific lesson via the lesson headings.

### 📂 Where the code lives (project layout)

```
CircuitBreakerDemo.sln
├── OrderService/                    ← The CLIENT. Owns the resilience pipeline.
└── PaymentService/                  ← The DOWNSTREAM. Chaos-injection on demand.
```

#### OrderService

| File | Purpose |
|------|---------|
| [Program.cs](OrderService/Program.cs) | Composition root. Wires logging, controllers, Swagger, OpenTelemetry, health checks, and calls `AddPaymentServiceResilience`. |
| [Configuration/ResilienceOptions.cs](OrderService/Configuration/ResilienceOptions.cs) | Strongly-typed POCOs bound to the `Resilience:PaymentService` config section. Lets you tune thresholds via `appsettings.json` without code changes. |
| [Extensions/ResilienceServiceCollectionExtensions.cs](OrderService/Extensions/ResilienceServiceCollectionExtensions.cs) | One DI extension method (`AddPaymentServiceResilience`) registers the typed HttpClient + the named Polly pipeline + the correlation handler + metrics. The pattern you'd use for *every* downstream service. |
| [Resilience/PaymentResiliencePipelineFactory.cs](OrderService/Resilience/PaymentResiliencePipelineFactory.cs) | **The heart of the demo.** Builds the 5-layer Polly v8 pipeline. Every callback (`OnOpened`, `OnClosed`, `OnHalfOpened`, `OnRetry`, `OnTimeout`, `OnFallback`) is implemented and logs/metrics-instrumented. |
| [HttpClients/PaymentApiClient.cs](OrderService/HttpClients/PaymentApiClient.cs) | Typed `HttpClient` for PaymentService. Looks up the named pipeline by key and `ExecuteAsync`s the HTTP call inside it. The controller never sees Polly. |
| [Services/OrderService_.cs](OrderService/Services/OrderService_.cs) | Domain orchestrator: "Place Order → Process Payment". Knows nothing about Polly. Just calls `PaymentApiClient` and turns `null` (fallback path) into a graceful `DegradedResponse`. |
| [Controllers/OrdersController.cs](OrderService/Controllers/OrdersController.cs) | REST surface: `POST /api/orders` (single order), `POST /api/orders/burst` (drive the breaker quickly), and `GET /metrics/breaker` (JSON snapshot of state + counters + transitions). |
| [Observability/CircuitBreakerMetrics.cs](OrderService/Observability/CircuitBreakerMetrics.cs) | Singleton in-memory metrics sink. Every Polly callback bumps a counter here. Exposed via `/metrics/breaker`. |
| [Middleware/CorrelationIdMiddleware.cs](OrderService/Middleware/CorrelationIdMiddleware.cs) | Two pieces: (a) ASP.NET middleware that sets `X-Correlation-Id` on inbound requests and pushes it on the log scope; (b) `CorrelationIdPropagationHandler`, an outbound `DelegatingHandler` that forwards that header to PaymentService. End-to-end log stitching for free. |
| [Models/OrderModels.cs](OrderService/Models/OrderModels.cs) | Request/response DTOs. |
| [appsettings.json](OrderService/appsettings.json) | **Default** thresholds (production-ish: 40% / 10 calls / 30s break). |
| [appsettings.Development.json](OrderService/appsettings.Development.json) | **Aggressive** thresholds (5 calls / 15s break) so you can demo state changes on a laptop in seconds. |
| [Dockerfile](OrderService/Dockerfile) | Multi-stage build → ASP.NET runtime image on port 8080. |

#### PaymentService

| File | Purpose |
|------|---------|
| [Program.cs](PaymentService/Program.cs) | Composition root. Controllers, Swagger, health checks, correlation middleware. |
| [Controllers/PaymentsController.cs](PaymentService/Controllers/PaymentsController.cs) | The single endpoint `POST /api/payments/process`, plus the `failureMode` switch (`success | transient | persistent | slow | random`). This is the chaos-engineering knob you turn during the demo. |
| [Middleware/CorrelationIdMiddleware.cs](PaymentService/Middleware/CorrelationIdMiddleware.cs) | Receives `X-Correlation-Id` from OrderService and pushes it on the log scope so PaymentService logs are stitchable. |
| [Models/PaymentModels.cs](PaymentService/Models/PaymentModels.cs) | Request/response DTOs. |
| [Dockerfile](PaymentService/Dockerfile) | Same pattern as OrderService. |

#### Solution-level

| File | Purpose |
|------|---------|
| [docker-compose.yml](docker-compose.yml) | Brings up both services on a shared Docker network. Sets `PaymentService__BaseUrl=http://paymentservice:8080` so OrderService addresses PaymentService by container DNS instead of `localhost`. |
| [.gitignore](.gitignore) | Standard .NET / Rider / VS ignores. |
| [README.md](README.md) | This file. |

---

### 🎛️ Configuration knobs (`appsettings*.json`)

All thresholds live in `appsettings*.json` under `Resilience:PaymentService`
and are bound to `ResilienceOptions`:

```jsonc
"Resilience": {
  "PaymentService": {
    "Timeout":        { "PerAttemptSeconds": 5 },
    "Retry":          { "MaxRetryAttempts": 3, "BaseDelayMilliseconds": 200, "UseJitter": true },
    "CircuitBreaker": { "FailureRatio": 0.4, "SamplingDurationSeconds": 10,
                        "MinimumThroughput": 10, "BreakDurationSeconds": 30 },
    "Bulkhead":       { "MaxConcurrency": 20, "MaxQueue": 10 }
  }
}
```

#### What each knob does, in plain English

- **`Timeout.PerAttemptSeconds`** — single-attempt cap. Should be safely below
  your *upstream's* SLA. If your API promises 1s p99, this needs to be much smaller.
- **`Retry.MaxRetryAttempts`** — *additional* attempts after the first. `3`
  means up to 4 total. More than 3 rarely helps and hurts during outages.
- **`Retry.BaseDelayMilliseconds`** — first backoff. With exponential growth
  the next delays are roughly 200 → 400 → 800 ms (± jitter).
- **`Retry.UseJitter`** — leave **on**. See the math inside Lesson 2.
- **`CircuitBreaker.FailureRatio`** — 0.4 = 40%. Lower trips faster (more false positives), higher trips slower (more cascading risk).
- **`CircuitBreaker.SamplingDurationSeconds`** — sliding window. Too short and you trip on micro-bursts; too long and you miss real outages.
- **`CircuitBreaker.MinimumThroughput`** — the safety floor against tripping on tiny call volumes.
- **`CircuitBreaker.BreakDurationSeconds`** — how long Open lasts before Half-Open. Long enough to let downstream actually recover; short enough that your customers don't feel a long outage.
- **`Bulkhead.MaxConcurrency` / `MaxQueue`** — how many in-flight + waiting calls you'll tolerate. Sized to your hardware (sockets, threads).

#### Suggested presets

| Profile        | FailureRatio | MinThroughput | BreakDuration | Use when…                                             |
|----------------|--------------|---------------|---------------|-------------------------------------------------------|
| Aggressive     | 0.30         | 5             | 10 s          | Hot path, can tolerate occasional false positives.    |
| **Default**    | **0.40**     | **10**        | **30 s**      | Most cases.                                           |
| Conservative   | 0.60         | 30            | 60 s          | High-volume service where false trips are expensive.  |

`appsettings.Development.json` ships with the *aggressive* profile so the
breaker is easy to demo on a laptop in seconds.

---

### ⚖️ Quick comparison: Retry vs Circuit Breaker vs Fallback

People mix these up constantly. Here are concrete one-line scenarios.

**Retry — "this *one* call hit a bump, try again"**

> A network packet got dropped. The TCP retransmit took too long, your call
> got `HttpRequestException`. Retrying 200 ms later succeeds. Done.

- Time horizon: **one** logical call.
- Effort: cheap, just call again.
- Danger: if you retry a real outage you become part of the **retry storm** that prolongs it.

**Circuit Breaker — "this *downstream* is generally sick, stop calling"**

> 60% of the last 12 calls failed. Something is structurally wrong on
> PaymentService. I'm going to stop sending traffic for 30 seconds and let
> it recover.

- Time horizon: **a window of calls** (seconds-to-minutes).
- Effort: zero — calls are rejected without going to the network.
- Danger: trips too eagerly = false outage; trips too lazily = useless.

**Fallback — "I have nothing to give you, so here's a graceful Plan B"**

> The breaker is Open. Instead of returning 500 to the customer, I return
> `{ status: "Queued", message: "your order will be processed shortly" }`
> and enqueue the payment intent for a worker to retry later.

- Time horizon: **per request**.
- Effort: depends on the fallback (cached value? queued intent? default?).
- Danger: silently returning a wrong/stale answer is worse than an error. Always make degradation **visible** (we set `degradedResponse: true` and HTTP 202).

> **Rule of thumb:** Retry handles **bad luck**, Circuit Breaker handles **bad neighbours**, Fallback handles **bad days**.

---

### 🪜 Why this exact layer order?

In Polly v8, the order you `Add...` strategies to a `ResiliencePipelineBuilder`
becomes the order they wrap the call: **the first one added is the outermost**.

```
Fallback        ← outermost, last line of defence
  Bulkhead
    Circuit Breaker
      Retry
        Timeout ← innermost, wraps a single attempt
```

| Order  | Layer              | Why it must be here                                                                  |
|--------|--------------------|--------------------------------------------------------------------------------------|
| 1 (out)| Fallback           | Must catch *everything* below it, including breaker rejections and bulkhead rejections. |
| 2      | Bulkhead           | Protects *your* threads. Must be checked **before** we even ask the breaker.         |
| 3      | Circuit Breaker    | Decides whether to even attempt. Must be **outside** Retry, otherwise retries reset its state. |
| 4      | Retry              | Handles transient blips inside one logical call. Must be **outside** Timeout, so each retry gets a fresh timeout. |
| 5 (in) | Timeout            | Bounds a single HTTP attempt.                                                        |

If you swap Retry and Circuit Breaker, every retry counts as a *fresh* call
hitting the breaker — but more importantly, retries inside an Open breaker
will keep hammering and re-tripping it. **Always put the breaker outside Retry.**

---

### 📚 Common foundation (Polly v8 wiring)

All strategies are added to the same builder in
[OrderService/Resilience/PaymentResiliencePipelineFactory.cs](OrderService/Resilience/PaymentResiliencePipelineFactory.cs):

```csharp
public static class PaymentResiliencePipelineFactory
{
    public const string PipelineKey = "PaymentService-Pipeline";

    public static ResiliencePipeline<HttpResponseMessage> Build(
        ResilienceOptions options,
        ILogger logger,
        CircuitBreakerMetrics metrics)
    {
        var builder = new ResiliencePipelineBuilder<HttpResponseMessage>();
        // ... each lesson below adds ONE strategy to this builder ...
        return builder.Build();
    }
}
```

This pipeline is registered as a named pipeline in
[OrderService/Extensions/ResilienceServiceCollectionExtensions.cs](OrderService/Extensions/ResilienceServiceCollectionExtensions.cs):

```csharp
services.AddResiliencePipeline<string, HttpResponseMessage>(
    PaymentResiliencePipelineFactory.PipelineKey,
    (builder, context) =>
    {
        var sp = context.ServiceProvider;
        var opts = sp.GetRequiredService<IOptions<ResilienceOptions>>().Value;
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("PaymentResiliencePipeline");
        var metrics = sp.GetRequiredService<CircuitBreakerMetrics>();

        var src = PaymentResiliencePipelineFactory.Build(opts, logger, metrics);
        builder.AddPipeline(src);
    });
```

And the pipeline is *invoked* in
[OrderService/HttpClients/PaymentApiClient.cs](OrderService/HttpClients/PaymentApiClient.cs):

```csharp
var pipeline = _pipelineProvider
    .GetPipeline<HttpResponseMessage>(PaymentResiliencePipelineFactory.PipelineKey);

var response = await pipeline.ExecuteAsync(async token =>
{
    // 👇 The actual HTTP call. EVERY layer below wraps THIS lambda.
    return await _http.PostAsJsonAsync(url, request, token);
}, ct);
```

Every lesson below follows the same five-part shape:

> 🎯 **Goal** → 📁 **Where the code lives** → 📜 **The actual code** → 🔄 **How it executes** → 🧪 **How to see it run**

---

### 🕐 Lesson 1 — TIMEOUT (innermost)

#### 🎯 Goal
"Never let **one** HTTP attempt exceed N seconds."

#### 📁 Where the code lives
- Strategy: [PaymentResiliencePipelineFactory.cs](OrderService/Resilience/PaymentResiliencePipelineFactory.cs)
- Config POCO: [ResilienceOptions.cs](OrderService/Configuration/ResilienceOptions.cs) → `TimeoutOptions`
- Config values: [appsettings.json](OrderService/appsettings.json) (see *Configuration knobs* above)

#### 📜 The actual code

**Adding the strategy:**

```csharp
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
```

**Disabling HttpClient's own timeout** (so Polly is the *only* timeout authority):

```csharp
services.AddHttpClient<PaymentApiClient>("payments", client =>
{
    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = Timeout.InfiniteTimeSpan; // ← Polly owns the timeout, not HttpClient
    client.DefaultRequestHeaders.Add("Accept", "application/json");
});
```

#### 🔄 How it executes
1. Retry calls into the Timeout layer.
2. Timeout creates a 5-second `CancellationTokenSource`.
3. Timeout invokes the inner lambda (the HTTP call).
4. If the response returns in time → bubbles back up unchanged.
5. If 5 s elapses → cancels the token (aborting the HTTP call) and throws `TimeoutRejectedException`.
6. That exception bubbles up to **Retry**, which decides whether to attempt again.

#### 🧪 See it run
```http
POST http://localhost:5202/api/orders?failureMode=slow
```
PaymentService sleeps 8 s — longer than the 5 s budget. Console output:
```
[Timeout] Attempt timed out after 5s
[Retry] Attempt 2 after 200ms. Reason=Timeout
```

---

### 🔁 Lesson 2 — RETRY

#### 🎯 Goal
"If the call fails with something *transient* (network blip, 5xx, timeout), try again — but wait progressively longer, with jitter, so we don't make things worse."

#### 📁 Where the code lives
- Strategy: [PaymentResiliencePipelineFactory.cs](OrderService/Resilience/PaymentResiliencePipelineFactory.cs)
- Config POCO: [ResilienceOptions.cs](OrderService/Configuration/ResilienceOptions.cs) → `RetryOptions`
- Config values: [appsettings.json](OrderService/appsettings.json) (see *Configuration knobs* above)

#### 📜 The actual code

**Adding the strategy:**

```csharp
builder.AddRetry(new RetryStrategyOptions<HttpResponseMessage>
{
    MaxRetryAttempts = options.Retry.MaxRetryAttempts,            // 3
    BackoffType = DelayBackoffType.Exponential,                   // 200ms → 400ms → 800ms
    UseJitter = options.Retry.UseJitter,                          // randomise to avoid herds
    Delay = TimeSpan.FromMilliseconds(options.Retry.BaseDelayMilliseconds),

    // 👇 Which outcomes are considered "retryable"?
    ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
        .Handle<HttpRequestException>()              // network errors
        .Handle<TimeoutRejectedException>()          // came from the inner Timeout layer
        .HandleResult(r => (int)r.StatusCode >= 500  // server errors
                          || r.StatusCode == HttpStatusCode.RequestTimeout),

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
```

#### 🔍 What each line does

| Line | Role |
|------|------|
| `MaxRetryAttempts = 3` | Up to **4 total** attempts (1 original + 3 retries). |
| `BackoffType = Exponential` | Delays double each time — 200 ms → 400 ms → 800 ms. |
| `UseJitter = true` | Polly adds randomness, so two clients won't retry at the same instant. |
| `Delay = 200ms` | The base of the exponential growth. |
| `.Handle<HttpRequestException>()` | Network-level errors (DNS, socket reset). |
| `.Handle<TimeoutRejectedException>()` | Anything the inner Timeout layer killed. |
| `.HandleResult(r => ≥500)` | Retry on HTTP 500/502/503/504. **Never** retries 4xx. |
| `OnRetry` | Fires before each retry sleep; we log and bump a counter. |

#### 📐 The math: exponential backoff & jitter

**Exponential backoff** means each retry waits longer than the previous one,
roughly doubling each time:

$$
\text{delay}_n = \text{base} \cdot 2^{n}
$$

For `base = 200 ms` you'd get 200 → 400 → 800 → 1600 ms. The idea is to *give
the downstream more time to recover* before each retry.

**The thundering herd problem:** if 1,000 clients all fail at the same instant
and all use *pure* exponential backoff, they all retry at the same instants
too — 200 ms later, 400 ms later, 800 ms later — slamming the recovering
service with another 1,000-request spike each time.

**Jitter** fixes this by randomising each client's delay:

$$
\text{delay}_n = \text{base} \cdot 2^{n} \;\pm\; \text{random}(0, \text{base} \cdot 2^{n})
$$

Now those 1,000 clients spread their retries across the window. The
downstream sees a smooth ramp, not a series of spikes. Polly v8 enables
*decorrelated* jitter when `UseJitter = true`. **Always leave it on.**

#### 🔄 How it executes (timeline)

Suppose the first 3 attempts all return HTTP 500:

```
t=0     attempt 1   →  500
        Retry sees 500 → matches ShouldHandle → sleeps ~200ms (+ jitter)
        🔔 OnRetry fires: "[Retry] Attempt 2 after 218ms. Reason=InternalServerError"
t=0.22  attempt 2   →  500
        sleep ~400ms
t=0.62  attempt 3   →  500
        sleep ~800ms
t=1.43  attempt 4   →  500
        Retry budget exhausted → throws the last failure UP to Circuit Breaker
```

#### 🧪 See it run
```http
POST http://localhost:5202/api/orders?failureMode=persistent
```
PaymentService always returns 500. You'll see exactly four log lines `[Retry] Attempt 2/3/4...`.

#### 💡 Key insight
Retry doesn't *eliminate* failures — it converts **brief failures into a longer wait that may succeed**. If the downstream is *persistently* broken, Retry alone is harmful (you keep hammering). That's why we layer the Circuit Breaker on top.

---

### ⚡ Lesson 3 — CIRCUIT BREAKER

#### 🎯 Goal
"Stop calling a downstream that is *generally* unhealthy, so it can recover and so we don't burn our own threads."

#### 📁 Where the code lives
- Strategy: [PaymentResiliencePipelineFactory.cs](OrderService/Resilience/PaymentResiliencePipelineFactory.cs)
- Config POCO: [ResilienceOptions.cs](OrderService/Configuration/ResilienceOptions.cs) → `CircuitBreakerOptions`
- Config values: [appsettings.json](OrderService/appsettings.json) (see *Configuration knobs* above)
- Metrics callbacks: [CircuitBreakerMetrics.cs](OrderService/Observability/CircuitBreakerMetrics.cs)
- State machine theory: see §4 above.

#### 📜 The actual code

**Adding the strategy:**

```csharp
builder.AddCircuitBreaker(new CircuitBreakerStrategyOptions<HttpResponseMessage>
{
    FailureRatio       = options.CircuitBreaker.FailureRatio,
    SamplingDuration   = TimeSpan.FromSeconds(options.CircuitBreaker.SamplingDurationSeconds),
    MinimumThroughput  = options.CircuitBreaker.MinimumThroughput,
    BreakDuration      = TimeSpan.FromSeconds(options.CircuitBreaker.BreakDurationSeconds),

    ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
        .Handle<HttpRequestException>()
        .Handle<TimeoutRejectedException>()
        .HandleResult(r => (int)r.StatusCode >= 500),

    // 🚨 STATE TRANSITION CALLBACKS — only place state changes are observable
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
```

**The metrics sink that stores live state:**

```csharp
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
```

#### 🔄 How it executes — the state machine

**While Closed:**
- Every call's outcome (per `ShouldHandle`) goes into a sliding 10-second window.
- After every call: `count >= MinimumThroughput && failureCount/count >= FailureRatio`?
- If yes → `OnOpened` fires → state becomes **Open**.

**While Open:**
- Polly throws `BrokenCircuitException` **immediately** for every call, without invoking the inner lambda.
- The HTTP layer is never touched. PaymentService gets zero traffic.
- A timer ticks for `BreakDuration`.

**Half-Open:**
- After the timer, `OnHalfOpened` fires → state becomes **HalfOpen**.
- Polly lets **one** call through as a probe.
- All other concurrent callers immediately get `BrokenCircuitException`.
- Probe succeeds → `OnClosed` → **Closed** (window resets).
- Probe fails → `OnOpened` → straight back to **Open**.

#### 📊 Metrics to monitor in production

These are exposed by the demo at `/metrics/breaker` and via the `Polly`
OpenTelemetry Meter (registered in `Program.cs` with `AddMeter("Polly")`).

- **`circuit_breaker_state`** (gauge: 0=Closed, 1=HalfOpen, 2=Open).
- **State transitions per minute** — a flapping breaker = bad config.
- **Short-circuited call count** — calls rejected while Open.
- **Fallback executions per minute** — your customers are seeing degraded UX right now.
- **Retries per call** distribution — high retry counts often *cause* the failure they're trying to fix.
- **Per-attempt latency** vs. timeout threshold (p95, p99).
- **Bulkhead queue length & rejections**.
- **End-to-end latency** at OrderService (should be roughly stable even when the breaker is open — that's the win).

#### 🧪 See it run — full state cycle
```http
POST http://localhost:5202/api/orders/burst?count=20&failureMode=persistent
```
```
[Retry] Attempt 2…
[CB:OPEN] Breaker opened for 15s after failure. LastOutcome=InternalServerError
[Fallback] Returning degraded response. Reason: BrokenCircuitException
```
Then `GET /metrics/breaker` → `"state": "Open"`. Wait the cooldown, send one healthy call:
```
[CB:HALF-OPEN] Breaker is probing - one trial call will be allowed through.
[CB:CLOSED] Breaker reset to Closed - downstream healthy again.
```

#### 💡 Key insight
The breaker's value isn't "retrying smarter" — it's **deliberately failing fast** so your service stays responsive AND so the downstream gets breathing room. The `OnOpened`/`OnClosed`/`OnHalfOpened` callbacks are the *only* place where you can observe state — that's why we hook them to logging and metrics.

---

### 🚢 Lesson 4 — BULKHEAD (concurrency limiter)

#### 🎯 Goal
"Even if the downstream is slow, never let *more than N* of my threads be stuck waiting for it."

#### 📁 Where the code lives
- Strategy: [PaymentResiliencePipelineFactory.cs](OrderService/Resilience/PaymentResiliencePipelineFactory.cs)
- Config POCO: [ResilienceOptions.cs](OrderService/Configuration/ResilienceOptions.cs) → `BulkheadOptions`
- Config values: [appsettings.json](OrderService/appsettings.json) (see *Configuration knobs* above)

#### 📜 The actual code

**Adding the strategy:**

```csharp
builder.AddConcurrencyLimiter(new System.Threading.RateLimiting.ConcurrencyLimiterOptions
{
    PermitLimit = options.Bulkhead.MaxConcurrency,   // 20 simultaneous "tickets"
    QueueLimit  = options.Bulkhead.MaxQueue,         // 10 more can wait for a ticket
    QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst
});
```

> Why "Bulkhead"? Like watertight compartments in a ship's hull — flooding in one compartment can't sink the whole ship. Limiting concurrent calls to a slow downstream stops it from "flooding" your entire thread pool.

#### 🔍 What each line does

| Line | Role |
|------|------|
| `PermitLimit = 20` | Max **20** calls can be inside the bulkhead at the same time. |
| `QueueLimit = 10` | If all 20 permits are busy, up to **10** more callers can *wait*. |
| `QueueProcessingOrder.OldestFirst` | When a permit frees up, the oldest waiter gets in (FIFO). |
| (implicit) Caller #31 | Gets `RateLimiterRejectedException` **immediately** — does not even queue. |

#### 🔄 How it executes

Imagine 50 simultaneous orders arrive while PaymentService is sleeping 8 seconds:

```
Calls 1–20  → acquire permits, send to PaymentService (held up by 8s sleep)
Calls 21–30 → no permit, wait in queue (max 10 slots)
Calls 31–50 → no permit, no queue space → RateLimiterRejectedException
              ↑ This is the bulkhead protecting your server's threads.
```

The `RateLimiterRejectedException` bubbles **outward**, eventually hits Fallback (Lesson 5).

#### 🧪 See it run
```http
POST http://localhost:5202/api/orders/burst?count=50&failureMode=slow
```
Then `GET /metrics/breaker` → `bulkheadRejections > 0`.

#### 💡 Key insight
The bulkhead protects **you** even before the circuit breaker has decided anything. The breaker reacts to *failure patterns*; the bulkhead reacts to *concurrent load*. They solve different problems and complement each other.

---

### 🪂 Lesson 5 — FALLBACK (outermost)

#### 🎯 Goal
"If literally nothing else worked, give the caller a *graceful* response — never a raw 500."

#### 📁 Where the code lives
- Strategy: [PaymentResiliencePipelineFactory.cs](OrderService/Resilience/PaymentResiliencePipelineFactory.cs)
- Consumed at: [PaymentApiClient.cs](OrderService/HttpClients/PaymentApiClient.cs)
- Final user response: [OrderService_.cs](OrderService/Services/OrderService_.cs)

#### 📜 The actual code

**Adding the strategy:**

```csharp
builder.AddFallback(new Polly.Fallback.FallbackStrategyOptions<HttpResponseMessage>
{
    // 👇 Catch EVERY way the inner layers can fail
    ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
        .Handle<BrokenCircuitException>()                  // breaker is Open
        .Handle<IsolatedCircuitException>()                // breaker manually isolated
        .Handle<TimeoutRejectedException>()                // all retries timed out
        .Handle<HttpRequestException>()                    // raw network error escaped
        .Handle<Polly.RateLimiting.RateLimiterRejectedException>() // bulkhead said no
        .HandleResult(r => !r.IsSuccessStatusCode),        // 4xx/5xx escaped

    // 👇 Synthesize a fake-but-honest response so callers can keep working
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
```

**How the client interprets the fallback** (in `PaymentApiClient`):

```csharp
if (!response.IsSuccessStatusCode)
{
    _metrics.RecordFailure();
    _logger.LogWarning("PaymentService returned {Status} for order {OrderId}",
        (int)response.StatusCode, request.OrderId);
    return null;            // ← The "degraded" 503 from Fallback ends up here as null
}
```

**How the orchestrator turns `null` into a graceful response** (in `OrderService_`):

```csharp
if (payment is null)
{
    // Pipeline returned the fallback's 503 -> degraded path.
    return Degraded(orderId, request, "Payment service is degraded - order queued for later processing.");
}
```

```csharp
private PlaceOrderResponse Degraded(string orderId, PlaceOrderRequest request, string message)
{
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
```

#### 🔄 How it executes

```
Inner layers throw / return bad result
   ↓
Fallback's ShouldHandle matches → FallbackAction runs
   ↓
Builds a synthetic HttpResponseMessage (503 + {"degraded": true})
   ↓
PaymentApiClient sees !IsSuccessStatusCode → returns null
   ↓
OrderService_.PlaceOrderAsync sees null → calls Degraded(...)
   ↓
OrdersController sees DegradedResponse=true → returns HTTP 202 Accepted
   ↓
Client gets a clean { status: "Queued", degradedResponse: true } JSON
```

#### 🧪 See it run
```http
POST http://localhost:5202/api/orders?failureMode=persistent
```
Response body once the breaker has opened:
```json
{
  "orderId": "…",
  "status": "Queued",
  "transactionId": null,
  "amount": 49.99,
  "currency": "USD",
  "degradedResponse": true,
  "message": "Payment service is degraded - order queued for later processing."
}
```

#### 💡 Key insight
A fallback is not "pretending things are fine." It's **making degradation explicit** — different status code (202), different field (`degradedResponse: true`), different `Status` (`"Queued"` vs `"Confirmed"`). The customer can be informed truthfully; the system can recover later.

---

### 🧩 Putting it all together — onion view

```
┌──────────────────────── Fallback ────────────────────────┐
│ catches anything below; returns 503 {"degraded": true}   │
│  ┌────────────────── Bulkhead ──────────────────────┐    │
│  │ max 20 in-flight + 10 queued; rest → rejected    │    │
│  │  ┌────────── Circuit Breaker ───────────────┐    │    │
│  │  │ state machine; if 40%+ fail of 10+ calls │    │    │
│  │  │  ┌─────────── Retry ──────────────┐      │    │    │
│  │  │  │ 3 retries, expo backoff+jitter │      │    │    │
│  │  │  │  ┌───────── Timeout ───────┐   │      │    │    │
│  │  │  │  │  5s per attempt         │   │      │    │    │
│  │  │  │  │  ┌─── HTTP CALL ────┐   │   │      │    │    │
│  │  │  │  │  │ PaymentApiClient │   │   │      │    │    │
│  │  │  │  │  └──────────────────┘   │   │      │    │    │
│  │  │  │  └─────────────────────────┘   │      │    │    │
│  │  │  └────────────────────────────────┘      │    │    │
│  │  └──────────────────────────────────────────┘    │    │
│  └──────────────────────────────────────────────────┘    │
└──────────────────────────────────────────────────────────┘
```

Read top-to-bottom for a *request entering*; bottom-to-top for *a response (or exception) coming back*.

### 🧠 Try this exercise

1. Open [PaymentResiliencePipelineFactory.cs](OrderService/Resilience/PaymentResiliencePipelineFactory.cs).
2. **Comment out** the entire `AddFallback(...)` block.
3. Run the persistent burst again.
4. Notice OrderService now returns raw 500s once the breaker opens — that's the world *without* fallback.
5. Uncomment, run again, see the graceful 202. That contrast is the whole point.

---

## License

MIT — use, copy, teach with it.
