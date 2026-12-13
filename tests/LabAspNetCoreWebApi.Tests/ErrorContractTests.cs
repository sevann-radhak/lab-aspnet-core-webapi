using LabAspNetCoreWebApi.Api.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LabAspNetCoreWebApi.Tests;

public class ErrorContractTests
{
    private const string BoomMessage = "Intentional lab failure for ProblemDetails.";

    [Fact]
    public async Task Boom_in_production_returns_generic_detail_with_trace_id()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Production");
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage response = await client.GetAsync("/lab/boom");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(LabExceptionHandler.ProductionServerErrorDetail, problem.RootElement.GetProperty("detail").GetString());
        Assert.DoesNotContain(BoomMessage, problem.RootElement.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", problem.RootElement.ToString(), StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task Boom_in_production_logs_the_real_exception()
    {
        LogCapture capture = new();
        using WebApplicationFactory<Program> factory = CreateFactory("Production", capture);
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage response = await client.GetAsync("/lab/boom");
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        string traceId = problem.RootElement.GetProperty("traceId").GetString()!;

        Assert.Contains(capture.Entries, entry =>
            entry.Level == LogLevel.Error
            && entry.Exception?.Message == BoomMessage
            && entry.Message.Contains(traceId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Boom_in_development_returns_teaching_detail()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Development");
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage response = await client.GetAsync("/lab/boom");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        string detail = problem.RootElement.GetProperty("detail").GetString()!;
        Assert.Contains("InvalidOperationException", detail, StringComparison.Ordinal);
        Assert.Contains(BoomMessage, detail, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task Token_validation_problem_includes_trace_id()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Production");
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage response = await client.PostAsync(
            "/lab/token",
            new StringContent("{\"userName\":\"\"}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(problem.RootElement.TryGetProperty("errors", out JsonElement errors));
        Assert.True(errors.TryGetProperty("userName", out _));
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task Invalid_json_in_production_returns_problem_details_with_trace_id()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Production");
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage response = await client.PostAsync(
            "/lab/token",
            new StringContent("{", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("The request is invalid.", problem.RootElement.GetProperty("title").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("traceId").GetString()));
    }

    [Theory]
    [InlineData("GET", "/lab/secure", null, HttpStatusCode.Unauthorized)]
    [InlineData("GET", "/lab/admin", "reader", HttpStatusCode.Forbidden)]
    [InlineData("GET", "/does-not-exist", null, HttpStatusCode.NotFound)]
    [InlineData("POST", "/lab/token", null, HttpStatusCode.UnsupportedMediaType)]
    public async Task Statuses_without_a_body_return_problem_details(
        string method,
        string path,
        string? role,
        HttpStatusCode expected)
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Production");
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = new(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = new StringContent("not json", Encoding.UTF8, "text/plain");
        }

        if (role is not null)
        {
            string token = factory.Services.GetRequiredService<TokenService>().CreateToken("lab-user", role);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal((int)expected, problem.RootElement.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("traceId").GetString()));
        Assert.Equal(
            response.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single(),
            problem.RootElement.GetProperty("correlationId").GetString());
        Assert.Equal(expected == HttpStatusCode.Unauthorized, response.Headers.WwwAuthenticate.Count > 0);
    }

    [Fact]
    public async Task Responses_include_correlation_id_header()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Production");
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage health = await client.GetAsync("/health");
        HttpResponseMessage boom = await client.GetAsync("/lab/boom");

        Assert.True(health.Headers.TryGetValues(CorrelationIdMiddleware.HeaderName, out IEnumerable<string>? healthIds));
        Assert.False(string.IsNullOrWhiteSpace(healthIds.Single()));

        Assert.True(boom.Headers.TryGetValues(CorrelationIdMiddleware.HeaderName, out IEnumerable<string>? boomIds));
        using JsonDocument problem = JsonDocument.Parse(await boom.Content.ReadAsStringAsync());
        Assert.Equal(problem.RootElement.GetProperty("traceId").GetString(), boomIds.Single());
        Assert.Equal(problem.RootElement.GetProperty("correlationId").GetString(), boomIds.Single());
    }

    [Fact]
    public async Task Safe_client_correlation_id_is_echoed()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Production");
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = new(HttpMethod.Get, "/lab/boom");
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, "checkout-42.retry:1");

        HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal("checkout-42.retry:1", response.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single());
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("checkout-42.retry:1", problem.RootElement.GetProperty("correlationId").GetString());
        Assert.NotEqual("checkout-42.retry:1", problem.RootElement.GetProperty("traceId").GetString());
    }

    [Fact]
    public async Task Unsafe_client_correlation_id_is_replaced()
    {
        using WebApplicationFactory<Program> factory = CreateFactory("Production");
        using HttpClient client = factory.CreateClient();
        using HttpRequestMessage request = new(HttpMethod.Get, "/health");
        string tooLong = new('a', CorrelationIdMiddleware.MaxLength + 1);
        _ = request.Headers.TryAddWithoutValidation(CorrelationIdMiddleware.HeaderName, tooLong);

        HttpResponseMessage response = await client.SendAsync(request);

        string echoed = response.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single();
        Assert.NotEqual(tooLong, echoed);
        Assert.False(string.IsNullOrWhiteSpace(echoed));
    }

    [Theory]
    [InlineData("abc-123", true)]
    [InlineData("a_b.c:d", true)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("line\nbreak", false)]
    [InlineData("<script>", false)]
    public void Correlation_id_safety_rule(string value, bool expected)
    {
        Assert.Equal(expected, CorrelationIdMiddleware.IsSafe(value));
    }

    private static WebApplicationFactory<Program> CreateFactory(string environment, LogCapture? capture = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            _ = builder.UseEnvironment(environment);
            if (capture is not null)
            {
                _ = builder.ConfigureServices(services =>
                    services.AddLogging(logging =>
                    {
                        _ = logging.AddProvider(capture);
                        _ = logging.SetMinimumLevel(LogLevel.Information);
                    }));
            }
        });
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName)
        {
            return this;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));
        }

        public void Dispose()
        {
        }
    }
}
