using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Platform.Infrastructure.Integration;

internal sealed record VaultSecretBinding(Guid OperationId,Guid GenerationId,string Purpose,string Fingerprint)
{
    public override string ToString() => nameof(VaultSecretBinding);
}

internal enum VaultCreateResult { Created, Rejected }
internal enum VaultRetirementObservation { Present, Retired }

internal sealed record VaultReplayWitness(VaultKv2SecretStore Store,Guid PrimaryCluster,Guid IndependentCluster,string PrimaryPin,string IndependentPin);

// Evidence only: a deployment must establish that this Vault's clock and
// durable state are independent and trusted. It never grants authorization.
internal sealed class VaultReplayTimeEvidence(Guid receiver,Guid check,DateTimeOffset serverTime,long started)
{
    private int consumed;
    internal Guid CheckId => check;
    internal DateTimeOffset ServerTime => serverTime;
    internal bool TryTake(Guid expectedReceiver,Guid expectedCheck,DateTimeOffset localNow)
    {
        if (Interlocked.CompareExchange(ref consumed,2,0)!=0) return false;
        if (expectedReceiver!=receiver || expectedCheck!=check || !Fresh(localNow)) return false;
        Volatile.Write(ref consumed,1); return true;
    }
    internal bool IsFreshForCommit(DateTimeOffset localNow) => Volatile.Read(ref consumed)==1 && Fresh(localNow);
    private bool Fresh(DateTimeOffset localNow) => Stopwatch.GetElapsedTime(started)<TimeSpan.FromSeconds(3) &&
        localNow-serverTime>=TimeSpan.FromSeconds(-2) && localNow-serverTime<=TimeSpan.FromSeconds(3);
    public override string ToString() => nameof(VaultReplayTimeEvidence);
}

internal sealed class VaultSecretException(string reason,Guid correlationId) : Exception(reason)
{
    internal string Reason { get; }=reason;
    internal Guid CorrelationId { get; }=correlationId;
}

internal sealed class VaultSecret : IDisposable
{
    private byte[]? bytes;
    internal VaultSecret(byte[] bytes) => this.bytes=bytes;
    internal ReadOnlyMemory<byte> Bytes => bytes ?? throw new ObjectDisposedException(nameof(VaultSecret));
    public void Dispose() { var value=Interlocked.Exchange(ref bytes,null); if (value is not null) CryptographicOperations.ZeroMemory(value); }
    public override string ToString() => nameof(VaultSecret);
}

// Unregistered reference adapter. The caller owns durable intent, role-scoped
// credentials, authoritative reconciliation and receiver delivery. A rejected
// write is not evidence that the path is absent; no retry or key regeneration
// occurs here. Production callers must use verified TLS and trusted DNS/network.
internal sealed class VaultKv2SecretStore : IDisposable
{
    private const int ResponseLimit=16384;
    private readonly HttpClient client;
    private readonly string mount;
    private readonly Func<CancellationToken,Task>? beforeFixtureCreate;

    private VaultKv2SecretStore(HttpClient client,string mount) { this.client=client; this.mount=mount; }

