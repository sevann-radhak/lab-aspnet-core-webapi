using LabAspNetCoreWebApi.Api;
using LabAspNetCoreWebApi.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using System.Text;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<LabJwtOptions>(builder.Configuration.GetSection(LabJwtOptions.SectionName));
builder.Services.Configure<LabFeatureOptions>(builder.Configuration.GetSection(LabFeatureOptions.SectionName));
builder.Services.AddOptions<LabRateLimitOptions>()
    .Bind(builder.Configuration.GetSection(LabRateLimitOptions.SectionName))
    .Validate(
        options => options.TokenPermitLimit > 0 && options.TokenWindowSeconds > 0,
        "RateLimiting:TokenPermitLimit and RateLimiting:TokenWindowSeconds must be greater than zero.")
    .ValidateOnStart();

builder.Services.AddSingleton<LifetimeRegistry>();
builder.Services.AddTransient<TransientProbe>();
builder.Services.AddScoped<ScopedProbe>();
builder.Services.AddSingleton<SingletonProbe>();
builder.Services.AddSingleton<TokenService>();

LabJwtOptions jwt = builder.Configuration.GetSection(LabJwtOptions.SectionName).Get<LabJwtOptions>()
    ?? new LabJwtOptions();

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
            ClockSkew = TimeSpan.FromMinutes(1),
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("admin"));
});

builder.Services.AddOpenApi(options =>
{
    _ = options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "lab-aspnet-core-webapi";
        document.Info.Version = "v1";
        document.Info.Description =
            """
            Order of the pipeline: correlation id, exception handling, status code pages, request timing, OpenAPI and Swagger UI (Development only), rate limiting, authentication, authorization, then the endpoint.

            Public operations do not require a token. For GET /lab/secure and GET /lab/admin, call POST /lab/token, copy accessToken, and use Authorize. Paste the token only, without the Bearer prefix.

            A missing or invalid JSON body is a client error (400). An unexpected exception is a server error (500 ProblemDetails). GET /lab/boom is the 500 sample. Outside Development the 500 detail is generic and the exception goes only to the server log.

            401, 403, 404 and 415 are ProblemDetails too. Every ProblemDetails carries traceId and correlationId in its extensions, and every response carries the X-Correlation-Id header. A client X-Correlation-Id of up to 64 letters, digits, '-', '_', '.' or ':' is echoed back; any other value is replaced by the server trace id.

            POST /lab/token is rate limited per client IP (fixed window, RateLimiting section). Over the limit it returns 429 ProblemDetails with Retry-After.

            GET /lab/anti-patterns/blocking returns 200 on purpose and is still a defect. GET /lab/anti-patterns/async is the fix.
            """;

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = "Lab JWT from POST /lab/token. Paste accessToken only.",
        };

        DescribeTags(document);
        return Task.CompletedTask;
    });

    _ = options.AddOperationTransformer((operation, context, _) =>
    {
        IList<object> metadata = context.Description.ActionDescriptor.EndpointMetadata;
        bool requiresAuth = metadata.OfType<IAuthorizeData>().Any()
            && !metadata.OfType<IAllowAnonymous>().Any();
        if (!requiresAuth)
        {
            return Task.CompletedTask;
        }

        operation.Security ??= [];
        operation.Security.Add(new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("Bearer", context.Document, externalResource: null)] = [],
        });
        return Task.CompletedTask;
    });
});
builder.Services.AddProblemDetails(options =>
{
    // Runs for every ProblemDetails written through IProblemDetailsService:
    // ValidationProblem from endpoints, the exception handler, and the rate limiter.
    options.CustomizeProblemDetails = context =>
        CorrelationIdMiddleware.AddTo(context.ProblemDetails, context.HttpContext);
});
builder.Services.AddExceptionHandler<LabExceptionHandler>();

// Malformed JSON throws BadHttpRequestException in every environment, so the exception handler
// classifies it as 400 ProblemDetails. The framework default only throws in Development.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    _ = options.AddPolicy(TokenRateLimiting.PolicyName, TokenRateLimiting.CreatePartition);
    options.OnRejected = TokenRateLimiting.OnRejectedAsync;
});

WebApplication app = builder.Build();

// First, so the id exists before anything can fail and the header is set on every response.
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseExceptionHandler();

// Error statuses written without a body (401, 403, 404, 415) get a ProblemDetails from IProblemDetailsService.
// Responses that already have a body, such as the 400, 429 and 500, are not touched.
app.UseStatusCodePages();
app.UseMiddleware<RequestTimingMiddleware>();

if (app.Environment.IsDevelopment())
{
    _ = app.MapOpenApi();
    _ = app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/openapi/v1.json", "lab-aspnet-core-webapi v1");
        options.DocumentTitle = "lab-aspnet-core-webapi";
        options.DisplayRequestDuration();
        options.EnableTryItOutByDefault();
        options.DefaultModelsExpandDepth(2);
    });
}

