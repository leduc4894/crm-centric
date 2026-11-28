using System.Net;
using System.Net.Http.Headers;
using Integration.Fixtures;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Platform.Api.Identity;
using Xunit;

namespace Integration;

public sealed class InstallationAccessTokenTests
{
    private sealed class Evidence(bool verified) : IInstallationIssuerEvidence
    {
        public bool IsVerified(string issuer) => verified;
    }
    private sealed class Probe : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuation) =>
            {
                if (context.Request.Path != "/test-installation-auth") { await continuation(); return; }
                context.SetEndpoint(new Endpoint(_ => Task.CompletedTask,
                    new EndpointMetadataCollection(new RequireInstallationAccessToken()), "installation-auth-probe"));
                var auth = await context.AuthenticateAsync();
                if (!auth.Succeeded) { await context.ChallengeAsync(); return; }
                context.Response.StatusCode = 204;
            });
            next(app);
        };
    }

    private static ApiFactory Factory(FakeOidcIssuer issuer) => new(new Dictionary<string, string?>
    {
        ["ConnectionStrings:Platform"] = "Host=localhost;Database=unused;Username=unused",
        ["Oidc:Issuer"] = issuer.Issuer.AbsoluteUri, ["Oidc:Audience"] = "crm-api",
        ["Oidc:MetadataAddress"] = new Uri(issuer.Issuer, ".well-known/openid-configuration").AbsoluteUri,
        ["Oidc:AllowHttpLoopback"] = "true"
    });

    [Fact]
    public async Task Signed_access_profile_requires_verified_issuer_and_unique_claims()
    {
        await using var issuer = await FakeOidcIssuer.StartAsync();
        await using var other = await FakeOidcIssuer.StartAsync();
        await using var baseFactory = Factory(issuer);
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IInstallationIssuerEvidence>(new Evidence(true));
                services.AddTransient<IStartupFilter, Probe>();
            });
        });
        using var client = factory.CreateClient();
        async Task<HttpStatusCode> Send(FakeTokenOptions options)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/test-installation-auth");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(options));
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.NoContent, await Send(new() { Scope = "integrations.install" }));
        // A well-formed token without the permission remains authenticated;
        // the endpoint authorization layer must return 403 for missing scope.
        Assert.Equal(HttpStatusCode.NoContent, await Send(new()));
        foreach (var options in new[]
        {
            new FakeTokenOptions { PayloadType = "ID", Scope = "integrations.install" },
            new FakeTokenOptions { PayloadType = null, Scope = "integrations.install" },
            new FakeTokenOptions { Subject = "", Scope = "integrations.install" },
            new FakeTokenOptions { Scope = "integrations.install  other" },
            new FakeTokenOptions { IssuerOverride = other.Issuer.AbsoluteUri, Scope = "integrations.install" },
            new FakeTokenOptions { Audience = "other", Scope = "integrations.install" },
            new FakeTokenOptions { Expires = DateTimeOffset.UtcNow.AddMinutes(-1), Scope = "integrations.install" },
            new FakeTokenOptions { DuplicateClaim = "iss", Scope = "integrations.install" },
            new FakeTokenOptions { DuplicateClaim = "sub", Scope = "integrations.install" },
            new FakeTokenOptions { DuplicateClaim = "aud", Scope = "integrations.install" },
            new FakeTokenOptions { DuplicateClaim = "scope", Scope = "integrations.install" },
            new FakeTokenOptions { DuplicateClaim = "exp", Scope = "integrations.install" },
            new FakeTokenOptions { DuplicateClaim = "iat", Scope = "integrations.install" },
            new FakeTokenOptions { DuplicatePayloadType = true, Scope = "integrations.install" }
        }) Assert.Equal(HttpStatusCode.Unauthorized, await Send(options));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_verified_issuer_evidence_fails_closed(bool registerNegativeEvidence)
    {
        await using var issuer = await FakeOidcIssuer.StartAsync();
        await using var baseFactory = Factory(issuer);
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                if (registerNegativeEvidence) services.AddSingleton<IInstallationIssuerEvidence>(new Evidence(false));
                services.AddTransient<IStartupFilter, Probe>();
            });
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/test-installation-auth");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.IssueToken(new() { Scope = "integrations.install" }));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