    internal static VaultKv2SecretStore CreatePinned(Uri endpoint,string mount,string token,IReadOnlyCollection<string> allowedOrigins,
        IReadOnlyCollection<IPNetwork> privateNetworks,Func<string,CancellationToken,Task<IPAddress[]>> resolve,X509Certificate2? fixtureRoot=null)
    {
        if (endpoint is null || allowedOrigins is null || privateNetworks is null || resolve is null ||
            (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) || !endpoint.IsAbsoluteUri || endpoint.Scheme!=Uri.UriSchemeHttps ||
            endpoint.UserInfo.Length!=0 || endpoint.AbsolutePath!="/" || endpoint.Query.Length!=0 || endpoint.Fragment.Length!=0 ||
            !Regex.IsMatch(mount ?? "","\\A[a-z][a-z0-9_-]{0,63}\\z",RegexOptions.CultureInvariant) || string.IsNullOrWhiteSpace(token) ||
            token.Length>4096 || token.Any(c => c is '\r' or '\n' or '\0')) throw Failure("VAULT_CONFIGURATION_INVALID");
        try
        {
            if (!InstallationEgressPolicyProfile.Validate(allowedOrigins).Contains(InstallationManifestProjection.Origin(endpoint),StringComparer.Ordinal))
                throw Failure("VAULT_CONFIGURATION_INVALID");
            IPNetwork[] permitted=[IPNetwork.Parse("10.0.0.0/8"),IPNetwork.Parse("172.16.0.0/12"),IPNetwork.Parse("192.168.0.0/16"),IPNetwork.Parse("fc00::/7")];
            if (privateNetworks.Count>256 || privateNetworks.Any(network => !permitted.Any(range => network.PrefixLength>=range.PrefixLength && range.Contains(network.BaseAddress))))
                throw Failure("VAULT_CONFIGURATION_INVALID");
            var policy=new FetchPolicy(endpoint,operatorPrivateNetworks:privateNetworks); policy.Validate(endpoint);
            var chain=new X509ChainPolicy { DisableCertificateDownloads=true,RevocationMode=fixtureRoot is null ? X509RevocationMode.Offline : X509RevocationMode.NoCheck,
                VerificationFlags=X509VerificationFlags.NoFlag,ApplicationPolicy={new Oid("1.3.6.1.5.5.7.3.1")} };
            if (fixtureRoot is not null) { chain.TrustMode=X509ChainTrustMode.CustomRootTrust; chain.CustomTrustStore.Add(fixtureRoot); }
            var handler=new SocketsHttpHandler {
                AllowAutoRedirect=false,UseProxy=false,UseCookies=false,ActivityHeadersPropagator=null,MaxResponseHeadersLength=16,
                PooledConnectionLifetime=TimeSpan.Zero,ConnectTimeout=TimeSpan.FromSeconds(5),
                SslOptions=new SslClientAuthenticationOptions { CertificateChainPolicy=chain,AllowTlsResume=false },
                ConnectCallback=async (context,ct) => {
                    if (!string.Equals(context.DnsEndPoint.Host,endpoint.IdnHost,StringComparison.OrdinalIgnoreCase) || context.DnsEndPoint.Port!=endpoint.Port)
                        throw new InvalidOperationException("VAULT_UNAVAILABLE");
                    var addresses=IPAddress.TryParse(endpoint.Host,out var literal) ? [literal] : await resolve(endpoint.IdnHost,ct);
                    if (addresses.Length==0 || addresses.Any(address => !policy.Allows(address))) throw new InvalidOperationException("VAULT_UNAVAILABLE");
                    var socket=new Socket(addresses[0].AddressFamily,SocketType.Stream,ProtocolType.Tcp);
                    try { await socket.ConnectAsync(new IPEndPoint(addresses[0],endpoint.Port),ct); return new NetworkStream(socket,ownsSocket:true); }
                    catch { socket.Dispose(); throw; }
                }
            };
            var http=new HttpClient(handler) { BaseAddress=endpoint,Timeout=TimeSpan.FromSeconds(10) };
            if (!http.DefaultRequestHeaders.TryAddWithoutValidation("X-Vault-Token",token)) { http.Dispose(); throw Failure("VAULT_CONFIGURATION_INVALID"); }
            return new VaultKv2SecretStore(http,mount);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or ManifestFetchException) { throw Failure("VAULT_CONFIGURATION_INVALID"); }
    }

