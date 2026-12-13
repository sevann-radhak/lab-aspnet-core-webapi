using System.ComponentModel;

namespace LabAspNetCoreWebApi.Api;

public sealed class LabJwtOptions
{
    public const string SectionName = "Jwt";

    [Description("Value the API accepts in the token iss claim.")]
    public string Issuer { get; set; } = "lab-aspnet-core-webapi";

    [Description("Value the API accepts in the token aud claim.")]
    public string Audience { get; set; } = "lab-clients";

    [Description("HMAC key for this lab only. Never reuse it outside the repository.")]
    public string SigningKey { get; set; } = "lab-only-dev-signing-key-min-32-chars!";
}

public sealed class LabFeatureOptions
{
    public const string SectionName = "Features";

    [Description("When false, the timing middleware writes no per-request log line. Read at startup through IOptions.")]
    public bool EnableVerboseTiming { get; set; } = true;

    [Description("Sample value used to show that IOptions returns the startup snapshot.")]
    public string SampleFlag { get; set; } = "wave-1";
}

public sealed class LabRateLimitOptions
{
    public const string SectionName = "RateLimiting";

    [Description("Requests allowed to POST /lab/token per client IP in one window. Must be greater than zero.")]
    public int TokenPermitLimit { get; set; } = 10;

    [Description("Length of the fixed window in seconds. Must be greater than zero.")]
    public int TokenWindowSeconds { get; set; } = 60;
}
