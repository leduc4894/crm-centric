using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Single-use in-memory nonce. The nonce cannot be reconstructed from storage.
internal sealed class InstallationActivationCapabilityAttempt : IDisposable
{
    private byte[]? nonce;
    internal Guid Tenant { get; }
    internal Guid Installation { get; }
    internal Guid Permit { get; }
    internal Guid Work { get; }
    internal long Token { get; }
    internal string Issuer { get; }
    internal string Subject { get; }
    internal string Kind { get; }
    internal Uri Target { get; }
    internal Guid Correlation { get; }
    internal bool SecretDiscarded => Volatile.Read(ref nonce) is null;
    internal InstallationActivationCapabilityAttempt(Guid tenant,Guid installation,Guid permit,Guid work,long token,string issuer,string subject,string kind,Uri target,Guid correlation,byte[] secret)
    { Tenant=tenant; Installation=installation; Permit=permit; Work=work; Token=token; Issuer=issuer; Subject=subject; Kind=kind; Target=target; Correlation=correlation; nonce=secret; }
    internal byte[] Take() => Interlocked.Exchange(ref nonce,null) ?? throw new InvalidOperationException("INSTALL_PERMIT_ALREADY_ATTEMPTED");
    public void Dispose() { var value=Interlocked.Exchange(ref nonce,null); if (value is not null) CryptographicOperations.ZeroMemory(value); }
    public override string ToString() => nameof(InstallationActivationCapabilityAttempt);
}

// Not registered or granted. Its database principal, trusted process and
// credential isolation must be established before production composition.
internal sealed class InstallationActivationCapabilityClient : IAsyncDisposable
{
    private readonly NpgsqlDataSource source;
    private readonly Func<string,CancellationToken,Task<IPAddress[]>> resolve;
    private readonly Func<IPAddress,int,CancellationToken,Task<Stream>> openSocket;
    private readonly Func<NpgsqlTransaction,CancellationToken,Task> commitConsumption;

    internal InstallationActivationCapabilityClient(string connectionString,Func<string,CancellationToken,Task<IPAddress[]>> resolve,
        Func<IPAddress,int,CancellationToken,Task<Stream>>? openSocket=null,Func<NpgsqlTransaction,CancellationToken,Task>? commitConsumption=null)
    {
        var options=new NpgsqlConnectionStringBuilder(connectionString) { IncludeErrorDetail=false };
        var builder=new NpgsqlDataSourceBuilder(options.ConnectionString);
        builder.UseLoggerFactory(NullLoggerFactory.Instance).EnableParameterLogging(false);
        source=builder.Build(); this.resolve=resolve; this.openSocket=openSocket ?? OpenSocketAsync;
        this.commitConsumption=commitConsumption ?? ((tx,ct) => tx.CommitAsync(ct));
    }

    internal async Task<InstallationActivationCapabilityAttempt> IssueAsync(Guid tenant,Guid installation,Guid work,long token,string issuer,string subject,string kind,Guid correlation,CancellationToken ct)
    {
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await PrepareAsync(connection,transaction,ct);
        var secret=RandomNumberGenerator.GetBytes(32);
        try
        {
            var issued=await InstallationActivationPermitIssuer.IssueAsync(connection,transaction,tenant,installation,work,token,issuer,subject,kind,correlation,SHA256.HashData(secret),ct);
            if (issued is null) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
            try { await transaction.CommitAsync(ct); }
            catch (Exception error) { throw new InvalidOperationException("INSTALL_PERMIT_ISSUE_UNKNOWN",error); }
            return new(tenant,installation,issued.Id,work,token,issuer,subject,kind,issued.Target,correlation,secret);
        }
        catch { CryptographicOperations.ZeroMemory(secret); throw; }
    }

    internal async Task<Stream> ConnectAsync(InstallationActivationCapabilityAttempt attempt,CancellationToken ct)
    {
        var secret=attempt.Take();
        try
        {
            if (attempt.Kind is not ("challenge" or "health")) throw new InvalidOperationException("INSTALL_PERMIT_TARGET_INVALID");
            var uri=attempt.Target; var validation=new FetchPolicy(uri); validation.Validate(uri);
            var answers=IPAddress.TryParse(uri.Host,out var literal) ? [literal] : await resolve(uri.IdnHost,ct);
            if (answers.Length==0) throw new ManifestFetchException(FetchFailure.AddressDenied);
            await using var connection=await source.OpenConnectionAsync(ct);
            await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await PrepareAsync(connection,transaction,ct);
            var started=Stopwatch.GetTimestamp(); long remaining; string[] networks;
            await using (var command=new NpgsqlCommand("SELECT remaining_micros,private_networks FROM platform.consume_installation_activation_permit(@tenant,@installation,@permit,@work,@token,@issuer,@subject,@kind,@target,@correlation,@nonce)",connection,transaction))
            {
                command.Parameters.AddWithValue("tenant",attempt.Tenant); command.Parameters.AddWithValue("installation",attempt.Installation); command.Parameters.AddWithValue("permit",attempt.Permit);
                command.Parameters.AddWithValue("work",attempt.Work); command.Parameters.AddWithValue("token",attempt.Token); command.Parameters.AddWithValue("issuer",attempt.Issuer);
                command.Parameters.AddWithValue("subject",attempt.Subject); command.Parameters.AddWithValue("kind",attempt.Kind); command.Parameters.AddWithValue("target",SHA256.HashData(Encoding.UTF8.GetBytes(uri.OriginalString)));
                command.Parameters.AddWithValue("correlation",attempt.Correlation); command.Parameters.AddWithValue("nonce",secret);
                await using var reader=await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
                remaining=reader.GetInt64(0); networks=reader.GetFieldValue<string[]>(1);
            }
            CryptographicOperations.ZeroMemory(secret);
            if (remaining<=0 || remaining>5_000_000) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
            FetchPolicy policy;
            try { policy=new FetchPolicy(uri,operatorPrivateNetworks:networks.Select(IPNetwork.Parse)); }
            catch (Exception error) when (error is FormatException or ArgumentException) { throw new InvalidOperationException("INSTALL_POLICY_INVALID",error); }
            if (answers.Any(address => !policy.Allows(address))) throw new ManifestFetchException(FetchFailure.AddressDenied);
            try { await commitConsumption(transaction,ct); }
            catch (Exception error) { throw new InvalidOperationException("INSTALL_PERMIT_COMMIT_UNKNOWN",error); }
            if (Stopwatch.GetElapsedTime(started)>=TimeSpan.FromMicroseconds(remaining)) throw new InvalidOperationException("INSTALL_PERMIT_EXPIRED");
            return await openSocket(answers[0],uri.Port,ct);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static async Task PrepareAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,CancellationToken ct)
    {
        await using (var settings=new NpgsqlCommand("SELECT platform.bootstrap_sensitive_logging_safe() AND current_setting('fsync')='on' AND current_setting('full_page_writes')='on'",connection,transaction))
            if (await settings.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("INSTALL_PERMIT_CONFIGURATION_UNSAFE");
        await using var durable=new NpgsqlCommand("SET LOCAL synchronous_commit=on",connection,transaction);
        await durable.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<Stream> OpenSocketAsync(IPAddress address,int port,CancellationToken ct)
    {
        var socket=new Socket(address.AddressFamily,SocketType.Stream,ProtocolType.Tcp);
        try { await socket.ConnectAsync(new IPEndPoint(address,port),ct); return new NetworkStream(socket,ownsSocket:true); }
        catch { socket.Dispose(); throw; }
    }
    public ValueTask DisposeAsync() => source.DisposeAsync();
}