// HTTPS redirection omitted in this teaching lab so local HTTP tests stay simple.

// After routing (implicit in WebApplication, so the endpoint's policy is known) and before authentication,
// so a rejected request does not pay for JWT validation. Inside the timing middleware, so 429s are logged.
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new HealthResponse("ok", "lab-aspnet-core-webapi")))
    .WithName("GetHealth")
    .WithTags("Health")
    .WithSummary("Liveness probe")
    .WithDescription(
        "Returns 200 when this process can serve HTTP. No parameters and no authentication. " +
        "It does not check a database or any downstream dependency. Use it as the first call before the lab endpoints.")
    .Produces<HealthResponse>(StatusCodes.Status200OK)
    .AllowAnonymous();

app.MapGet("/lab/di", (IServiceScopeFactory scopeFactory) =>
{
    using IServiceScope scope = scopeFactory.CreateScope();
    TransientProbe transientA = scope.ServiceProvider.GetRequiredService<TransientProbe>();
    TransientProbe transientB = scope.ServiceProvider.GetRequiredService<TransientProbe>();
    ScopedProbe scopedA = scope.ServiceProvider.GetRequiredService<ScopedProbe>();
    ScopedProbe scopedB = scope.ServiceProvider.GetRequiredService<ScopedProbe>();
    SingletonProbe singleton = scope.ServiceProvider.GetRequiredService<SingletonProbe>();
    LifetimeRegistry registry = scope.ServiceProvider.GetRequiredService<LifetimeRegistry>();

    return Results.Ok(new DiLifetimeResponse(
        "Transient differs per resolve. Scoped matches inside one scope. Singleton is shared.",
        [transientA.InstanceId, transientB.InstanceId],
        [scopedA.InstanceId, scopedB.InstanceId],
        singleton.InstanceId,
        registry.CreatedCounts));
})
    .WithName("GetDependencyInjectionLifetimes")
    .WithTags("Dependency injection")
    .WithSummary("Compare Transient, Scoped, and Singleton in one scope")
    .WithDescription(
        "No parameters. Resolves each demo service twice inside a single IServiceScope, except Singleton, which is process-wide. " +
        "Call this operation twice. transient ids differ on every resolve. scoped ids match inside one response and change on the next request. " +
        "singleton stays the same, and createdCounts.singleton stays at 1.")
    .Produces<DiLifetimeResponse>(StatusCodes.Status200OK)
    .AllowAnonymous();

app.MapGet("/lab/options", (Microsoft.Extensions.Options.IOptions<LabFeatureOptions> options) =>
    Results.Ok(options.Value))
    .WithName("GetFeatureOptions")
    .WithTags("Configuration")
    .WithSummary("Read the Features section through IOptions")
    .WithDescription(
        "No parameters. Returns LabFeatureOptions bound from the Features section at startup. " +
        "IOptions does not reload appsettings.json while the process is running. " +
        "IOptionsSnapshot and IOptionsMonitor are the reload-aware alternatives and are not used here.")
    .Produces<LabFeatureOptions>(StatusCodes.Status200OK)
    .AllowAnonymous();

app.MapPost("/lab/token", (TokenRequest? request, TokenService tokens) =>
{
    if (request is null || string.IsNullOrWhiteSpace(request.UserName))
    {
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            ["userName"] = ["A JSON body with userName is required."],
        });
    }

    string role = string.Equals(request.Role, "admin", StringComparison.OrdinalIgnoreCase)
        ? "admin"
        : "reader";
    string token = tokens.CreateToken(request.UserName, role);
    return Results.Ok(new TokenResponse(token, role));
})
    .WithName("IssueLabToken")
    .WithTags("Authentication")
    .WithSummary("Issue a lab JWT")
    .WithDescription(
        "Body: TokenRequest as application/json. userName is required. role is optional. " +
        "Only admin, compared case-insensitively, is written as the role claim. Null or any other role becomes reader. " +
        "Issuer, audience, and the signing key come from the Jwt configuration section. The key is a public lab placeholder. " +
        "No body, or a blank userName, returns 400 validation errors. Malformed JSON returns 400 ProblemDetails, not 500. " +
        "Rate limited per client IP with a fixed window from the RateLimiting section (lab default: 10 requests per 60 seconds). " +
        "Over the limit returns 429 ProblemDetails with a Retry-After header in seconds. " +
        "Copy accessToken into Authorize without the Bearer prefix.")
    .Accepts<TokenRequest>("application/json")
    .Produces<TokenResponse>(StatusCodes.Status200OK)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status429TooManyRequests)
    .RequireRateLimiting(TokenRateLimiting.PolicyName)
    .AllowAnonymous();

