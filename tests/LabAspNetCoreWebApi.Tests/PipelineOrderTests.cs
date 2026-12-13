using LabAspNetCoreWebApi.Api;
using LabAspNetCoreWebApi.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace LabAspNetCoreWebApi.Tests;

/// <summary>
/// The same protected endpoint and the same valid token. Only the middleware registration changes.
/// The order used by Program.cs is covered by ApiSmokeTests.Secure_endpoint_requires_token_then_succeeds.
/// </summary>
public class PipelineOrderTests
{
    private static readonly LabJwtOptions Jwt = new();

    [Fact]
    public async Task Valid_token_is_accepted_when_authentication_runs_before_authorization()
    {
        HttpStatusCode status = await CallProtectedEndpointAsync(app =>
        {
            _ = app.UseAuthentication();
            _ = app.UseAuthorization();
        });

        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task Valid_token_is_rejected_when_authorization_runs_before_authentication()
    {
        HttpStatusCode status = await CallProtectedEndpointAsync(app =>
        {
            _ = app.UseAuthorization();
            _ = app.UseAuthentication();
        });

        // The token is valid, but nobody has read it yet when the policy is evaluated.
        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task WebApplication_adds_authentication_when_the_call_is_missing()
    {
        // Deleting UseAuthentication does not break the pipeline: WebApplication adds it at the start
        // when authentication services are registered. The defect is the wrong order, not the missing line.
        HttpStatusCode status = await CallProtectedEndpointAsync(app => app.UseAuthorization());

        Assert.Equal(HttpStatusCode.OK, status);
    }

    private static async Task<HttpStatusCode> CallProtectedEndpointAsync(Action<WebApplication> useMiddleware)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddAuthorization();
        _ = builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options => options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = Jwt.Issuer,
                ValidAudience = Jwt.Audience,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Jwt.SigningKey)),
            });

        await using WebApplication app = builder.Build();
        useMiddleware(app);
        _ = app.MapGet("/protected", () => "ok").RequireAuthorization();
        await app.StartAsync();

        using HttpClient client = app.GetTestClient();
        string token = new TokenService(Options.Create(Jwt)).CreateToken("lab-user", "reader");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage response = await client.GetAsync("/protected");
        return response.StatusCode;
    }
}
