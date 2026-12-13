using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace LabAspNetCoreWebApi.Api.Services;

/// <summary>
/// Global exception handler. Classifies the failure (400 client, 500 server) and writes ProblemDetails.
/// Outside Development the 500 detail is generic and the real exception only goes to the log.
/// </summary>
public sealed class LabExceptionHandler(
    IProblemDetailsService problemDetailsService,
    IHostEnvironment environment,
    ILogger<LabExceptionHandler> logger) : IExceptionHandler
{
    public const string ProductionServerErrorDetail =
        "The server could not complete the request. Report the traceId so the error can be found in the server log.";

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        string traceId = CorrelationIdMiddleware.GetTraceId(httpContext);
        string correlationId = CorrelationIdMiddleware.GetCorrelationId(httpContext);
        bool isBadRequest = exception is BadHttpRequestException;

        ProblemDetails problem;
        if (isBadRequest)
        {
            logger.LogInformation(
                "Bad request for {Method} {Path}: {Reason}. TraceId {TraceId}, CorrelationId {CorrelationId}",
                httpContext.Request.Method,
                httpContext.Request.Path,
                exception.Message,
                traceId,
                correlationId);

            problem = new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "The request is invalid.",
                Detail = "The request body is missing or is not valid JSON.",
                Instance = httpContext.Request.Path,
            };
        }
        else
        {
            logger.LogError(
                exception,
                "Unhandled exception for {Method} {Path}. TraceId {TraceId}, CorrelationId {CorrelationId}",
                httpContext.Request.Method,
                httpContext.Request.Path,
                traceId,
                correlationId);

            problem = new ProblemDetails
            {
                Status = StatusCodes.Status500InternalServerError,
                Title = "An unexpected error occurred.",
                Detail = environment.IsDevelopment()
                    ? $"Lab global exception handler returned ProblemDetails. {exception.GetType().Name}: {exception.Message}"
                    : ProductionServerErrorDetail,
                Instance = httpContext.Request.Path,
            };
        }

        httpContext.Response.StatusCode = problem.Status.Value;

        bool written = await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
            Exception = exception,
        });

        if (!written)
        {
            // No ProblemDetails writer accepted the request (for example, Accept: text/html only).
            // The contract is still JSON, so write it directly.
            CorrelationIdMiddleware.AddTo(problem, httpContext);
            await httpContext.Response.WriteAsJsonAsync(
                problem,
                options: null,
                contentType: "application/problem+json",
                cancellationToken: cancellationToken);
        }

        return true;
    }
}
