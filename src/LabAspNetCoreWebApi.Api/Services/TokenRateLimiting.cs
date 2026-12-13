using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Threading.RateLimiting;

namespace LabAspNetCoreWebApi.Api.Services;

/// <summary>
/// Fixed-window limiter for POST /lab/token, partitioned by remote IP.
/// In memory and per instance: two replicas allow twice the limit.
/// </summary>
public static class TokenRateLimiting
{
    public const string PolicyName = "token";

    public static RateLimitPartition<string> CreatePartition(HttpContext httpContext)
    {
        LabRateLimitOptions limits = httpContext.RequestServices
            .GetRequiredService<IOptions<LabRateLimitOptions>>()
            .Value;

        // Behind a proxy without ForwardedHeaders every caller shares the proxy IP.
        string partitionKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = limits.TokenPermitLimit,
            Window = TimeSpan.FromSeconds(limits.TokenWindowSeconds),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    }

    public static async ValueTask OnRejectedAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        HttpContext httpContext = context.HttpContext;
        LabRateLimitOptions limits = httpContext.RequestServices
            .GetRequiredService<IOptions<LabRateLimitOptions>>()
            .Value;

        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
        {
            int seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
            httpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        httpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;

        ProblemDetails problem = new()
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = "Too many requests.",
            Detail =
                $"POST /lab/token allows {limits.TokenPermitLimit} requests every {limits.TokenWindowSeconds} seconds per client IP. Wait for Retry-After.",
            Instance = httpContext.Request.Path,
        };

        IProblemDetailsService problemDetailsService = httpContext.RequestServices.GetRequiredService<IProblemDetailsService>();
        bool written = await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
        });

        if (!written)
        {
            CorrelationIdMiddleware.AddTo(problem, httpContext);
            await httpContext.Response.WriteAsJsonAsync(
                problem,
                options: null,
                contentType: "application/problem+json",
                cancellationToken: cancellationToken);
        }
    }
}
