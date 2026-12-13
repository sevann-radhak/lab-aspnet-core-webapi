using LabAspNetCoreWebApi.Api;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LabAspNetCoreWebApi.Tests;

public class RateLimitingTests
{
    [Fact]
    public async Task Token_returns_429_with_retry_after_when_limit_is_exceeded()
    {
        using WebApplicationFactory<Program> factory = CreateFactory(permitLimit: 2);
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage first = await client.PostAsJsonAsync("/lab/token", new { userName = "lab-user" });
        HttpResponseMessage second = await client.PostAsJsonAsync("/lab/token", new { userName = "lab-user" });
        HttpResponseMessage third = await client.PostAsJsonAsync("/lab/token", new { userName = "lab-user" });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        _ = Assert.NotNull(third.Headers.RetryAfter?.Delta);
        Assert.True(third.Headers.RetryAfter!.Delta!.Value > TimeSpan.Zero);
        Assert.Equal("application/problem+json", third.Content.Headers.ContentType?.MediaType);

        using JsonDocument problem = JsonDocument.Parse(await third.Content.ReadAsStringAsync());
        Assert.Equal(429, problem.RootElement.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task Limit_applies_only_to_the_token_endpoint()
    {
        using WebApplicationFactory<Program> factory = CreateFactory(permitLimit: 1);
        using HttpClient client = factory.CreateClient();

        _ = await client.PostAsJsonAsync("/lab/token", new { userName = "lab-user" });
        HttpResponseMessage limited = await client.PostAsJsonAsync("/lab/token", new { userName = "lab-user" });
        HttpResponseMessage health = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(-1, 60)]
    [InlineData(10, 0)]
    public void Invalid_limits_stop_the_host_at_startup(int permitLimit, int windowSeconds)
    {
        using WebApplicationFactory<Program> factory = CreateFactory(permitLimit, windowSeconds);

        // No request is sent: the failure comes from ValidateOnStart, not from the first token call.
        OptionsValidationException error = Assert.Throws<OptionsValidationException>(factory.CreateClient);

        Assert.Equal(typeof(LabRateLimitOptions), error.OptionsType);
    }

    [Fact]
    public void Appsettings_declares_the_rate_limiting_section()
    {
        using WebApplicationFactory<Program> factory = new();

        IConfigurationSection section = factory.Services
            .GetRequiredService<IConfiguration>()
            .GetSection(LabRateLimitOptions.SectionName);

        // Read from configuration, not from LabRateLimitOptions: its code defaults would hide a missing section.
        Assert.Equal("10", section["TokenPermitLimit"]);
        Assert.Equal("60", section["TokenWindowSeconds"]);
    }

    private static WebApplicationFactory<Program> CreateFactory(int permitLimit, int windowSeconds = 60)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            _ = builder.UseSetting("RateLimiting:TokenPermitLimit", permitLimit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _ = builder.UseSetting("RateLimiting:TokenWindowSeconds", windowSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        });
    }
}
