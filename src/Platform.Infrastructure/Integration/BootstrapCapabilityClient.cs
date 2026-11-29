using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Process-local capability. It cannot reconstruct a nonce from the database.
internal sealed class BootstrapCapabilityAttempt : IDisposable
{
    private byte[]? nonce;
    internal Guid TenantId { get; }
    internal Guid PermitId { get; }
    internal Guid WorkId { get; }
    internal long ClaimToken { get; }
    internal string Kind { get; }
    internal string Destination { get; }
    internal Guid CorrelationId { get; }
    internal bool SecretDiscarded => Volatile.Read(ref nonce) is null;
    internal BootstrapCapabilityAttempt(Guid tenant,Guid permit,Guid work,long token,string kind,string destination,Guid correlation,byte[] secret)
    { TenantId=tenant; PermitId=permit; WorkId=work; ClaimToken=token; Kind=kind; Destination=destination; CorrelationId=correlation; nonce=secret; }
    internal byte[] Take() => Interlocked.Exchange(ref nonce,null) ?? throw new InvalidOperationException("INSTALL_PERMIT_ALREADY_ATTEMPTED");
    public void Dispose() { var secret=Interlocked.Exchange(ref nonce,null); if (secret is not null) CryptographicOperations.ZeroMemory(secret); }
}

// Testable internal capability client, not registered for production. Its DB
// principal, network path, log configuration and process lifecycle still need
// independent deployment evidence before any grant or network enablement.
internal sealed class BootstrapCapabilityClient : IAsyncDisposable, IDisposable
{
    private readonly NpgsqlDataSource source;
    private readonly Func<string,CancellationToken,Task<IPAddress[]>> resolve;
    private readonly Func<IPAddress,int,CancellationToken,Task<Stream>> openSocket;
    private readonly Func<NpgsqlTransaction,CancellationToken,Task> consumeCommit;

    internal BootstrapCapabilityClient(string connectionString,Func<string,CancellationToken,Task<IPAddress[]>> resolve,
        Func<IPAddress,int,CancellationToken,Task<Stream>>? openSocket=null,
        Func<NpgsqlTransaction,CancellationToken,Task>? consumeCommit=null)
    {
        var options=new NpgsqlConnectionStringBuilder(connectionString) { IncludeErrorDetail=false };
        var builder=new NpgsqlDataSourceBuilder(options.ConnectionString);
        builder.UseLoggerFactory(NullLoggerFactory.Instance).EnableParameterLogging(false);
        source=builder.Build(); this.resolve=resolve; this.openSocket=openSocket ?? OpenSocketAsync;
        this.consumeCommit=consumeCommit ?? ((tx,ct) => tx.CommitAsync(ct));
    }

    internal async Task<BootstrapCapabilityAttempt> IssueAsync(Guid tenant,Guid work,long token,string kind,string destination,Guid correlation,CancellationToken ct)
    {
        if (!ValidDestination(kind,destination)) throw new InvalidOperationException("INSTALL_PERMIT_TARGET_INVALID");
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await PrepareAsync(connection,tx,ct);
        byte[] secret=RandomNumberGenerator.GetBytes(32);
        try
        {
            await using var cmd=new NpgsqlCommand("SELECT platform.issue_installation_bootstrap_capability(@tenant,@work,@token,@kind,@destination,@correlation,@hash)",connection,tx);
            cmd.Parameters.AddWithValue("tenant",tenant); cmd.Parameters.AddWithValue("work",work); cmd.Parameters.AddWithValue("token",token);
            cmd.Parameters.AddWithValue("kind",kind); cmd.Parameters.AddWithValue("destination",destination); cmd.Parameters.AddWithValue("correlation",correlation);
            cmd.Parameters.AddWithValue("hash",SHA256.HashData(secret));
            if (await cmd.ExecuteScalarAsync(ct) is not Guid permit) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
            try { await tx.CommitAsync(ct); } catch (Exception ex) { throw new InvalidOperationException("INSTALL_PERMIT_ISSUE_UNKNOWN",ex); }
            return new(tenant,permit,work,token,kind,destination,correlation,secret);
        }
        catch { CryptographicOperations.ZeroMemory(secret); throw; }
    }

