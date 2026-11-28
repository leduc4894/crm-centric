using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Ephemeral in-process capability. A failed/uncertain attempt is never retried
// on this instance; no production rehydration or role provisioning exists.
internal sealed class BootstrapPermitAttempt(Guid tenantId, Guid permitId, Guid workId, long claimToken,
    string kind, string destination, Guid correlationId)
{
    private int attempted;
    internal Guid TenantId { get; } = tenantId;
    internal Guid PermitId { get; } = permitId;
    internal Guid WorkId { get; } = workId;
    internal long ClaimToken { get; } = claimToken;
    internal string Kind { get; } = kind;
    internal string Destination { get; } = destination;
    internal Guid CorrelationId { get; } = correlationId;
    internal void Begin() { if (Interlocked.Exchange(ref attempted,1) != 0) throw new InvalidOperationException("INSTALL_PERMIT_ALREADY_ATTEMPTED"); }
}

// Internal, unregistered connector. Network rules come from the permit's
// historical operator policy, never from the caller.
internal sealed class BootstrapPermitConnector
{
    private readonly Func<string,CancellationToken,Task<IPAddress[]>> resolve;
    private readonly Func<IPAddress,int,CancellationToken,Task<Stream>> openSocket;
    private readonly Func<NpgsqlTransaction,CancellationToken,Task> commit;

    internal BootstrapPermitConnector(Func<string,CancellationToken,Task<IPAddress[]>> resolve,
        Func<IPAddress,int,CancellationToken,Task<Stream>>? openSocket = null,
        Func<NpgsqlTransaction,CancellationToken,Task>? commit = null)
    {
        this.resolve=resolve;
        this.openSocket=openSocket ?? OpenSocketAsync;
        this.commit=commit ?? ((tx,ct) => tx.CommitAsync(ct));
    }

    internal async Task<Stream> ConnectAsync(Uri destination, BootstrapPermitAttempt permit, NpgsqlConnection connection, CancellationToken ct)
    {
        permit.Begin();
        if (!destination.IsAbsoluteUri || destination.OriginalString != permit.Destination || destination.Query.Length != 0)
            throw new InvalidOperationException("INSTALL_PERMIT_TARGET_INVALID");
        new FetchPolicy(destination).Validate(destination);
        var answers = IPAddress.TryParse(destination.Host, out var literal) ? [literal] : await resolve(destination.IdnHost,ct);
        if (answers.Length==0)
            throw new ManifestFetchException(FetchFailure.AddressDenied);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await using (var durable = new NpgsqlCommand("SET LOCAL synchronous_commit=on",connection,transaction))
            await durable.ExecuteNonQueryAsync(ct);
        await using (var settings = new NpgsqlCommand("SELECT current_setting('fsync')='on' AND current_setting('full_page_writes')='on'",connection,transaction))
            if (await settings.ExecuteScalarAsync(ct) is not true) throw new InvalidOperationException("INSTALL_PERMIT_DURABILITY_UNAVAILABLE");
        var started = Stopwatch.GetTimestamp();
        await using var command = new NpgsqlCommand("SELECT remaining_micros,private_networks FROM platform.consume_installation_bootstrap_with_policy(@tenant,@permit,@work,@token,@kind,@destination,@correlation)",connection,transaction);
        command.Parameters.AddWithValue("tenant",permit.TenantId); command.Parameters.AddWithValue("permit",permit.PermitId);
        command.Parameters.AddWithValue("work",permit.WorkId); command.Parameters.AddWithValue("token",permit.ClaimToken);
        command.Parameters.AddWithValue("kind",permit.Kind); command.Parameters.AddWithValue("destination",permit.Destination);
        command.Parameters.AddWithValue("correlation",permit.CorrelationId);
        long remaining;
        string[] networks;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
            remaining=reader.GetInt64(0); networks=reader.GetFieldValue<string[]>(1);
        }
        if (remaining <= 0 || remaining > 5_000_000) throw new InvalidOperationException("INSTALL_PERMIT_DENIED");
        FetchPolicy policy;
        try { policy=new FetchPolicy(destination,operatorPrivateNetworks:networks.Select(System.Net.IPNetwork.Parse)); }
        catch (Exception ex) when (ex is FormatException or ArgumentException) { throw new InvalidOperationException("INSTALL_POLICY_INVALID",ex); }
        if (answers.Any(address => !policy.Allows(address))) throw new ManifestFetchException(FetchFailure.AddressDenied);
        try { await commit(transaction,ct); }
        catch (Exception ex) { throw new InvalidOperationException("INSTALL_PERMIT_COMMIT_UNKNOWN",ex); }
        if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMicroseconds(remaining))
            throw new InvalidOperationException("INSTALL_PERMIT_EXPIRED");
        return await openSocket(answers[0],destination.Port,ct);
    }

    private static async Task<Stream> OpenSocketAsync(IPAddress address,int port,CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily,SocketType.Stream,ProtocolType.Tcp);
        try { await socket.ConnectAsync(new IPEndPoint(address,port),ct); return new NetworkStream(socket,ownsSocket:true); }
        catch { socket.Dispose(); throw; }
    }
}