    internal VaultKv2SecretStore(Uri endpoint,string mount,string token,bool allowInsecureLoopback=false,Func<CancellationToken,Task>? beforeFixtureCreate=null)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.UserInfo.Length!=0 || endpoint.Query.Length!=0 || endpoint.Fragment.Length!=0 ||
            endpoint.AbsolutePath!="/" || !Regex.IsMatch(mount,"\\A[a-z][a-z0-9_-]{0,63}\\z",RegexOptions.CultureInvariant) ||
            string.IsNullOrWhiteSpace(token) || token.Length>4096 || token.Any(c => c is '\r' or '\n' or '\0')) throw Failure("VAULT_CONFIGURATION_INVALID");
        var insecure=endpoint.Scheme==Uri.UriSchemeHttp && allowInsecureLoopback && IPAddress.TryParse(endpoint.Host,out var address) && IPAddress.IsLoopback(address);
        if (endpoint.Scheme!=Uri.UriSchemeHttps && !insecure) throw Failure("VAULT_CONFIGURATION_INVALID");
        if (beforeFixtureCreate is not null && !insecure) throw Failure("VAULT_CONFIGURATION_INVALID");
        this.beforeFixtureCreate=beforeFixtureCreate;
        this.mount=mount;
        var handler=new SocketsHttpHandler { AllowAutoRedirect=false,UseProxy=false,ConnectTimeout=TimeSpan.FromSeconds(5),ActivityHeadersPropagator=null };
        client=new HttpClient(handler) { BaseAddress=endpoint,Timeout=TimeSpan.FromSeconds(10) };
        if (!client.DefaultRequestHeaders.TryAddWithoutValidation("X-Vault-Token",token)) { client.Dispose(); throw Failure("VAULT_CONFIGURATION_INVALID"); }
    }

    internal async Task<string> ReadProviderPinAsync(CancellationToken ct) => (await ReadProviderIdentityAsync(ct)).Pin;

    private async Task<(Guid Cluster,string Pin)> ReadProviderIdentityAsync(CancellationToken ct)
    {
        const string reason="VAULT_IDENTITY_UNAVAILABLE";
        async Task<JsonDocument> Get(string path)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,path);
            using var response=await SendAsync(request,reason,ct);
            if (response.StatusCode!=HttpStatusCode.OK) throw Failure(reason);
            var bytes=await ReadBoundedAsync(response,reason,ct);
            try { return JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false, MaxDepth=12 }); }
            catch (JsonException) { throw Failure(reason); }
        }
        using var health=await Get("v1/sys/health");
        using var route=await Get($"v1/sys/internal/ui/mounts/{mount}");
        try
        {
            var data=route.RootElement.GetProperty("data");
            var cluster=health.RootElement.GetProperty("cluster_id").GetGuid();
            var engine=data.GetProperty("uuid").GetGuid();
            var accessor=data.GetProperty("accessor").GetString();
            if (cluster==Guid.Empty || engine==Guid.Empty || string.IsNullOrWhiteSpace(accessor) ||
                data.GetProperty("type").GetString()!="kv" || data.GetProperty("options").GetProperty("version").GetString()!="2" ||
                data.GetProperty("path").GetString()!=mount+"/") throw Failure(reason);
            var descriptor=JsonSerializer.SerializeToUtf8Bytes(new[] { "crm-vault-provider-v1",client.BaseAddress!.GetLeftPart(UriPartial.Authority),
                mount,cluster.ToString("D"),engine.ToString("D"),accessor });
            return (cluster,Convert.ToHexStringLower(SHA256.HashData(descriptor)));
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or KeyNotFoundException) { throw Failure(reason); }
    }

    internal async Task<VaultCreateResult> CreateAsync(VaultSecretBinding binding,ReadOnlyMemory<byte> key,CancellationToken ct)
    {
        var path=PathFor(binding);
        if (key.Length!=32) throw Failure("VAULT_CONFIGURATION_INVALID");
        ct.ThrowIfCancellationRequested();
        using var body=new MemoryStream();
        using (var writer=new Utf8JsonWriter(body))
        {
            writer.WriteStartObject(); writer.WritePropertyName("options"); writer.WriteStartObject(); writer.WriteNumber("cas",0); writer.WriteEndObject();
            writer.WritePropertyName("data"); writer.WriteStartObject();
            writer.WriteString("operationId",binding.OperationId.ToString("D")); writer.WriteString("generationId",binding.GenerationId.ToString("D"));
            writer.WriteString("purpose",binding.Purpose); writer.WriteString("fingerprint",binding.Fingerprint); writer.WriteBase64String("key",key.Span);
            writer.WriteEndObject(); writer.WriteEndObject();
        }
        var bytes=body.ToArray();
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,$"v1/{mount}/data/{path}");
            request.Content=new ByteArrayContent(bytes); request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            if (beforeFixtureCreate is not null) await beforeFixtureCreate(ct);
            using var response=await SendAsync(request,"VAULT_CREATE_UNKNOWN",ct);
            if (response.StatusCode==HttpStatusCode.BadRequest) return VaultCreateResult.Rejected;
            if (!response.IsSuccessStatusCode) throw Failure("VAULT_CREATE_UNKNOWN");
            var responseBytes=await ReadBoundedAsync(response,"VAULT_CREATE_UNKNOWN",ct);
            try
            {
                using var json=JsonDocument.Parse(responseBytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
                var data=json.RootElement.GetProperty("data");
                if (data.GetProperty("version").GetInt64()!=1 || data.GetProperty("destroyed").GetBoolean() || data.GetProperty("deletion_time").GetString()!="")
                    throw Failure("VAULT_CREATE_UNKNOWN");
                return VaultCreateResult.Created;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { throw Failure("VAULT_CREATE_UNKNOWN"); }
            finally { CryptographicOperations.ZeroMemory(responseBytes); }
        }
        catch (OperationCanceledException) { throw Failure("VAULT_CREATE_UNKNOWN"); }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (body.TryGetBuffer(out var buffer)) CryptographicOperations.ZeroMemory(buffer.AsSpan());
        }
    }

    // A create-only reservation in an independently operated Vault. This
    // primitive alone is not an authorization decision or a trusted clock.
    // Unknown outcomes and duplicate reservations must never grant access.
    internal async Task<VaultCreateResult> ReserveAuthorizationCheckAsync(Guid receiver,Guid check,CancellationToken ct) =>
        (await ReserveAuthorizationCheckCoreAsync(receiver,check,ct)).result;

    internal async Task<VaultReplayTimeEvidence?> ReserveAuthorizationCheckWithTimeAsync(Guid receiver,Guid check,CancellationToken ct)
    {
        var started=Stopwatch.GetTimestamp();
        var (result,time)=await ReserveAuthorizationCheckCoreAsync(receiver,check,ct);
        if (result!=VaultCreateResult.Created) return null;
        if (time is null || Stopwatch.GetElapsedTime(started)>=TimeSpan.FromSeconds(3)) throw Failure("VAULT_REPLAY_UNKNOWN");
        return new VaultReplayTimeEvidence(receiver,check,time.Value,started);
    }

    // The witness claim is irrevocable even if the primary write, clock check or response is lost.
    // Store identities are pinned by an external operator; different IDs alone do not prove independent custody.
    internal async Task<VaultReplayTimeEvidence?> ReserveWitnessedAuthorizationCheckAsync(VaultReplayWitness witness,
        Guid receiver,Guid check,CancellationToken ct)
    {
        if (witness.PrimaryCluster==Guid.Empty || witness.IndependentCluster==Guid.Empty ||
            witness.PrimaryCluster==witness.IndependentCluster || receiver==Guid.Empty || check==Guid.Empty) return null;
        async Task<bool> ProfilesMatch() =>
            await ReadProviderIdentityAsync(ct)==(witness.PrimaryCluster,witness.PrimaryPin) &&
            await witness.Store.ReadProviderIdentityAsync(ct)==(witness.IndependentCluster,witness.IndependentPin) &&
            await ReplayPolicyIsSafeAsync(receiver,check,ct) && await witness.Store.ReplayPolicyIsSafeAsync(receiver,check,ct);
        if (!await ProfilesMatch() || await witness.Store.ReserveAuthorizationCheckAsync(receiver,check,ct)!=VaultCreateResult.Created)
            return null;
        var evidence=await ReserveAuthorizationCheckWithTimeAsync(receiver,check,ct);
        return evidence is not null && await ProfilesMatch() ? evidence : null;
    }

    // The token may create a replay reservation but must not remove its
    // metadata or restore/destroy its version. Privileged Vault administration
    // and state recovery remain independently controlled responsibilities.
    internal async Task<bool> ReplayPolicyIsSafeAsync(Guid receiver,Guid check,CancellationToken ct)
    {
        if (receiver==Guid.Empty || check==Guid.Empty) return false;
        var suffix=$"authorization-replay/{receiver:N}/{check:N}";
        var paths=new[] { $"{mount}/data/{suffix}",$"{mount}/metadata/{suffix}",$"{mount}/delete/{suffix}",$"{mount}/undelete/{suffix}",$"{mount}/destroy/{suffix}" };
        var body=JsonSerializer.SerializeToUtf8Bytes(new { paths });
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,"v1/sys/capabilities-self");
            request.Content=new ByteArrayContent(body); request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            using var response=await SendAsync(request,"VAULT_REPLAY_UNKNOWN",ct);
            if (response.StatusCode!=HttpStatusCode.OK) return false;
            var bytes=await ReadBoundedAsync(response,"VAULT_REPLAY_UNKNOWN",ct);
            try
            {
                using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
                var capabilities=document.RootElement.GetProperty("data");
                if (capabilities.ValueKind!=JsonValueKind.Object || capabilities.GetPropertyCount()!=paths.Length) return false;
                for (var index=0;index<paths.Length;index++)
                {
                    var value=capabilities.GetProperty(paths[index]);
                    if (value.ValueKind!=JsonValueKind.Array || value.EnumerateArray().Any(v => v.ValueKind!=JsonValueKind.String)) return false;
                    var names=value.EnumerateArray().Select(v => v.GetString()).ToArray();
                    if (index==0 ? names.Length!=2 || !names.Contains("create",StringComparer.Ordinal) || !names.Contains("update",StringComparer.Ordinal)
                        : names.Length!=1 || names[0]!="deny") return false;
                }
                return true;
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return false; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    private async Task<(VaultCreateResult result,DateTimeOffset? time)> ReserveAuthorizationCheckCoreAsync(Guid receiver,Guid check,CancellationToken ct)
    {
        if (receiver==Guid.Empty || check==Guid.Empty) throw Failure("VAULT_REPLAY_INVALID");
        ct.ThrowIfCancellationRequested();
        using var request=new HttpRequestMessage(HttpMethod.Post,$"v1/{mount}/data/authorization-replay/{receiver:N}/{check:N}");
        request.Content=new ByteArrayContent("{\"options\":{\"cas\":0},\"data\":{\"reserved\":true}}"u8.ToArray());
        request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
        try
        {
            using var response=await SendAsync(request,"VAULT_REPLAY_UNKNOWN",ct);
            if (response.StatusCode==HttpStatusCode.BadRequest) return (VaultCreateResult.Rejected,null);
            if (!response.IsSuccessStatusCode) throw Failure("VAULT_REPLAY_UNKNOWN");
            var bytes=await ReadBoundedAsync(response,"VAULT_REPLAY_UNKNOWN",ct);
            try
            {
                using var json=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
                var data=json.RootElement.GetProperty("data");
                if (data.GetProperty("version").GetInt64()!=1 || data.GetProperty("destroyed").GetBoolean() || data.GetProperty("deletion_time").GetString()!="")
                    throw Failure("VAULT_REPLAY_UNKNOWN");
                DateTimeOffset? time=null;
                if (response.Headers.NonValidated.TryGetValues("Date",out var dates) && dates.Count==1 &&
                    DateTimeOffset.TryParseExact(dates.First(),"r",CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var parsed)) time=parsed;
                return (VaultCreateResult.Created,time);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { throw Failure("VAULT_REPLAY_UNKNOWN"); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (OperationCanceledException) { throw Failure("VAULT_REPLAY_UNKNOWN"); }
    }

    internal async Task<VaultSecret> ReadExactAsync(VaultSecretBinding binding,long version,CancellationToken ct)
    {
        var path=PathFor(binding);
        if (version!=1) throw Failure("VAULT_BINDING_INVALID");
        using var request=new HttpRequestMessage(HttpMethod.Get,$"v1/{mount}/data/{path}?version=1");
        using var response=await SendAsync(request,"VAULT_READ_UNAVAILABLE",ct);
        if (!response.IsSuccessStatusCode) throw Failure("VAULT_READ_UNAVAILABLE");
        var bytes=await ReadBoundedAsync(response,"VAULT_READ_UNAVAILABLE",ct);
        try
        {
            using var json=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
            var envelope=json.RootElement.GetProperty("data"); var metadata=envelope.GetProperty("metadata"); var data=envelope.GetProperty("data");
            if (metadata.GetProperty("version").GetInt64()!=version || metadata.GetProperty("destroyed").GetBoolean() || metadata.GetProperty("deletion_time").GetString()!="" ||
                data.ValueKind!=JsonValueKind.Object || data.GetPropertyCount()!=5 || data.GetProperty("operationId").GetString()!=binding.OperationId.ToString("D") ||
                data.GetProperty("generationId").GetString()!=binding.GenerationId.ToString("D") || data.GetProperty("purpose").GetString()!=binding.Purpose ||
                data.GetProperty("fingerprint").GetString()!=binding.Fingerprint) throw Failure("VAULT_BINDING_INVALID");
            var secret=data.GetProperty("key").GetBytesFromBase64();
            if (secret.Length!=32) { CryptographicOperations.ZeroMemory(secret); throw Failure("VAULT_BINDING_INVALID"); }
            return new VaultSecret(secret);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { throw Failure("VAULT_BINDING_INVALID"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // Removes only this exact Vault version. This is not evidence that a
    // receiver or identity issuer has revoked any credential copied from it.
    // An absent/unreadable version is unknown, not successful retirement.
    internal async Task RetireExactAsync(VaultSecretBinding binding,long version,CancellationToken ct)
    {
        var path=PathFor(binding);
        if (version!=1) throw Failure("VAULT_BINDING_INVALID");
        ct.ThrowIfCancellationRequested();
        using (var verified=await ReadExactAsync(binding,version,ct)) { }
        ct.ThrowIfCancellationRequested();
        using var request=new HttpRequestMessage(HttpMethod.Post,$"v1/{mount}/delete/{path}");
        request.Content=new ByteArrayContent("{\"versions\":[1]}"u8.ToArray());
        request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
        try
        {
            using var response=await SendAsync(request,"VAULT_RETIRE_UNKNOWN",ct);
            if (response.StatusCode!=HttpStatusCode.NoContent) throw Failure("VAULT_RETIRE_UNKNOWN");
        }
        catch (OperationCanceledException) { throw Failure("VAULT_RETIRE_UNKNOWN"); }
    }

    // This checks only the presented token's current capabilities. Operator
    // policy must also prevent other principals from replacing metadata or the
    // backing Vault state while a retirement is being reconciled.
    internal async Task<bool> RetirementPolicyIsSafeAsync(VaultSecretBinding binding,CancellationToken ct)
    {
        var path=PathFor(binding);
        var dataPath=$"{mount}/data/{path}"; var metadataPath=$"{mount}/metadata/{path}"; var deletePath=$"{mount}/delete/{path}";
        var undeletePath=$"{mount}/undelete/{path}"; var destroyPath=$"{mount}/destroy/{path}";
        var body=JsonSerializer.SerializeToUtf8Bytes(new { paths=new[] { dataPath,metadataPath,deletePath,undeletePath,destroyPath } });
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,"v1/sys/capabilities-self");
            request.Content=new ByteArrayContent(body); request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            using var response=await SendAsync(request,"VAULT_POLICY_UNAVAILABLE",ct);
            if (response.StatusCode!=HttpStatusCode.OK) return false;
            var bytes=await ReadBoundedAsync(response,"VAULT_POLICY_UNAVAILABLE",ct);
            try
            {
                using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
                var data=document.RootElement.GetProperty("data");
                if (data.ValueKind!=JsonValueKind.Object || data.GetPropertyCount()!=5) return false;
                bool Only(string name,string capability)
                {
                    var array=data.GetProperty(name);
                    return array.ValueKind==JsonValueKind.Array && array.GetArrayLength()==1 && array[0].ValueKind==JsonValueKind.String && array[0].GetString()==capability;
                }
                return Only(dataPath,"read") && Only(metadataPath,"read") && Only(deletePath,"update") && Only(undeletePath,"deny") && Only(destroyPath,"deny");
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return false; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    // A trusted recovery controller must block this independently stored
    // barrier before restoring PostgreSQL and wait for in-flight decisions to
    // expire. Read-only access by the gate is checked for every observation.
    internal async Task<bool> RecoveryBarrierMatchesAsync(Guid epoch,long version,CancellationToken ct)
    {
        if (epoch==Guid.Empty || version<1) return false;
        const string suffix="authorization-recovery/current";
        var paths=new[] { $"{mount}/data/{suffix}",$"{mount}/metadata/{suffix}",$"{mount}/delete/{suffix}",$"{mount}/undelete/{suffix}",$"{mount}/destroy/{suffix}" };
        var body=JsonSerializer.SerializeToUtf8Bytes(new { paths });
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,"v1/sys/capabilities-self");
            request.Content=new ByteArrayContent(body); request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            using var response=await SendAsync(request,"VAULT_RECOVERY_UNAVAILABLE",ct);
            if (response.StatusCode!=HttpStatusCode.OK) return false;
            var bytes=await ReadBoundedAsync(response,"VAULT_RECOVERY_UNAVAILABLE",ct);
            try
            {
                using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
                var capabilities=document.RootElement.GetProperty("data");
                if (capabilities.ValueKind!=JsonValueKind.Object || capabilities.GetPropertyCount()!=paths.Length) return false;
                for (var index=0;index<paths.Length;index++)
                {
                    var value=capabilities.GetProperty(paths[index]);
                    if (value.ValueKind!=JsonValueKind.Array || value.GetArrayLength()!=1 || value[0].ValueKind!=JsonValueKind.String || value[0].GetString()!=(index==0 ? "read" : "deny")) return false;
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return false; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            return await ReadRecoveryRecordMatchesAsync(epoch,version,"open",ct);
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    // Privileged controller primitive, not registered with application or
    // gate credentials. Unknown writes are errors, never permission to restore.
    internal async Task<bool> BlockRecoveryBarrierAsync(Guid epoch,long version,CancellationToken ct)
    {
        if (epoch==Guid.Empty || version<1 || version==long.MaxValue || !await ReadRecoveryRecordMatchesAsync(epoch,version,"open",ct)) return false;
        var body=JsonSerializer.SerializeToUtf8Bytes(new { options=new { cas=version },data=new { epoch=epoch.ToString("D"),state="blocked" } });
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,$"v1/{mount}/data/authorization-recovery/current");
            request.Content=new ByteArrayContent(body); request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
            using var response=await SendAsync(request,"VAULT_RECOVERY_UNKNOWN",ct);
            if (response.StatusCode==HttpStatusCode.BadRequest) return false;
            if (response.StatusCode!=HttpStatusCode.OK) throw Failure("VAULT_RECOVERY_UNKNOWN");
            var bytes=await ReadBoundedAsync(response,"VAULT_RECOVERY_UNKNOWN",ct);
            try
            {
                using var document=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
                var metadata=document.RootElement.GetProperty("data");
                if (metadata.GetProperty("version").GetInt64()!=version+1 || metadata.GetProperty("destroyed").GetBoolean() || metadata.GetProperty("deletion_time").GetString()!="")
                    throw Failure("VAULT_RECOVERY_UNKNOWN");
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { throw Failure("VAULT_RECOVERY_UNKNOWN"); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            if (!await ReadRecoveryRecordMatchesAsync(epoch,version+1,"blocked",ct)) throw Failure("VAULT_RECOVERY_UNKNOWN");
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    internal Task<bool> RecoveryBarrierIsBlockedAsync(Guid epoch,long version,CancellationToken ct) =>
        epoch==Guid.Empty || version<1 ? Task.FromResult(false) : ReadRecoveryRecordMatchesAsync(epoch,version,"blocked",ct);

    private async Task<bool> ReadRecoveryRecordMatchesAsync(Guid epoch,long version,string expectedState,CancellationToken ct)
    {
        using var read=new HttpRequestMessage(HttpMethod.Get,$"v1/{mount}/data/authorization-recovery/current");
        using var response=await SendAsync(read,"VAULT_RECOVERY_UNAVAILABLE",ct);
        if (response.StatusCode!=HttpStatusCode.OK) return false;
        var content=await ReadBoundedAsync(response,"VAULT_RECOVERY_UNAVAILABLE",ct);
        try
        {
            using var document=JsonDocument.Parse(content,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
            var envelope=document.RootElement.GetProperty("data"); var data=envelope.GetProperty("data"); var metadata=envelope.GetProperty("metadata");
            return data.ValueKind==JsonValueKind.Object && data.GetPropertyCount()==2 && data.GetProperty("epoch").GetString()==epoch.ToString("D") &&
                data.GetProperty("state").GetString()==expectedState && metadata.GetProperty("version").GetInt64()==version && !metadata.GetProperty("destroyed").GetBoolean() && metadata.GetProperty("deletion_time").GetString()=="";
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return false; }
        finally { CryptographicOperations.ZeroMemory(content); }
    }

    // A deleted value cannot prove its own binding. A caller may use Retired
    // only after durably recording a successful exact read before retirement,
    // with Vault policy prohibiting metadata deletion and path recreation.
    internal async Task<VaultRetirementObservation> ObserveRetirementAsync(VaultSecretBinding binding,long version,CancellationToken ct)
    {
        var path=PathFor(binding);
        if (version!=1) throw Failure("VAULT_BINDING_INVALID");
        using var request=new HttpRequestMessage(HttpMethod.Get,$"v1/{mount}/metadata/{path}");
        using var response=await SendAsync(request,"VAULT_RETIRE_UNKNOWN",ct);
        if (response.StatusCode!=HttpStatusCode.OK || !response.Headers.NonValidated.TryGetValues("Date",out var dates) || dates.Count!=1 ||
            !DateTimeOffset.TryParseExact(dates.First(),"r",CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var serverTime))
            throw Failure("VAULT_RETIRE_UNKNOWN");
        var delta=DateTimeOffset.UtcNow-serverTime;
        if (delta<TimeSpan.FromSeconds(-2) || delta>TimeSpan.FromSeconds(3)) throw Failure("VAULT_RETIRE_UNKNOWN");
        var bytes=await ReadBoundedAsync(response,"VAULT_RETIRE_UNKNOWN",ct);
        try
        {
            using var json=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
            var data=json.RootElement.GetProperty("data"); var versions=data.GetProperty("versions");
            if (data.GetProperty("current_version").GetInt64()!=1 || versions.ValueKind!=JsonValueKind.Object || versions.GetPropertyCount()!=1)
                throw Failure("VAULT_RETIRE_UNKNOWN");
            var item=versions.GetProperty("1"); var destroyed=item.GetProperty("destroyed").GetBoolean();
            var deleted=item.GetProperty("deletion_time").GetString();
            if (destroyed) return VaultRetirementObservation.Retired;
            if (deleted is null) throw Failure("VAULT_RETIRE_UNKNOWN");
            if (deleted.Length!=0)
            {
                if (!DateTimeOffset.TryParse(deleted,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var deletionTime) || deletionTime>serverTime)
                    throw Failure("VAULT_RETIRE_UNKNOWN");
                return VaultRetirementObservation.Retired;
            }
            using (await ReadExactAsync(binding,version,ct)) { }
            return VaultRetirementObservation.Present;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { throw Failure("VAULT_RETIRE_UNKNOWN"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string PathFor(VaultSecretBinding binding)
    {
        if (binding is null || binding.OperationId==Guid.Empty || binding.GenerationId==Guid.Empty || binding.Purpose is not ("challenge" or "issuer-client") ||
            binding.Fingerprint is not { Length:64 } || binding.Fingerprint.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')))
            throw Failure("VAULT_CONFIGURATION_INVALID");
        return $"{binding.OperationId:N}/{binding.GenerationId:N}/{binding.Purpose}";
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,string reason,CancellationToken ct)
    {
        try { return await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { throw Failure(reason); }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response,string reason,CancellationToken ct)
    {
        try
        {
            if (response.Content.Headers.ContentLength>ResponseLimit) throw Failure(reason);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await using var stream=await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer=new MemoryStream(); var chunk=new byte[1024]; int count;
            try
            {
                while ((count=await stream.ReadAsync(chunk,deadline.Token))!=0)
                {
                    if (buffer.Length+count>ResponseLimit) throw Failure(reason);
                    buffer.Write(chunk,0,count);
                }
                return buffer.ToArray();
            }
            finally { CryptographicOperations.ZeroMemory(chunk); if (buffer.TryGetBuffer(out var held)) CryptographicOperations.ZeroMemory(held.AsSpan()); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { throw Failure(reason); }
    }

    private static VaultSecretException Failure(string reason) => new(reason,Guid.NewGuid());
    public void Dispose() => client.Dispose();
}
