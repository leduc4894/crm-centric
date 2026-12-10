using System.Text;
using Integration.Fixtures;
using Platform.Infrastructure.Integrations;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class DirectActionOutboxTests : DirectActionTransitFixture
{
    [Fact]
    public async Task CiphertextSwapAcrossTenantOrActionFailsAuthentication()
    {
        var tenant = Guid.NewGuid(); var connection = Guid.NewGuid(); var action = Guid.NewGuid();
        var transit = new DirectActionTransit(encryptIdentity, decryptIdentity);
        var payload = Encoding.UTF8.GetBytes("synthetic-action-payload");
        var cipher = await transit.EncryptAsync(tenant, connection, action, 1, payload, default);
        Assert.True(cipher.Success); Assert.NotNull(cipher.Ciphertext);
        var decoded = await transit.DecryptAsync(tenant, connection, action, 1, cipher.Ciphertext!, default);
        Assert.True(decoded.Success); Assert.Equal(payload, decoded.Plaintext);
        foreach (var (t,c,a,v) in new[] { (Guid.NewGuid(),connection,action,1), (tenant,Guid.NewGuid(),action,1), (tenant,connection,Guid.NewGuid(),1), (tenant,connection,action,2) })
        {
            var swapped = await transit.DecryptAsync(t,c,a,v,cipher.Ciphertext!,default);
            Assert.False(swapped.Success); Assert.Null(swapped.Plaintext); Assert.NotEqual(Guid.Empty,swapped.CorrelationId);
        }
    }

    [Fact]
    public async Task NoFallbackIfKeyUnavailable()
    {
        var transit = new DirectActionTransit(encryptIdentity, decryptIdentity);
        await bao.SealAsync();
        var result = await transit.EncryptAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, "sensitive"u8.ToArray(), default);
        Assert.False(result.Success); Assert.Null(result.Ciphertext); Assert.NotEqual(Guid.Empty,result.CorrelationId);
    }
    [Fact]
    public async Task TransitOutageNoPreparedIntent()
    {
        var outbox = new DirectActionOutbox(new DirectActionTransit(encryptIdentity,decryptIdentity));
        await bao.SealAsync();
        var result=await outbox.PrepareAsync(Guid.NewGuid(),Guid.NewGuid(),1,1,Guid.NewGuid(),null,null,"synthetic-private"u8.ToArray(),default);
        Assert.False(result.Success); Assert.Null(result.Intent); Assert.NotEqual(Guid.Empty,result.CorrelationId);
        Assert.DoesNotContain("synthetic-private",result.ToString());
    }
    [Fact]
    public async Task KeyRotationPreservesOpenCiphertext()
    {
        var tenant=Guid.NewGuid();var connection=Guid.NewGuid();var action=Guid.NewGuid();
        var transit=new DirectActionTransit(encryptIdentity,decryptIdentity);var body="synthetic-action"u8.ToArray();
        var before=await transit.EncryptAsync(tenant,connection,action,1,body,default);Assert.True(before.Success);
        await RotateActionKeyAsync();
        var after=await transit.EncryptAsync(tenant,connection,action,1,body,default);Assert.True(after.Success);Assert.NotEqual(before.Ciphertext,after.Ciphertext);
        var restored=await transit.DecryptAsync(tenant,connection,action,1,before.Ciphertext!,default);Assert.True(restored.Success);Assert.Equal(body,restored.Plaintext);
    }
}
