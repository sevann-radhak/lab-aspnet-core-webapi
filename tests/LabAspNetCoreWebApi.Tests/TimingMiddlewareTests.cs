using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;

namespace LabAspNetCoreWebApi.Tests;

public class TimingMiddlewareTests
{
    [Fact]
    public async Task Logs_each_request_when_verbose_timing_is_enabled()
    {
        LogCapture capture = new();
        using WebApplicationFactory<Program> factory = CreateFactory(capture, enableVerboseTiming: true);
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(capture.Messages, message => message.StartsWith("HTTP GET /health", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Logs_no_request_lines_when_verbose_timing_is_disabled()
    {
        LogCapture capture = new();
        using WebApplicationFactory<Program> factory = CreateFactory(capture, enableVerboseTiming: false);
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(capture.Messages, message => message.StartsWith("HTTP ", StringComparison.Ordinal));
    }

    private static WebApplicationFactory<Program> CreateFactory(LogCapture capture, bool enableVerboseTiming)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            _ = builder.UseSetting("Features:EnableVerboseTiming", enableVerboseTiming ? "true" : "false");
            _ = builder.ConfigureServices(services =>
                services.AddLogging(logging =>
                {
                    _ = logging.AddProvider(capture);
                    _ = logging.SetMinimumLevel(LogLevel.Information);
                }));
        });
    }

    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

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
            Messages.Enqueue(formatter(state, exception));
        }

        public void Dispose()
        {
        }
    }
}
