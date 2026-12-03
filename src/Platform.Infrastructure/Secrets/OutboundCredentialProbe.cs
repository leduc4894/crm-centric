using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.Tokens;
using Platform.Infrastructure.Integrations;

namespace Platform.Infrastructure.Secrets;

internal sealed record OutboundProofAttempt(Guid Tenant, Guid Installation, Guid Operation, long Revision, string Purpose,
    string Issuer, string Client, string Audience, string[] Scopes, Uri Receiver, byte[] ReceiverKey, string Nonce, long ExpiresAt);

internal sealed class OutboundCredentialProbe(EndpointPolicy endpoints)
{
    internal async Task<(string Reason, byte[]? ReceiptDigest)> VerifyAsync(OutboundProofAttempt attempt, ReadOnlyMemory<byte> secret, CancellationToken ct,
        Func<long,CancellationToken,Task<bool>>? recordObservedExpiry = null)
    {
        var remaining = DateTimeOffset.FromUnixTimeSeconds(attempt.ExpiresAt) - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return ("OUTBOUND_ATTEMPT_EXPIRED", null);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(remaining < TimeSpan.FromSeconds(15) ? remaining : TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        try
        {
            var issuer = new Uri(attempt.Issuer);
            var discovery = new Uri(attempt.Issuer.TrimEnd('/') + "/.well-known/openid-configuration");
            using var metadata = JsonDocument.Parse(await endpoints.FetchDiscoveryAsync(discovery, [issuer], 65536, token));
            if (metadata.RootElement.GetProperty("issuer").GetString() != attempt.Issuer) return ("OUTBOUND_ISSUER_INVALID", null);
            var jwks = new Uri(metadata.RootElement.GetProperty("jwks_uri").GetString()!);
            var grantEndpoint = new Uri(metadata.RootElement.GetProperty("token_endpoint").GetString()!);
            endpoints.RequireOrigin(grantEndpoint, [issuer]);
            var keyBytes = await endpoints.FetchDiscoveryAsync(jwks, [issuer], 65536, token);
            var keys = new JsonWebKeySet(Encoding.UTF8.GetString(keyBytes)).GetSigningKeys();
            var scopes = attempt.Scopes.Order(StringComparer.Ordinal).ToArray();
            using var grant = new HttpRequestMessage(HttpMethod.Post, grantEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = attempt.Client,
                    ["client_secret"] = new UTF8Encoding(false, true).GetString(secret.Span),
                    ["scope"] = string.Join(' ', scopes)
                })
            };
            using var handler = endpoints.CreateHandler();
            handler.MaxResponseDrainSize = 0;
            using var http = new HttpClient(handler);
            using var granted = await PostAsync(http, grant, 32768, token);
            if (granted is null) return ("OUTBOUND_GRANT_UNCONFIRMED", null);
            var body = granted.RootElement;
            if (body.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)
                || !string.Equals(body.GetProperty("token_type").GetString(), "Bearer", StringComparison.OrdinalIgnoreCase))
                return ("OUTBOUND_TOKEN_INVALID", null);
            var bearer = body.GetProperty("access_token").GetString();
            if (bearer is null || await OutboundAccessToken.VerifiedExpiryAsync(bearer, keys, attempt.Issuer, attempt.Client, attempt.Audience, scopes) is not long exp)
                return ("OUTBOUND_TOKEN_INVALID", null);
            if (recordObservedExpiry != null && !await recordObservedExpiry(exp,token))
                return ("OUTBOUND_PROOF_STALE", null);
            var target = new Uri(attempt.Receiver, "/.well-known/crm-outbound-credential/v1");
            endpoints.RequireOrigin(target, [attempt.Receiver]);
            var request = new JsonObject
            {
                ["version"] = 1,
                ["operationId"] = attempt.Operation.ToString(),
                ["enrollmentRevision"] = attempt.Revision,
                ["nonce"] = attempt.Nonce,
                ["expiresAt"] = attempt.ExpiresAt
            };
            using var probe = new HttpRequestMessage(HttpMethod.Post, target) { Content = JsonContent.Create(request) };
            probe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var response = await PostAsync(http, probe, 16384, token);
            if (response is null) return ("OUTBOUND_RECEIVER_UNCONFIRMED", null);
            var receipt = JsonObject.Create(response.RootElement);
            request["tenantId"] = attempt.Tenant.ToString();
            request["installationId"] = attempt.Installation.ToString();
            request["purpose"] = attempt.Purpose;
            request["issuer"] = attempt.Issuer;
            request["clientId"] = attempt.Client;
            request["audience"] = attempt.Audience;
            request["scopes"] = JsonSerializer.SerializeToNode(scopes);
            request["tokenSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(bearer)));
            return receipt is not null && OutboundReceiverReceipt.Verify(receipt, request, attempt.ReceiverKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                ? ("OUTBOUND_PROOF_VERIFIED", SHA256.HashData(Encoding.UTF8.GetBytes(response.RootElement.GetRawText()))) : ("OUTBOUND_RECEIPT_INVALID", null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ("OUTBOUND_PROOF_UNCONFIRMED", null); }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or InvalidOperationException
            or ArgumentException or FormatException or KeyNotFoundException or SecurityTokenException)
        { return ("OUTBOUND_PROOF_UNCONFIRMED", null); }
    }

    private static async Task<JsonDocument?> PostAsync(HttpClient http, HttpRequestMessage request, int limit, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > limit
            || response.Content.Headers.ContentEncoding.Count != 0
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return null;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[limit + 1];
        try
        {
            var read = await input.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            return read > limit ? null : JsonDocument.Parse(buffer.AsSpan(0, read).ToArray());
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}
