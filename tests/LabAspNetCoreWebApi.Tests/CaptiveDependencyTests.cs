using LabAspNetCoreWebApi.Api.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LabAspNetCoreWebApi.Tests;

public class CaptiveDependencyTests
{
    // Same flags the host turns on in Development.
    private static readonly ServiceProviderOptions DevelopmentValidation = new()
    {
        ValidateScopes = true,
        ValidateOnBuild = true,
    };

    [Fact]
    public void Singleton_with_scoped_dependency_fails_scope_validation()
    {
        ServiceCollection services = CreateServices();
        services.AddSingleton<CaptiveSingleton>();

        AggregateException error = Assert.Throws<AggregateException>(
            () => services.BuildServiceProvider(DevelopmentValidation));

        InvalidOperationException inner = Assert.IsType<InvalidOperationException>(
            Assert.Single(error.InnerExceptions));
        Assert.Contains("Cannot consume scoped service", inner.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(ScopedProbe), inner.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Singleton_with_scope_factory_passes_scope_validation()
    {
        ServiceCollection services = CreateServices();
        services.AddSingleton<ScopeFactorySingleton>();

        using ServiceProvider provider = services.BuildServiceProvider(DevelopmentValidation);
        ScopeFactorySingleton singleton = provider.GetRequiredService<ScopeFactorySingleton>();

        Assert.NotEqual(singleton.ReadScopedId(), singleton.ReadScopedId());
    }

    [Fact]
    public void Without_validation_the_captive_scoped_instance_is_shared_across_scopes()
    {
        ServiceCollection services = CreateServices();
        services.AddSingleton<CaptiveSingleton>();

        // No validation: this is what Production does by default. It builds and the bug is silent.
        using ServiceProvider provider = services.BuildServiceProvider();
        Guid firstRequest;
        Guid secondRequest;
        using (IServiceScope scope = provider.CreateScope())
        {
            firstRequest = scope.ServiceProvider.GetRequiredService<CaptiveSingleton>().ScopedId;
        }

        using (IServiceScope scope = provider.CreateScope())
        {
            secondRequest = scope.ServiceProvider.GetRequiredService<CaptiveSingleton>().ScopedId;
        }

        Assert.Equal(firstRequest, secondRequest);
    }

    [Fact]
    public void Host_in_development_refuses_to_start_with_a_captive_dependency()
    {
        using WebApplicationFactory<Program> factory = CreateHostWithCaptiveSingleton("Development");

        AggregateException error = Assert.Throws<AggregateException>(() => factory.CreateClient());

        Assert.Contains("Cannot consume scoped service", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Host_in_production_starts_with_a_captive_dependency()
    {
        using WebApplicationFactory<Program> factory = CreateHostWithCaptiveSingleton("Production");
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage response = await client.GetAsync("/health");

        _ = response.EnsureSuccessStatusCode();
        Assert.NotEqual(Guid.Empty, factory.Services.GetRequiredService<CaptiveSingleton>().ScopedId);
    }

    private static WebApplicationFactory<Program> CreateHostWithCaptiveSingleton(string environment) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.ConfigureServices(services => services.AddSingleton<CaptiveSingleton>());
        });

    private static ServiceCollection CreateServices()
    {
        ServiceCollection services = new();
        services.AddSingleton<LifetimeRegistry>();
        services.AddScoped<ScopedProbe>();
        return services;
    }
}
