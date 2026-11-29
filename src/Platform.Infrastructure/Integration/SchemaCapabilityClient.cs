using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal testable connector; no production registration or grant is provided.
internal sealed class SchemaCapabilityClient : IAsyncDisposable, IDisposable
{
    private readonly NpgsqlDataSource source;
    private readonly Func<string,CancellationToken,Task<IPAddress[]>> resolve;
    private readonly Func<IPAddress,int,CancellationToken,Task<Stream>> openSocket;

    internal SchemaCapabilityClient(string connectionString, Func<string,CancellationToken,Task<IPAddress[]>> resolve,
        Func<IPAddress,int,CancellationToken,Task<Stream>>? openSocket = null)
    {
        var options = new NpgsqlConnectionStringBuilder(connectionString) { IncludeErrorDetail=false };
        var builder = new NpgsqlDataSourceBuilder(options.ConnectionString);
        builder.UseLoggerFactory(NullLoggerFactory.Instance).EnableParameterLogging(false);
        source=builder.Build(); this.resolve=resolve; this.openSocket=openSocket ?? OpenSocketAsync;
    }

    internal async Task<BootstrapCapabilityAttempt> IssueAsync(Guid tenant,Guid work,long token,string destination,Guid correlation,CancellationToken ct)
    {
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await PrepareAsync(connection,transaction,ct);
        byte[] secret=RandomNumberGenerator.GetBytes(32);
        try
        {
            var permit=await InstallationSchemaPermitIssuer.IssueAsync(connection,transaction,tenant,work,token,destination,correlation,SHA256.HashData(secret),ct);
            if (permit is null) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
            try { await transaction.CommitAsync(ct); } catch (Exception ex) { throw new InvalidOperationException("INSTALL_PERMIT_ISSUE_UNKNOWN",ex); }
            return new(tenant,permit.Value,work,token,"schema",destination,correlation,secret);
        }
        catch { CryptographicOperations.ZeroMemory(secret); throw; }
    }

    internal async Task<Stream> ConnectAsync(BootstrapCapabilityAttempt attempt,CancellationToken ct)
    {
        var secret=attempt.Take();
        try
        {
            if (attempt.Kind!="schema") throw new InvalidOperationException("INSTALL_PERMIT_TARGET_INVALID");
            var uri=new Uri(attempt.Destination,new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization=true });
            var answers=IPAddress.TryParse(uri.Host,out var literal) ? [literal] : await resolve(uri.IdnHost,ct);
            if (answers.Length==0) throw new ManifestFetchException(FetchFailure.AddressDenied);
            await using var connection=await source.OpenConnectionAsync(ct);
            await using var transaction=await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await PrepareAsync(connection,transaction,ct);
            var started=Stopwatch.GetTimestamp();
            long remaining; string[] networks;
            await using (var command=new NpgsqlCommand("SELECT remaining_micros,private_networks FROM platform.consume_installation_schema_permit(@tenant,@permit,@work,@token,@target,@correlation,@nonce)",connection,transaction))
            {
                command.Parameters.AddWithValue("tenant",attempt.TenantId); command.Parameters.AddWithValue("permit",attempt.PermitId);
                command.Parameters.AddWithValue("work",attempt.WorkId); command.Parameters.AddWithValue("token",attempt.ClaimToken);
                command.Parameters.AddWithValue("target",SHA256.HashData(Encoding.UTF8.GetBytes(attempt.Destination)));
                command.Parameters.AddWithValue("correlation",attempt.CorrelationId); command.Parameters.AddWithValue("nonce",secret);
                await using var reader=await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
                remaining=reader.GetInt64(0); networks=reader.GetFieldValue<string[]>(1);
            }
            CryptographicOperations.ZeroMemory(secret);
            if (remaining<=0 || remaining>5_000_000) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
            FetchPolicy policy;
            try { policy=new FetchPolicy(uri,operatorPrivateNetworks:networks.Select(System.Net.IPNetwork.Parse)); }
            catch (Exception ex) when (ex is FormatException or ArgumentException) { throw new InvalidOperationException("INSTALL_POLICY_INVALID",ex); }
            if (answers.Any(address => !policy.Allows(address))) throw new ManifestFetchException(FetchFailure.AddressDenied);
            try { await transaction.CommitAsync(ct); } catch (Exception ex) { throw new InvalidOperationException("INSTALL_PERMIT_COMMIT_UNKNOWN",ex); }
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

    private static async Task<Stream> OpenSocketAsync(IPAddress address,int port,CancellationToken ct)
    {
        var socket=new Socket(address.AddressFamily,SocketType.Stream,ProtocolType.Tcp);
        try { await socket.ConnectAsync(new IPEndPoint(address,port),ct); return new NetworkStream(socket,ownsSocket:true); }
        catch { socket.Dispose(); throw; }
    }
    public ValueTask DisposeAsync() => source.DisposeAsync();
    public void Dispose() => source.Dispose();
}