    internal async Task<Stream> ConnectAsync(BootstrapCapabilityAttempt attempt,CancellationToken ct)
    {
        var secret=attempt.Take();
        try
        {
            if (!ValidDestination(attempt.Kind,attempt.Destination)) throw new InvalidOperationException("INSTALL_PERMIT_TARGET_INVALID");
            var uri=new Uri(attempt.Destination,new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization=true });
            var answers=IPAddress.TryParse(uri.Host,out var literal) ? [literal] : await resolve(uri.IdnHost,ct);
            if (answers.Length==0) throw new ManifestFetchException(FetchFailure.AddressDenied);
            await using var connection=await source.OpenConnectionAsync(ct);
            await using var tx=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await PrepareAsync(connection,tx,ct);
            var started=Stopwatch.GetTimestamp();
            long remaining; string[] networks;
            await using (var cmd=new NpgsqlCommand("SELECT remaining_micros,private_networks FROM platform.consume_installation_bootstrap_capability(@tenant,@permit,@work,@token,@kind,@destination,@correlation,@nonce)",connection,tx))
            {
                cmd.Parameters.AddWithValue("tenant",attempt.TenantId); cmd.Parameters.AddWithValue("permit",attempt.PermitId);
                cmd.Parameters.AddWithValue("work",attempt.WorkId); cmd.Parameters.AddWithValue("token",attempt.ClaimToken);
                cmd.Parameters.AddWithValue("kind",attempt.Kind); cmd.Parameters.AddWithValue("destination",attempt.Destination);
                cmd.Parameters.AddWithValue("correlation",attempt.CorrelationId); cmd.Parameters.AddWithValue("nonce",secret);
                await using var reader=await cmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
                remaining=reader.GetInt64(0); networks=reader.GetFieldValue<string[]>(1);
            }
            CryptographicOperations.ZeroMemory(secret);
            if (remaining<=0 || remaining>5_000_000) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
            FetchPolicy policy;
            try { policy=new FetchPolicy(uri,operatorPrivateNetworks:networks.Select(System.Net.IPNetwork.Parse)); }
            catch (Exception ex) when (ex is FormatException or ArgumentException) { throw new InvalidOperationException("INSTALL_POLICY_INVALID",ex); }
            if (answers.Any(address => !policy.Allows(address))) throw new ManifestFetchException(FetchFailure.AddressDenied);
            try { await consumeCommit(tx,ct); } catch (Exception ex) { throw new InvalidOperationException("INSTALL_PERMIT_COMMIT_UNKNOWN",ex); }
            if (Stopwatch.GetElapsedTime(started)>=TimeSpan.FromMicroseconds(remaining)) throw new InvalidOperationException("INSTALL_PERMIT_EXPIRED");
            return await openSocket(answers[0],uri.Port,ct);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static bool ValidDestination(string kind,string destination)
    {
        var manifest=kind switch { "manifest" => destination, "sidecar" when destination.EndsWith(".sig.json",StringComparison.Ordinal) => destination[..^9], _ => "" };
        return ManifestUrlIdentity.TryCanonicalize(manifest,out var canonical) && manifest==canonical;
    }
    private static async Task PrepareAsync(NpgsqlConnection connection,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using (var settings=new NpgsqlCommand("SELECT platform.bootstrap_sensitive_logging_safe() AND current_setting('fsync')='on' AND current_setting('full_page_writes')='on'",connection,tx))
            if (await settings.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("INSTALL_PERMIT_CONFIGURATION_UNSAFE");
        await using var durable=new NpgsqlCommand("SET LOCAL synchronous_commit=on",connection,tx);
        await durable.ExecuteNonQueryAsync(ct);
    }
    private static async Task<Stream> OpenSocketAsync(IPAddress address,int port,CancellationToken ct)
    {
        var socket=new Socket(address.AddressFamily,SocketType.Stream,ProtocolType.Tcp);
        try { await socket.ConnectAsync(new IPEndPoint(address,port),ct); return new NetworkStream(socket,ownsSocket:true); }
        catch { socket.Dispose(); throw; }
    }
    public ValueTask DisposeAsync() => source.DisposeAsync();
    public void Dispose() => source.Dispose();
}
