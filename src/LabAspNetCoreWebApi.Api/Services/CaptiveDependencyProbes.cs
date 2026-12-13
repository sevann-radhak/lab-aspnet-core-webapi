namespace LabAspNetCoreWebApi.Api.Services;

// Teaching types for the captive dependency test. They are NOT registered in Program.cs:
// registering CaptiveSingleton would make the app fail to start in Development, which is the point.

/// <summary>
/// Defect: a singleton that receives a scoped service in its constructor.
/// The scoped instance is captured for the whole process lifetime.
/// </summary>
public sealed class CaptiveSingleton(ScopedProbe scoped)
{
    public Guid ScopedId => scoped.InstanceId;
}

/// <summary>
/// Fix: the singleton keeps IServiceScopeFactory and opens a scope at the point of use.
/// </summary>
public sealed class ScopeFactorySingleton(IServiceScopeFactory scopeFactory)
{
    public Guid ReadScopedId()
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ScopedProbe>().InstanceId;
    }
}
