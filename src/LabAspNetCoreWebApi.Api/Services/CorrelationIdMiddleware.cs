using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using System.Diagnostics;

namespace LabAspNetCoreWebApi.Api.Services;

/// <summary>
/// First middleware in the pipeline. Picks the correlation id for the request and writes it
/// to the X-Correlation-Id response header on every response, including error responses.
/// </summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Correlation-Id";
    public const int MaxLength = 64;

    private const string ItemKey = "Lab.CorrelationId";

    public Task InvokeAsync(HttpContext context)
    {
        StringValues incoming = context.Request.Headers[HeaderName];
        string correlationId = incoming.Count == 1 && IsSafe(incoming[0])
            ? incoming[0]!
            : GetTraceId(context);

        context.Items[ItemKey] = correlationId;

        // OnStarting survives the response reset done by the exception handler,
        // so 500 and 400 ProblemDetails also carry the header.
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlationId;
            return Task.CompletedTask;
        });

        return next(context);
    }

    /// <summary>Server-side id. Never taken from the client.</summary>
    public static string GetTraceId(HttpContext context) =>
        Activity.Current?.Id ?? context.TraceIdentifier;

    public static string GetCorrelationId(HttpContext context) =>
        context.Items.TryGetValue(ItemKey, out object? value) && value is string correlationId
            ? correlationId
            : GetTraceId(context);

    public static void AddTo(ProblemDetails problem, HttpContext context)
    {
        problem.Extensions["traceId"] = GetTraceId(context);
        problem.Extensions["correlationId"] = GetCorrelationId(context);
    }

    /// <summary>
    /// A client value is accepted only when it is short and uses letters, digits, '-', '_', '.' or ':'.
    /// Anything else could inject text into logs or headers, so the server trace id is used instead.
    /// </summary>
    public static bool IsSafe(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }

        foreach (char character in value)
        {
            bool allowed = char.IsAsciiLetterOrDigit(character)
                || character is '-' or '_' or '.' or ':';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }
}
