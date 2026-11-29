using Microsoft.Extensions.Logging;
using Npgsql;

namespace Platform.Infrastructure.Integration;

// Internal composition only. This does not register a scheduler or grant a role.
internal static class InstallationSchemaWorkerCycle
{
    internal static Task<Guid?> RunPageAsync(NpgsqlDataSource source,Guid? cursor,int limit,SchemaCapabilityClient capability,
        SafeFetchClient fetch,ILogger logger,CancellationToken ct,TimeSpan? heartbeatInterval=null,Action? afterCommit=null) =>
        InstallationWorkerScan.ScanAsync(source,cursor,limit,async (tenant,work,token,correlation,tokenCt) =>
        {
            await InstallationLeaseHeartbeat.RunAsync(source,tenant,work,token,correlation,heartbeatInterval ?? TimeSpan.FromSeconds(20),async leaseCt =>
            {
                await using var connection=await source.OpenConnectionAsync(leaseCt);
                await using var command=new NpgsqlCommand("SELECT platform.get_installation_schema_correlation(@tenant,@work,@token)",connection);
                command.Parameters.AddWithValue("tenant",tenant); command.Parameters.AddWithValue("work",work); command.Parameters.AddWithValue("token",token);
                if (await command.ExecuteScalarAsync(leaseCt) is not Guid originalCorrelation)
                    throw new BootstrapProcessingException("INSTALL_GUARD_REJECTED",correlation,new InvalidOperationException("source unavailable"));
                await InstallationSchemaProcessor.ProcessAsync(connection,capability,fetch,tenant,work,token,originalCorrelation,leaseCt,afterCommit);
            },tokenCt,schemaWork:true);
        },logger,ct,schemaWork:true);
}
