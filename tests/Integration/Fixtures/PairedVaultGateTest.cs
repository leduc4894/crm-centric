using System.Security.Cryptography.X509Certificates;
using Npgsql;
using Platform.Api.Integration;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration.Fixtures;

internal static class PairedVaultGateTest
{
    internal static async Task CheckAsync(VaultFixture primaryFixture,Guid receiver,Guid tenant,AuthorizationGateInput input,
        X509Certificate2 peer,NpgsqlConnection crm,
        Func<VaultKv2SecretStore,Func<Guid,Guid,CancellationToken,Task<VaultReplayTimeEvidence?>>,IntegrationGateRuntime> create)
    {
        await using var separate=new VaultFixture();
        await separate.StartAsync();
        var token=await separate.CreateReplayWriterAsync();
        await using var fault=new VaultReplayResponseLoss(separate,token);
        await fault.StartAsync();
        using var witness=new VaultKv2SecretStore(fault.Endpoint,"fixture",token,allowInsecureLoopback:true);
        using var primary=new VaultKv2SecretStore(primaryFixture.Endpoint,"fixture",await primaryFixture.CreateReplayWriterAsync(),allowInsecureLoopback:true);
        var primaryIdentity=await primary.ReadProviderIdentityAsync(default);
        var identity=await witness.ReadProviderIdentityAsync(default);
        var pins=new VaultReplayWitness(witness,primaryIdentity.Cluster,identity.Cluster,primaryIdentity.Pin,identity.Pin);
        using var gate=create(primary,(r,c,ct)=>primary.ReserveWitnessedAuthorizationCheckAsync(pins,r,c,ct));

        async Task<long> Count(Guid id)
        {
            await using var tx=await crm.BeginTransactionAsync();
            await using var tenantContext=new NpgsqlCommand("SELECT set_config('crm.tenant_id',$1,true)",crm,tx);
            tenantContext.Parameters.AddWithValue(tenant.ToString("D"));
            await tenantContext.ExecuteScalarAsync();
            await using var observed=new NpgsqlCommand("SELECT count(*) FROM platform.integration_authorization_checks WHERE tenant_id=$1 AND receiver_id=$2 AND check_id=$3",crm,tx);
            observed.Parameters.AddWithValue(tenant);
            observed.Parameters.AddWithValue(receiver);
            observed.Parameters.AddWithValue(id);
            return (long)(await observed.ExecuteScalarAsync())!;
        }

        var good=input with { CheckId=Guid.NewGuid() };
        Assert.NotNull(await gate.CheckAsync(peer,good,Guid.NewGuid(),default));
        Assert.Equal(1L,await Count(good.CheckId));
        Assert.Equal(System.Net.HttpStatusCode.OK,await primaryFixture.ReplayMetadataStatusAsync(receiver,good.CheckId));

        async Task Denied(AuthorizationGateInput request)
        {
            var error=await Assert.ThrowsAsync<VaultSecretException>(()=>gate.CheckAsync(peer,request,Guid.NewGuid(),default));
            Assert.NotEqual(Guid.Empty,error.CorrelationId);
            Assert.Equal(0L,await Count(request.CheckId));
            Assert.Equal(System.Net.HttpStatusCode.NotFound,await primaryFixture.ReplayMetadataStatusAsync(receiver,request.CheckId));
        }
        await separate.SetSealedAsync(true);
        await Denied(input with { CheckId=Guid.NewGuid() });
        await separate.SetSealedAsync(false);
        var ambiguous=input with { CheckId=Guid.NewGuid() };
        fault.DropFor(receiver,ambiguous.CheckId);
        await Denied(ambiguous);
        Assert.True(fault.Dropped);
        Assert.Equal(System.Net.HttpStatusCode.OK,await separate.ReplayMetadataStatusAsync(receiver,ambiguous.CheckId));
        Assert.Null(await gate.CheckAsync(peer,ambiguous,Guid.NewGuid(),default));
        Assert.Equal(0L,await Count(ambiguous.CheckId));
        Assert.Equal(System.Net.HttpStatusCode.NotFound,await primaryFixture.ReplayMetadataStatusAsync(receiver,ambiguous.CheckId));
    }
}
