using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Platform.Api.Identity;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration.Fixtures;

internal static class MembershipAuthorityListenerFixture
{
    internal static async Task CheckAsync(string issuer, Func<Task<ICollection<SecurityKey>>> keys, Func<string,Task<bool>> active,
        Func<Task> logout, string user, string peer, string wrongAudience, string subject, MembershipPublicationFixture publication, CancellationToken ct)
    {
        string? reason=null;
        var initial=await MembershipAuthorityToken.VerifyAsync(user,issuer,await keys(),failure=>reason=failure);
        Assert.True(initial is not null,"expected verified live issuer JWT ("+reason+")");
        Assert.True(await active(user),"expected active issuer introspection for target client");
        using var rootKey = RSA.Create(2048);
        using var clientKey = RSA.Create(2048);
        using var otherKey = RSA.Create(2048);
        using var serverKey = RSA.Create(2048);
        using var root = IntegrationReceiverCertificateTests.Authority(rootKey);
        using var clientCertificate = IntegrationReceiverCertificateTests.Client(root,clientKey,true);
        using var otherCertificate = IntegrationReceiverCertificateTests.Client(root,otherKey,true);
        using var serverCertificate = IntegrationReceiverCertificateTests.Client(root,serverKey,false);
        var thumbprint = clientCertificate.GetCertHash(HashAlgorithmName.SHA256);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server=>server.Listen(IPAddress.Loopback,0,endpoint=>endpoint.UseHttps(https=>{
            https.ServerCertificate=serverCertificate;
            https.ClientCertificateMode=ClientCertificateMode.RequireCertificate;
            https.ClientCertificateValidation=(leaf,_,_)=>
                IntegrationReceiverCertificateVerifier.VerifyFixtureChain(leaf,[root],DateTimeOffset.UtcNow) is not null;
        })));
        await using var app = builder.Build();
        MembershipAuthorityChallenge? pending=null;
        var writerProfile=publication.Writer;
        var revoke=new MembershipRevokeRequest(publication.Tenant,publication.Target,1,Guid.NewGuid());
        TaskCompletionSource? awaitingBody=null;
        app.Run(async context=>{
            var leaf=await context.Connection.GetClientCertificateAsync(ct);
            var auth=context.Request.Headers.Authorization;
            context.Response.StatusCode=403;
            context.Response.Headers["X-Correlation-Id"]=Guid.NewGuid().ToString("N");
            context.Response.Headers["X-Reason"]="MEMBERSHIP_AUTHORITY_DENIED";
            if (context.Request.Method!="POST" || context.Request.ContentLength is null or <1 or >1024) return;
            if (leaf is null || !CryptographicOperations.FixedTimeEquals(leaf.GetCertHash(HashAlgorithmName.SHA256),thumbprint) ||
                DateTimeOffset.UtcNow >= leaf.NotAfter.ToUniversalTime() || auth.Count!=1 ||
                !AuthenticationHeaderValue.TryParse(auth[0],out var header) || header.Scheme!="Bearer" || header.Parameter is not { } value) return;
            var identity=await MembershipAuthorityToken.VerifyAsync(value,issuer,await keys());
            if (identity is null) return;
            Assert.Equal(subject,identity.Subject);
            using var body = new MemoryStream();
            Volatile.Read(ref awaitingBody)?.TrySetResult();
            await context.Request.Body.CopyToAsync(body,ct);
            var operation=SHA256.HashData(body.ToArray());
            if (!await active(value) || identity.ExpiresAt<=DateTimeOffset.UtcNow ||
                leaf.NotAfter.ToUniversalTime()<=DateTimeOffset.UtcNow) return;
            if (context.Request.Path=="/challenge")
            {
                var next=new MembershipAuthorityChallenge(identity,thumbprint,operation,leaf.NotAfter.ToUniversalTime());
                Volatile.Write(ref pending,next);
                context.Response.Headers["X-Challenge"]=next.Challenge;
            }
            else if (context.Request.Path=="/fixture/revoke")
            {
                Guid id;
                try
                {
                    using var json=System.Text.Json.JsonDocument.Parse(body.ToArray(),
                        new System.Text.Json.JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=2 });
                    if (json.RootElement.ValueKind!=System.Text.Json.JsonValueKind.Object ||
                        !json.RootElement.TryGetProperty("RequestId",out var valueId) || valueId.ValueKind!=System.Text.Json.JsonValueKind.String ||
                        !valueId.TryGetGuid(out id) || id==Guid.Empty) return;
                }
                catch (System.Text.Json.JsonException) { return; }
                var requested=revoke with {RequestId=id};
                if (!operation.AsSpan().SequenceEqual(requested.Digest()) || Volatile.Read(ref pending) is not { } claim) return;
                var result=await MembershipRevokePublication.PublishAsync(publication.Registrar,Volatile.Read(ref writerProfile),
                    publication.Witness,publication.Stream,requested,identity,thumbprint,claim,context.Request.Headers["X-Challenge"].ToString(),ct);
                context.Response.Headers["X-Correlation-Id"]=result.Correlation.ToString("N");
                if (result.Status!=MembershipPublicationStatus.Confirmed)
                {
                    context.Response.StatusCode=result.Status==MembershipPublicationStatus.AccessDenied ? 403 : 503;
                    context.Response.Headers["X-Reason"]=result.Reason;
                    return;
                }
            }
            else if (context.Request.Path!="/authenticate" || Volatile.Read(ref pending) is not { } issued ||
                !issued.Consume(context.Request.Headers["X-Challenge"].ToString(),identity,thumbprint,operation)) return;
            context.Response.Headers.Remove("X-Reason");
            context.Response.StatusCode=204;
        });
        await app.StartAsync(ct);
        HttpClient Client(X509Certificate2? leaf)
        {
            var handler=new HttpClientHandler {ServerCertificateCustomValidationCallback=(_,cert,_,_)=>cert is not null &&
                cert.GetCertHashString(HashAlgorithmName.SHA256)==serverCertificate.GetCertHashString(HashAlgorithmName.SHA256)};
            if (leaf is not null) handler.ClientCertificates.Add(leaf);
            return new(handler){BaseAddress=new Uri(app.Urls.Single())};
        }
        string? challenge=null;
        var correlations=new Dictionary<string,string>(StringComparer.Ordinal);
        async Task<HttpStatusCode> Send(HttpClient client,string token,string path="/authenticate",string body="tenant-a/revoke/v1")
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,path){Content=new StringContent(body)};
            if (challenge is not null) request.Headers.Add("X-Challenge",challenge);
            request.Headers.Authorization=new("Bearer",token);
            using var result=await client.SendAsync(request,ct);
            if (result.Headers.TryGetValues("X-Challenge",out var values)) challenge=values.Single();
            if (path=="/fixture/revoke" && result.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.NoContent)
            {
                var correlation=result.Headers.GetValues("X-Correlation-Id").Single();
                if (!correlations.TryAdd(body,correlation)) Assert.Equal(correlations[body],correlation);
                if (result.StatusCode==HttpStatusCode.ServiceUnavailable)
                    Assert.Equal("MEMBERSHIP_REVOKE_OUTCOME_UNVERIFIED",result.Headers.GetValues("X-Reason").Single());
            }
            return result.StatusCode;
        }
        using var trusted=Client(clientCertificate);
        using var different=Client(otherCertificate);
        using var missing=Client(null);
        Assert.Equal(HttpStatusCode.Forbidden,await Send(trusted,user));
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/challenge"));
        Assert.Equal(HttpStatusCode.Forbidden,await Send(trusted,user,body:"tenant-b/revoke/v1"));
        Assert.Equal(HttpStatusCode.Forbidden,await Send(trusted,peer));
        Assert.Equal(HttpStatusCode.Forbidden,await Send(trusted,wrongAudience));
        Assert.Equal(HttpStatusCode.Forbidden,await Send(different,user));
        await Assert.ThrowsAnyAsync<HttpRequestException>(()=>Send(missing,user));
        var competing=await Task.WhenAll(Send(trusted,user),Send(trusted,user));
        Assert.Equal(new[]{HttpStatusCode.NoContent,HttpStatusCode.Forbidden},competing.Order().ToArray());
        Assert.Equal(HttpStatusCode.Forbidden,await Send(trusted,user));
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/challenge"));
        var previous=revoke with { RequestId=Guid.NewGuid() };
        var oldBody=System.Text.Encoding.UTF8.GetString(previous.Content());
        Volatile.Write(ref writerProfile,publication.Local.ApplicationConnectionString);
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/challenge",oldBody));
        Assert.Equal(HttpStatusCode.ServiceUnavailable,await Send(trusted,user,"/fixture/revoke",oldBody));
        await using (var witnessAdmin=new Npgsql.NpgsqlConnection(publication.External.MigrationConnectionString))
        {
            await witnessAdmin.OpenAsync(ct);
            await using var pendingClaim=new Npgsql.NpgsqlCommand("SELECT claim FROM membership_witness.revoke_claims",witnessAdmin);
            var claim=(Guid)(await pendingClaim.ExecuteScalarAsync(ct))!;
            Assert.Equal(Platform.Infrastructure.Persistence.MembershipCancellationStatus.Cancelled,
                await Platform.Infrastructure.Persistence.MembershipRevokeCancellation.CancelAsync(publication.LocalRecovery,
                    publication.WitnessRecovery,publication.Stream,publication.Tenant,claim,ct));
        }
        Volatile.Write(ref writerProfile,publication.Writer);
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/challenge",oldBody));
        Assert.Equal(HttpStatusCode.ServiceUnavailable,await Send(trusted,user,"/fixture/revoke",oldBody));
        var revokeBody=System.Text.Encoding.UTF8.GetString(revoke.Content());
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/challenge",revokeBody));
        // A captured old lease cannot authorize this otherwise identical request with a fresh identity.
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/challenge",oldBody));
        Assert.Equal(HttpStatusCode.Forbidden,await Send(trusted,user,"/fixture/revoke",revokeBody));
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/challenge",revokeBody));
        var options=new Npgsql.NpgsqlConnectionStringBuilder(publication.Writer){SslMode=Npgsql.SslMode.Disable,Pooling=false};
        await using (var drop=await PostgresCommitDropProxy.StartAsync(options.Host,options.Port))
        {
            options.Host="127.0.0.1"; options.Port=drop.Port; drop.DropNextCommitAcknowledgement();
            Volatile.Write(ref writerProfile,options.ConnectionString);
            Assert.Equal(HttpStatusCode.ServiceUnavailable,await Send(trusted,user,"/fixture/revoke",revokeBody));
            Assert.True(drop.DroppedCommit);
        }
        Volatile.Write(ref writerProfile,publication.Writer);
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/challenge",revokeBody));
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/fixture/revoke",revokeBody));
        Assert.Equal(HttpStatusCode.Forbidden,await Send(trusted,user,"/fixture/revoke",revokeBody));
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/challenge",revokeBody));
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/fixture/revoke",revokeBody));
        Assert.Equal(HttpStatusCode.NoContent,await Send(trusted,user,"/challenge"));
        Assert.NotEqual(correlations[oldBody],correlations[revokeBody]);
        await using (var read=new Npgsql.NpgsqlConnection(publication.Local.MigrationConnectionString))
        {
            await read.OpenAsync(ct);
            await using var audits=new Npgsql.NpgsqlCommand("SELECT count(*) FROM audit.entries WHERE action='membership.updated'",read);
            Assert.Equal(1L,await audits.ExecuteScalarAsync(ct));
        }
        var payload="tenant-a/revoke/v1"u8.ToArray();
        var finishBody=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref awaitingBody,reading);
        using var slow=new HttpRequestMessage(HttpMethod.Post,"/authenticate"){Content=new PausedContent(payload,finishBody.Task,ct)};
        slow.Headers.Authorization=new("Bearer",user);
        slow.Headers.Add("X-Challenge",challenge);
        var response=trusted.SendAsync(slow,ct);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5),ct);
            Assert.True(await active(user));
            await logout();
            Assert.False(await active(user));
            Assert.Equal(initial,await MembershipAuthorityToken.VerifyAsync(user,issuer,await keys()));
        }
        finally { finishBody.TrySetResult(); }
        using var denied=await response;
        Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
        // A direct test-only consumption proves this exact lease was neither expired nor spent.
        Assert.True(pending!.Consume(challenge!,initial!,thumbprint,SHA256.HashData(payload)));
    }

    private sealed class PausedContent(byte[] payload,Task release,CancellationToken cancellation) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length=payload.Length; return true; }
        protected override async Task SerializeToStreamAsync(Stream stream,TransportContext? context)
        {
            await stream.WriteAsync(payload.AsMemory(0,1),cancellation);
            await stream.FlushAsync(cancellation);
            await release.WaitAsync(cancellation);
            await stream.WriteAsync(payload.AsMemory(1),cancellation);
        }
    }
}