app.MapGet("/lab/secure", () => Results.Ok(new LabMessageResponse("Authenticated.")))
    .WithName("GetSecure")
    .WithTags("Authentication")
    .WithSummary("Require any valid lab JWT")
    .WithDescription(
        "No parameters. Authentication only: the caller must present a valid Bearer token for this lab's issuer, audience, and signing key. " +
        "Role is not checked. No token, or a token this API cannot validate, returns 401. A reader token and an admin token both return 200.")
    .Produces<LabMessageResponse>(StatusCodes.Status200OK)
    .ProducesProblem(StatusCodes.Status401Unauthorized)
    .RequireAuthorization();

app.MapGet("/lab/admin", () => Results.Ok(new LabMessageResponse("Admin policy passed.")))
    .WithName("GetAdmin")
    .WithTags("Authentication")
    .WithSummary("Require the admin role")
    .WithDescription(
        "No parameters. The AdminOnly policy requires an authenticated caller whose role claim is admin. " +
        "No token returns 401. A valid reader token returns 403. An admin token returns 200. " +
        "401 means the API does not know who the caller is. 403 means it does, and the caller is not allowed.")
    .Produces<LabMessageResponse>(StatusCodes.Status200OK)
    .ProducesProblem(StatusCodes.Status401Unauthorized)
    .ProducesProblem(StatusCodes.Status403Forbidden)
    .RequireAuthorization("AdminOnly");

app.MapGet("/lab/boom", () =>
{
    throw new InvalidOperationException("Intentional lab failure for ProblemDetails.");
})
    .WithName("GetBoom")
    .WithTags("Errors")
    .WithSummary("Throw an unhandled server exception")
    .WithDescription(
        "No parameters. Throws InvalidOperationException on purpose so the exception handler can turn it into HTTP 500 ProblemDetails. " +
        "The JSON uses application/problem+json and includes traceId and correlationId. " +
        "In Development the detail names the exception. In any other environment the detail is generic and the exception is only logged. " +
        "This path is for unexpected failures. Validation and a missing body stay on 400.")
    .ProducesProblem(StatusCodes.Status500InternalServerError)
    .AllowAnonymous();

app.MapGet("/lab/anti-patterns/blocking", () =>
{
    string value = Task.Run(async () =>
    {
        await Task.Delay(10);
        return "prefer await instead of blocking";
    }).GetAwaiter().GetResult();
    return Results.Ok(new BlockingSampleResponse(
        "This endpoint blocks a thread on purpose for teaching. Prefer async all the way.",
        value));
})
    .WithName("GetBlockingAntiPattern")
    .WithTags("Performance")
    .WithSummary("Block a request thread on purpose")
    .WithDescription(
        "No parameters. Returns 200. The handler still calls GetResult() on an asynchronous delay, so a thread stays blocked until the delay finishes. " +
        "Under concurrency that pattern exhausts the thread pool and slows unrelated requests. The fix is to await the work on the endpoint, not to raise the thread-pool minimum. " +
        "Kept on purpose as the visible defect. GET /lab/anti-patterns/async is the fixed version.")
    .Produces<BlockingSampleResponse>(StatusCodes.Status200OK)
    .AllowAnonymous();

app.MapGet("/lab/anti-patterns/async", async (CancellationToken cancellationToken) =>
{
    await Task.Delay(10, cancellationToken);
    return Results.Ok(new AsyncSampleResponse(
        "Same delay as the blocking endpoint, awaited. No thread is held while the delay runs.",
        "awaited without blocking a thread"));
})
    .WithName("GetAsyncFix")
    .WithTags("Performance")
    .WithSummary("Await the same delay without blocking")
    .WithDescription(
        "No parameters. Returns 200. Same 10 ms delay as GET /lab/anti-patterns/blocking, but the handler awaits it, " +
        "so the thread goes back to the pool while the delay runs. The request CancellationToken is passed down, " +
        "so a client that disconnects stops the work. Compare both under load: the HTTP result is identical, the thread usage is not.")
    .Produces<AsyncSampleResponse>(StatusCodes.Status200OK)
    .AllowAnonymous();

app.Run();

static void DescribeTags(OpenApiDocument document)
{
    Dictionary<string, string> descriptions = new(StringComparer.Ordinal)
    {
        ["Health"] = "Process liveness. No authentication and no dependency checks.",
        ["Dependency injection"] = "Transient, Scoped, and Singleton resolved inside one request scope.",
        ["Configuration"] = "Options binding. This lab uses IOptions, a startup snapshot.",
        ["Authentication"] = "Lab JWT issuance, authentication (401), and the admin role policy (403).",
        ["Errors"] = "Unexpected failures mapped to ProblemDetails with traceId. Generic 500 detail outside Development.",
        ["Performance"] = "Intentional thread-pool defect and its async fix. Both return 200; only the async one frees the thread.",
    };

    if (document.Tags is null)
    {
        return;
    }

    foreach (OpenApiTag tag in document.Tags.OfType<OpenApiTag>())
    {
        if (tag.Name is not null && descriptions.TryGetValue(tag.Name, out string? description))
        {
            tag.Description = description;
        }
    }
}

public partial class Program;
