# lab-aspnet-core-webapi

ASP.NET Core API for the HTTP pipeline, dependency lifetimes, JWT access, configuration binding, and a single error contract.

.NET 10. HTTP on port **5065**. Swagger UI in Development: [http://localhost:5065/swagger](http://localhost:5065/swagger).

## Run

```powershell
dotnet run --project src/LabAspNetCoreWebApi.Api
dotnet test
```

Open `LabAspNetCoreWebApi.slnx` and start the `http` profile. The OpenAPI document is `/openapi/v1.json`. Swagger is not registered outside Development.

## Request map

`MapGet` and `MapPost` register endpoints. Order comes from middleware registration.

```mermaid
flowchart TD
    request[HTTP request]
    correlation[CorrelationIdMiddleware]
    errors[Exception handler<br/>LabExceptionHandler]
    status[UseStatusCodePages]
    timing[RequestTimingMiddleware]
    swagger[Swagger UI and OpenAPI<br/>Development only]
    limiter[UseRateLimiter<br/>POST /lab/token only]
    authn[UseAuthentication]
    authz[UseAuthorization]
    endpoint[Endpoint]

    request --> correlation --> errors --> status --> timing --> swagger --> limiter --> authn --> authz --> endpoint
    limiter -->|over the limit| rejected[429 ProblemDetails<br/>Retry-After]
    endpoint -->|unhandled exception| errors
    endpoint -->|invalid JSON| errors
```

| Middleware | Responsibility |
| --- | --- |
| `CorrelationIdMiddleware` | Picks the correlation id and writes `X-Correlation-Id` on every response, error responses included. First, so the id exists before anything can fail. |
| Exception handler | `UseExceptionHandler()` plus `LabExceptionHandler` (`IExceptionHandler`). Turns failures from later stages into `application/problem+json`. |
| `UseStatusCodePages` | Writes a ProblemDetails for error statuses that have no body: 401, 403, 404 and 415. |
| `RequestTimingMiddleware` | Logs method, path, status, and elapsed time after `next` returns. |
| OpenAPI / Swagger UI | Development only. |
| `UseRateLimiter` | Applies the `token` policy to `POST /lab/token`. After routing (implicit in `WebApplication`, so the endpoint's policy is known), inside timing (429s are logged), and before authentication (a rejected call does not pay for JWT validation). |
| `UseAuthentication` | Validates the Bearer JWT and sets `HttpContext.User`. |
| `UseAuthorization` | Enforces `RequireAuthorization` and the `AdminOnly` policy. |

### Authentication before authorization

`PipelineOrderTests` sends the same valid token to the same protected endpoint and changes only the registration.

| Registration | Result |
| --- | --- |
| `UseAuthentication`, then `UseAuthorization` | 200 |
| `UseAuthorization`, then `UseAuthentication` | 401. The policy runs before anything reads the token. |
| `UseAuthorization` only | 200. `WebApplication` adds the missing authentication middleware at the start of the pipeline. |

- Production failure (hypothetical): a refactor swaps the two lines. Every valid token gets 401, and the team looks for the problem in the token issuer.
- What not to say: "if you forget `UseAuthentication`, the API returns 401". With `WebApplication` it is added for you. The defect is the wrong order.

## Dependency injection lifetimes

`GET /lab/di` resolves the three lifetimes inside one scope. Call it twice.

| Lifetime | Registration | What the payload shows |
| --- | --- | --- |
| Transient | `TransientProbe` | The two ids in one response differ. |
| Scoped | `ScopedProbe` | The two ids in one response match. The next request gets a new pair. |
| Singleton | `SingletonProbe`, `LifetimeRegistry` | The id does not change. `createdCounts.singleton` stays at 1. |

### Captive dependency

A singleton that takes a scoped service in its constructor keeps that one instance for the whole process. The scoped service stops being scoped: every request shares it.

| Piece | Where | What it shows |
| --- | --- | --- |
| Defect | `CaptiveSingleton` | Takes `ScopedProbe` in the constructor. |
| Fix | `ScopeFactorySingleton` | Keeps `IServiceScopeFactory`, opens a scope at the point of use, and disposes it. Each read gets a new scoped instance. |
| Proof | `CaptiveDependencyTests` | Both types, against the container and against the real host. |

Both types live in `Services/CaptiveDependencyProbes.cs` and are not registered in `Program.cs`, because the defect would stop the app in Development.

| Environment | Default validation | Result with `CaptiveSingleton` registered |
| --- | --- | --- |
| Development | `ValidateScopes` and `ValidateOnBuild` are on | The host does not start: `Cannot consume scoped service ... from singleton ...`. |
| Any other | Both are off | The host starts and the same scoped instance is served to every scope. No exception and no log line. |

Production is silent because the host enables those two checks only in Development. A CI test that builds the host in Development catches the defect before a deployment.

- Production failure (hypothetical): a singleton cache takes a scoped `DbContext`. Concurrent requests share one context, and tracked data from one request shows up in another.
- What not to say: "the container always detects it". It does so only with validation on. Even then, `ValidateOnBuild` cannot look inside a factory lambda, so that case fails later, when the singleton is first resolved.

## Authentication and authorization

`POST /lab/token` issues an HMAC-SHA256 JWT. `userName` is required. The role claim is `admin` only when `role` is `admin`. Any other value, including a missing role, becomes `reader`. Issuer, audience, and signing key come from the `Jwt` section.

In Swagger, copy `accessToken` into **Authorize**.

```mermaid
sequenceDiagram
    actor client as Client
    participant token as POST /lab/token
    participant authn as UseAuthentication
    participant authz as UseAuthorization
    participant api as Endpoint

    client->>token: userName and role
    token-->>client: accessToken
    client->>authn: Authorization Bearer
    authn->>authn: signature, iss, aud, exp
    alt missing or invalid token
        authn-->>client: 401
    else valid token
        authn->>authz: User with claims
        alt AdminOnly and role is not admin
            authz-->>client: 403
        else policy passes or no policy
            authz->>api: continue
            api-->>client: 200
        end
    end
```

| Call | Result |
| --- | --- |
| `GET /lab/secure` without a token | 401 |
| `GET /lab/secure` with `reader` or `admin` | 200 |
| `GET /lab/admin` without a token | 401 |
| `GET /lab/admin` with `reader` | 403 |
| `GET /lab/admin` with `admin` | 200 |

401 means the caller was not authenticated. 403 means the caller was authenticated and failed `AdminOnly`. The token is signed, not encrypted. Anyone can read the claims. They cannot change them without the signing key.

## Errors

Client input and server failures do not share a status code. Both use ProblemDetails where the handler writes the body.

```mermaid
flowchart TD
    body{Body of POST /lab/token}
    body -->|missing, or userName empty| validation[400 ValidationProblem<br/>decided by the endpoint]
    body -->|malformed JSON| bad[BadHttpRequestException]
    bad --> handler[Exception handler]
    handler --> clientError[400 ProblemDetails]
    boom[GET /lab/boom] --> unhandled[InvalidOperationException]
    unhandled --> handler
    handler --> serverError[500 ProblemDetails]
```

`GET /lab/boom` exists to hit the 500 path. `LabExceptionHandler` keeps the classification: `BadHttpRequestException` is 400, anything else is 500.

| Environment | 500 `detail` | Where the exception goes |
| --- | --- | --- |
| Development | Names the exception type and message, for teaching. | Response and log. |
| Any other | Generic text that asks for the `traceId`. | Log only (`LogError` with the exception, the `traceId`, and the correlation id). |

- Production failure (hypothetical): a 500 returns the exception message, and the caller reads a server name or a table name from it.
- What not to say: "ProblemDetails hides internal errors". It only fixes the shape. What goes into `detail` is the handler's decision.

Malformed JSON throws `BadHttpRequestException` in every environment (`RouteHandlerOptions.ThrowOnBadRequest = true`). The framework default only throws in Development and otherwise returns an empty 400, which would break the error contract outside Development.

### Trace id and correlation id

Every ProblemDetails written through `IProblemDetailsService` gets two extensions from `AddProblemDetails(o => o.CustomizeProblemDetails = ...)`: the endpoint's 400 `ValidationProblem`, the exception handler's 400 and 500, the rate limiter's 429, and the 401, 403, 404 and 415 written by `UseStatusCodePages`.

| Field | Value | Client controlled |
| --- | --- | --- |
| `traceId` | `Activity.Current?.Id ?? HttpContext.TraceIdentifier` | No |
| `correlationId` | The client's `X-Correlation-Id` when it is safe, otherwise `traceId` | Yes, when safe |

Every response, success or error, carries the `X-Correlation-Id` header with the correlation id. A client that accepts only `text/html` gets a plain text body for 401, 403, 404 and 415, with the same header.

A client `X-Correlation-Id` is echoed when it is a single value of 1 to 64 characters using only letters, digits, `-`, `_`, `.` or `:`. That lets a caller follow its own id through our logs. Anything else (too long, spaces, line breaks, markup, several values) is ignored and the server `traceId` is used, so a client cannot inject text into logs or headers. `traceId` never comes from the client, so a caller cannot make two requests look like one trace.

## Blocking call and the async fix

`GET /lab/anti-patterns/blocking` returns 200 and still blocks a thread on `GetResult()` until an asynchronous delay finishes. Under load that holds a thread-pool worker, queues unrelated requests, and slows the process. It stays in the lab on purpose as the visible defect.

`GET /lab/anti-patterns/async` is the fix: the same 10 ms delay, awaited, with the request `CancellationToken` passed down. The thread goes back to the pool while the delay runs. Both return 200; only the thread usage differs. Raising the thread-pool minimum does not remove the block.

Measured in this lab: 200 concurrent calls, default thread pool, 16 logical processors, one local machine. Two runs gave the same picture.

| Endpoint under load | 200 calls | `/health` during the load | `/health` after the load stopped |
| --- | --- | --- | --- |
| `/lab/anti-patterns/async` | All 200 OK in under 0.3 s | 200 in a few milliseconds | 200 in a few milliseconds |
| `/lab/anti-patterns/blocking` | None answered within 10 s | No answer within 5 s | 200 after about 45 s |

The blocking handler needs two workers: one waits on `GetResult()` and another must run the task. When every worker is waiting, no worker is left to finish the tasks. The pool adds threads slowly, so the process recovers late.

To repeat it, start the API, run the first command in one terminal, and the second one in another while the first is running:

```powershell
curl.exe -s --parallel --parallel-immediate --parallel-max 200 --max-time 10 -o NUL -w "%{http_code}\n" "http://localhost:5065/lab/anti-patterns/blocking?call=[1-200]"
```

```powershell
curl.exe -s --max-time 5 -w "%{http_code} %{time_total}s" http://localhost:5065/health
```

- Production failure: the starvation above is observed in this lab. In production it is hypothetical: a traffic peak hits a handler that blocks on a slow dependency, the liveness probe times out, and the orchestrator restarts a process that had no crash.
- What not to say: "async makes the request faster". One call takes the same time. What changes is how many calls the process can hold. The automated tests only check that both endpoints return 200. The measurement is manual, and the numbers belong to one machine. They are not a benchmark.

## Rate limiting

Lab practice: a small example to study the built-in limiter, not a production setup.

`POST /lab/token` uses the built-in limiter (`AddRateLimiter`, `RequireRateLimiting("token")`): a fixed window partitioned by the remote IP, no queue. Over the limit it returns 429 ProblemDetails with `Retry-After` in seconds and `traceId`. Other endpoints are not limited.

Limits of this design:

- In memory and per instance. Two replicas allow twice the limit, and a restart resets the counters. It is not distributed.
- The partition is `Connection.RemoteIpAddress`. Behind a proxy or load balancer without `ForwardedHeaders`, every caller shares the proxy IP and one client can exhaust the limit for everyone. With `ForwardedHeaders`, only trust the proxies you run.
- Callers sharing a NAT share one bucket.

`TokenPermitLimit` and `TokenWindowSeconds` are validated with `ValidateOnStart`. A value of 0 stops the host at startup instead of failing on the first token request.

- Production failure (hypothetical): the API moves behind a load balancer without `ForwardedHeaders`. All callers share one IP, and valid users get 429.
- What not to say: "rate limiting protects the API from a DDoS". The request already reached the process, and each instance counts alone.

## Endpoints

| Method | Path | Auth | Result |
| --- | --- | --- | --- |
| GET | `/health` | No | 200 liveness. No downstream checks. |
| GET | `/lab/di` | No | Lifetime ids and constructor counts. |
| GET | `/lab/options` | No | `Features` bound through `IOptions`. Startup snapshot. It does not reload. |
| POST | `/lab/token` | No | 200 JWT, or 400 when the body or `userName` is missing, or the JSON is invalid. 429 with `Retry-After` over the rate limit. |
| GET | `/lab/secure` | Bearer | 200 for any valid token. |
| GET | `/lab/admin` | Bearer + `admin` | 200, 401, or 403 as in the table above. |
| GET | `/lab/boom` | No | 500 ProblemDetails with `traceId`. Generic `detail` outside Development. |
| GET | `/lab/anti-patterns/blocking` | No | 200, with a thread blocked inside the handler. |
| GET | `/lab/anti-patterns/async` | No | 200, the same delay awaited. |

Every response carries `X-Correlation-Id`.

## Configuration

`appsettings.json` binds three sections:

| Section | Type | Notes |
| --- | --- | --- |
| `Jwt` | `LabJwtOptions` | Issuer, audience, signing key. |
| `Features` | `LabFeatureOptions` | Returned by `GET /lab/options`. `EnableVerboseTiming: false` turns off the per-request timing log. Read at startup through `IOptions`. |
| `RateLimiting` | `LabRateLimitOptions` | `TokenPermitLimit` (default 10) requests per `TokenWindowSeconds` (default 60) per client IP on `POST /lab/token`. Both must be greater than zero; validated at startup. |

`IOptions<T>` is the startup snapshot. Use `IOptionsSnapshot<T>` per request, or `IOptionsMonitor<T>` when a singleton must observe changes. Do not inject `IOptionsSnapshot<T>` into a singleton.

The signing key in `appsettings.json` is a placeholder. Replace it from a secret store before any deployment. Do not reuse it.

---

I hope the practices in this repository help you ship APIs that fail in clearer ways, hold their threads for real work, and stay understandable six months later.

Sevann Radhak
