using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Text.Json;

namespace Platform.Infrastructure.Integrations;

internal sealed record ChallengeReply(string? Reason, byte[] Body, TimeSpan? RetryAfter = null);

public sealed partial class EndpointPolicy
{
    internal async Task<ChallengeReply> PostChallengeAsync(InstallationChallenge challenge, CancellationToken cancellation)
    {
        if (challenge.Validate(DateTimeOffset.UtcNow.ToUnixTimeSeconds()) is { } invalid) return new(invalid, []);
        var origin = new Uri(challenge.Origin);
        var target = new Uri(origin, "/.well-known/crm-installation-challenge/v1");
        RequireOrigin(target, [origin]);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(challenge, JsonSerializerOptions.Web);
        if (bytes.Length > 4096) return new("CHALLENGE_BINDING_INVALID", []);

        using var handler = CreateHandler();
        handler.MaxResponseDrainSize = 0;
        var certificateRejected = false;
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, errors) =>
        {
            certificateRejected = errors != SslPolicyErrors.None;
            return !certificateRejected;
        };
        using var client = new HttpClient(handler);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var remaining = DateTimeOffset.FromUnixTimeSeconds(challenge.ExpiresAt) - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return new("CHALLENGE_EXPIRED", []);
        deadline.CancelAfter(remaining < TimeSpan.FromSeconds(5) ? remaining : TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode == 429 || (int)response.StatusCode is >= 500 and <= 599)
            {
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
                return new("CHALLENGE_RETRY_PENDING", [], delay);
            }
            if (response.StatusCode != HttpStatusCode.OK) return new("CHALLENGE_ENDPOINT_REJECTED", []);
            var headers = response.Content.Headers;
            if (headers.ContentEncoding.Count != 0 || headers.ContentLength > 4096 ||
                !string.Equals(headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
                headers.ContentType.Parameters.Count > 1 || headers.ContentType.Parameters.Any(parameter =>
                    !string.Equals(parameter.Name, "charset", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(parameter.Value?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)))
                return new("CHALLENGE_RESPONSE_INVALID", []);
            using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[4097];
            var count = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, deadline.Token);
            return count > 4096 ? new("CHALLENGE_RESPONSE_INVALID", []) : new(null, buffer[..count]);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return new("CHALLENGE_RETRY_PENDING", []); }
        catch (HttpRequestException) when (certificateRejected) { return new("INSTALLATION_TLS_CERTIFICATE_INVALID", []); }
        catch (HttpRequestException error)
        {
            for (Exception? cause = error; cause != null; cause = cause.InnerException)
                if (cause.Message == "ENDPOINT_ADDRESS_DENIED") return new("ENDPOINT_ADDRESS_DENIED", []);
            return new("CHALLENGE_RETRY_PENDING", []);
        }
        catch (IOException) { return new("CHALLENGE_RETRY_PENDING", []); }
    }
}
