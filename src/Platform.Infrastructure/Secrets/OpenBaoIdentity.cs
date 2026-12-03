using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Infrastructure.Secrets;

internal sealed class BaoFailure(SecretStatus status, string reason) : Exception(reason)
{
    internal SecretStatus Status => status;
}

public sealed class OpenBaoIdentity : IDisposable
{
    private readonly HttpClient client;
    private readonly SemaphoreSlim gate = new(1);
    private readonly object lifetime = new();
    private bool retired;
    private int admittedRequests;
    private readonly string roleName;
    private readonly string roleId;
    private string? envelope;
    private string? token;
    private DateTimeOffset deadline, expires, renew;
    private static BaoFailure Reissue() => new(SecretStatus.OperatorRequired, "OPENBAO_REISSUE_REQUIRED");

    public OpenBaoIdentity(Uri address, X509Certificate2? authority, string roleName, string roleId, string? wrappingToken)
    {
        if (address.Scheme != "https" || address.UserInfo.Length != 0 || address.AbsolutePath != "/" ||
            address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new ArgumentException("Expected an HTTPS origin.", nameof(address));
        if (!Regex.IsMatch(roleName, @"\A[a-z0-9_-]{1,128}\z"))
            throw new ArgumentException("Invalid AppRole name.", nameof(roleName));
        this.roleName = roleName;
        this.roleId = roleId;
        envelope = wrappingToken;
        client = new HttpClient(CreateTransport(authority)) { BaseAddress = address };
    }

    internal static SocketsHttpHandler CreateTransport(X509Certificate2? authority)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        var policy = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
        if (authority is not null)
        {
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.Add(authority);
        }
        handler.SslOptions.CertificateChainPolicy = policy;
        return handler;
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        lock (lifetime)
        {
            if (retired) throw Reissue();
            admittedRequests++;
        }
        try
        {
            var credential = await CredentialAsync(ct);
            request.Headers.Add("X-Vault-Token", credential);
            return await client.SendAsync(request, completion, ct);
        }
        finally
        {
            lock (lifetime)
            {
                admittedRequests--;
                if (retired && admittedRequests == 0) ReleaseResources();
            }
        }
    }

    private async Task<string> CredentialAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (token is not null)
            {
                if (now >= expires || now >= deadline)
                {
                    token = null;
                    throw Reissue();
                }
                if (now >= renew)
                {
                    var renewed = await AuthAsync("auth/token/renew-self", token, new { increment = "15m" }, ct);
                    SetLease(renewed, now);
                }
                return token!;
            }

            var wrapped = envelope ?? throw Reissue();
            var lookup = await AuthAsync("sys/wrapping/lookup", wrapped, null, ct);
            var data = lookup.GetProperty("data");
            if (data.GetProperty("creation_path").GetString() != $"auth/approle/role/{roleName}/secret-id" ||
                data.GetProperty("creation_ttl").GetInt32() is <= 0 or > 300)
            {
                envelope = null;
                throw Reissue();
            }

            // Unwrap and login are single-use even when the reply is lost.
            envelope = null;
            try
            {
                var unwrapped = await AuthAsync("sys/wrapping/unwrap", wrapped, null, ct);
                var secretId = unwrapped.GetProperty("data").GetProperty("secret_id").GetString();
                var login = await AuthAsync("auth/approle/login", null, new { role_id = roleId, secret_id = secretId }, ct);
                deadline = now.AddHours(1);
                SetLease(login, now);
                return token!;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Reissue(); }
            catch (Exception ex) when (ex is BaoFailure or HttpRequestException or JsonException or
                FormatException or KeyNotFoundException or InvalidOperationException)
            {
                throw Reissue();
            }
        }
        finally { gate.Release(); }
    }

    private void SetLease(JsonElement response, DateTimeOffset now)
    {
        var auth = response.GetProperty("auth");
        var ttl = auth.GetProperty("lease_duration").GetInt32();
        var next = auth.GetProperty("client_token").GetString();
        if (ttl is <= 0 or > 900 || string.IsNullOrEmpty(next))
        {
            token = null;
            throw Reissue();
        }
        expires = now.AddSeconds(ttl);
        renew = auth.GetProperty("renewable").GetBoolean() ? now.AddSeconds(ttl / 2d) : expires;
        token = next;
    }

    private async Task<JsonElement> AuthAsync(string path, string? credential, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/" + path);
        if (credential is not null) request.Headers.Add("X-Vault-Token", credential);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            envelope = token = null;
            throw Reissue();
        }
        if (!response.IsSuccessStatusCode) throw new BaoFailure(SecretStatus.Unavailable, "OPENBAO_UNAVAILABLE");
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (retired) return;
            retired = true;
            if (admittedRequests == 0) ReleaseResources();
        }
    }

    private void ReleaseResources()
    {
        token = envelope = null;
        client.Dispose();
        gate.Dispose();
    }
}
