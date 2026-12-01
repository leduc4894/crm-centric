using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.JsonWebTokens;
using NSec.Cryptography;
using System.Security.Cryptography;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Integration.Fixtures;
using Microsoft.IdentityModel.Tokens;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class OutboundIssuerTests
{
    [Fact]
    public async Task Keycloak_client_credentials_bind_exact_scope_audience_issuer_and_client()
    {
        const string clientId = "panel-registration", audience = "independent-panel", scope = "panel.read";
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var realm = JsonSerializer.SerializeToUtf8Bytes(new
        {
            realm = "outbound",
            enabled = true,
            defaultDefaultClientScopes = Array.Empty<string>(),
            defaultOptionalClientScopes = Array.Empty<string>(),
            clientScopes = new[] { new { name = scope, protocol = "openid-connect",
                attributes = new Dictionary<string,string> { ["include.in.token.scope"] = "true" } } },
            clients = new[] { new { clientId, secret, publicClient = false, enabled = true, protocol = "openid-connect",
                serviceAccountsEnabled = true, standardFlowEnabled = false, directAccessGrantsEnabled = false,
                fullScopeAllowed = false, defaultClientScopes = Array.Empty<string>(), optionalClientScopes = new[] { scope },
                protocolMappers = new[] { new { name = "receiver", protocol = "openid-connect",
                    protocolMapper = "oidc-audience-mapper", config = new Dictionary<string,string>
                    { ["included.custom.audience"] = audience, ["access.token.claim"] = "true" } } }
            } }
        });
        var builder = new ContainerBuilder(ContainerImages.Pins["KEYCLOAK_IMAGE"])
            .WithPortBinding(8080, true)
            .WithEnvironment("KC_HOSTNAME", "https://demo.example.net")
            .WithResourceMapping(realm, "/opt/keycloak/data/import/outbound-realm.json")
            .WithCommand("start-dev", "--import-realm")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080)
                .ForPath("/realms/outbound/.well-known/openid-configuration")));
        if (Environment.GetEnvironmentVariable("CI_RESOURCE_OWNER") is { } owner)
            builder = builder.WithLabel("io.crm-centric.ci-owner", owner);
        await using var keycloak = builder.Build();
        await keycloak.StartAsync();
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var loopback = $"http://{keycloak.Hostname}:{keycloak.GetMappedPublicPort(8080)}/realms/outbound";
        using var grant = await http.PostAsync(loopback + "/protocol/openid-connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_secret"] = secret,
                ["scope"] = scope
            }));
        Assert.True(grant.IsSuccessStatusCode);
        using var payload = await grant.Content.ReadFromJsonAsync<JsonDocument>();
        var token = payload!.RootElement.GetProperty("access_token").GetString()!;
        var keys = new JsonWebKeySet(await http.GetStringAsync(loopback + "/protocol/openid-connect/certs")).GetSigningKeys();
        const string issuer = "https://demo.example.net/realms/outbound";
        Assert.True(await OutboundAccessToken.VerifyAsync(token, keys, issuer, clientId, audience, [scope]));
        Assert.False(await OutboundAccessToken.VerifyAsync(token, keys, issuer, clientId, "another", [scope]));
        Assert.False(await OutboundAccessToken.VerifyAsync(token, keys, issuer, "another", audience, [scope]));
        Assert.False(await OutboundAccessToken.VerifyAsync(token, keys, issuer + "/another", clientId, audience, [scope]));
        Assert.False(await OutboundAccessToken.VerifyAsync(token, keys, issuer, clientId, audience, ["admin"]));

        var tenant = Guid.NewGuid();
        var installation = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var expiry = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds();
        using var signingKey = Key.Create(SignatureAlgorithm.Ed25519);
        var registration = new OutboundProofAttempt(tenant, installation, operation, 1, "panel", issuer, clientId,
            audience, [scope], ManifestHttpsFixture.Source, signingKey.PublicKey.Export(KeyBlobFormat.RawPublicKey), nonce, expiry);
        await using var receiver = new ManifestHttpsFixture(async context =>
        {
            if (context.Request.Path.Value!.StartsWith("/realms/outbound/", StringComparison.Ordinal))
            {
                var path = context.Request.Path.Value["/realms/outbound".Length..];
                using var forward = new HttpRequestMessage(new HttpMethod(context.Request.Method), loopback + path);
                if (context.Request.Method == "POST")
                {
                    forward.Content = new StreamContent(context.Request.Body);
                    forward.Content.Headers.ContentType = new("application/x-www-form-urlencoded");
                }
                using var result = await http.SendAsync(forward);
                context.Response.StatusCode = (int)result.StatusCode;
                context.Response.ContentType = "application/json";
                await result.Content.CopyToAsync(context.Response.Body);
                return;
            }
            if (context.Request.Path != "/.well-known/crm-outbound-credential/v1") { context.Response.StatusCode = 404; return; }
            var authorization = context.Request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal)) { context.Response.StatusCode = 401; return; }
            var bearer = authorization[7..];
            var identity = await new JsonWebTokenHandler().ValidateTokenAsync(bearer, new TokenValidationParameters
            {
                ValidIssuer = issuer,
                ValidAudience = audience,
                IssuerSigningKeys = keys,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ClockSkew = TimeSpan.Zero,
                LogValidationExceptions = false
            });
            if (!identity.IsValid || identity.SecurityToken is not JsonWebToken verified
                || verified.GetClaim("azp").Value != clientId || verified.GetClaim("scope").Value != scope)
            { context.Response.StatusCode = 403; return; }
            var request = (await JsonNode.ParseAsync(context.Request.Body))!.AsObject();
            if (request.Count != 5 || (int)request["version"]! != 1 || (long)request["enrollmentRevision"]! != 1
                || (long)request["expiresAt"]! <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            { context.Response.StatusCode = 400; return; }
            var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(bearer)));
            var unsigned = new JsonObject
            {
                ["version"] = 1,
                ["operationId"] = request["operationId"]!.DeepClone(),
                ["tenantId"] = tenant.ToString(),
                ["installationId"] = installation.ToString(),
                ["enrollmentRevision"] = 1L,
                ["purpose"] = "panel",
                ["issuer"] = issuer,
                ["clientId"] = clientId,
                ["audience"] = audience,
                ["scopes"] = new JsonArray(scope),
                ["nonce"] = request["nonce"]!.DeepClone(),
                ["tokenSha256"] = digest,
                ["expiresAt"] = request["expiresAt"]!.DeepClone()
            };
            var lines = new[] {"crm-outbound-receipt-v1",(string)unsigned["operationId"]!,tenant.ToString(),installation.ToString(),
                ((long)unsigned["enrollmentRevision"]!).ToString(),"panel",issuer,clientId,audience,scope,(string)unsigned["nonce"]!,
                digest,((long)unsigned["expiresAt"]!).ToString(),""};
            unsigned["signature"] = Base64UrlEncoder.Encode(SignatureAlgorithm.Ed25519.Sign(signingKey, Encoding.ASCII.GetBytes(string.Join('\n', lines))));
            await context.Response.WriteAsJsonAsync(unsigned);
        });
        await receiver.StartAsync();
        var probe = new OutboundCredentialProbe(receiver.Policy());
        Assert.Equal("OUTBOUND_PROOF_VERIFIED", await probe.VerifyAsync(registration, Encoding.UTF8.GetBytes(secret), default));
        Assert.Equal("OUTBOUND_RECEIPT_INVALID", await probe.VerifyAsync(registration with { Tenant = Guid.NewGuid() }, Encoding.UTF8.GetBytes(secret), default));
    }
}
