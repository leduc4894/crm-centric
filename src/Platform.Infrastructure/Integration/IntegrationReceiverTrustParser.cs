using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Infrastructure.Integration;

internal sealed record IntegrationReceiverIdentity(Guid Id,string CertificateSha256,bool Active)
{ public override string ToString() => nameof(IntegrationReceiverIdentity); }
internal sealed record IntegrationReceiverBinding(string Issuer,string ClientId,string Audience,Guid ReceiverId,Guid TenantId,Guid InstallationId,Guid GenerationId,ImmutableArray<string> Scopes,bool Active)
{ public override string ToString() => nameof(IntegrationReceiverBinding); }
internal sealed record IntegrationReceiverTrustSnapshot(ImmutableArray<IntegrationReceiverIdentity> Receivers,ImmutableArray<IntegrationReceiverBinding> Bindings)
{ public override string ToString() => nameof(IntegrationReceiverTrustSnapshot); }

// Shape/ambiguity checks only; this is not receiver deployment attestation,
// certificate validation, token introspection, tenant authorization or allow.
internal static class IntegrationReceiverTrustParser
{
    internal static IntegrationReceiverTrustSnapshot Parse(ReadOnlyMemory<byte> body)
    {
        if (body.Length is <1 or >262144) throw Invalid();
        try
        {
            using var document=JsonDocument.Parse(body,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=8 });
            var root=document.RootElement; Fields(root,"receivers","bindings");
            var receiverElements=root.GetProperty("receivers"); var bindingElements=root.GetProperty("bindings");
            if (receiverElements.ValueKind!=JsonValueKind.Array || bindingElements.ValueKind!=JsonValueKind.Array || receiverElements.GetArrayLength()>1024 || bindingElements.GetArrayLength()>4096) throw Invalid();
            var receivers=ImmutableArray.CreateBuilder<IntegrationReceiverIdentity>(); var ids=new HashSet<Guid>(); var certificates=new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in receiverElements.EnumerateArray())
            {
                Fields(element,"id","certificateSha256","status");
                var id=Id(element,"id"); var certificate=Text(element,"certificateSha256",64); var active=Status(element);
                if (certificate.Length!=64 || certificate.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')) || !ids.Add(id) || !certificates.Add(certificate)) throw Invalid();
                receivers.Add(new(id,certificate,active));
            }
            var bindings=ImmutableArray.CreateBuilder<IntegrationReceiverBinding>(); var keys=new HashSet<(string,string,string)>();
            var clientBindings=new Dictionary<(string Issuer,string Client),(Guid Tenant,Guid Installation,Guid Generation)>();
            foreach (var element in bindingElements.EnumerateArray())
            {
                Fields(element,"issuer","clientId","audience","receiverId","tenantId","installationId","generationId","scopes","status");
                var issuer=Text(element,"issuer",2048); var client=Text(element,"clientId",512); var audience=Text(element,"audience",2048);
                var receiver=Id(element,"receiverId"); var tenant=Id(element,"tenantId"); var installation=Id(element,"installationId"); var generation=Id(element,"generationId"); var active=Status(element);
                if (!ManifestUrlIdentity.TryCanonicalize(issuer,out _) || !ids.Contains(receiver) || !keys.Add((issuer,client,audience))) throw Invalid();
                var identity=(tenant,installation,generation);
                if (clientBindings.TryGetValue((issuer,client),out var existing) && existing!=identity) throw Invalid();
                clientBindings[(issuer,client)]=identity;
                var scopeElement=element.GetProperty("scopes"); if (scopeElement.ValueKind!=JsonValueKind.Array || scopeElement.GetArrayLength()>256) throw Invalid();
                var scopes=ImmutableArray.CreateBuilder<string>(); var seen=new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in scopeElement.EnumerateArray())
                {
                    if (item.ValueKind!=JsonValueKind.String || item.GetString() is not { Length:>0 and <=128 } scope ||
                        !Regex.IsMatch(scope,"\\A[a-z][a-zA-Z0-9.-]*\\z",RegexOptions.CultureInvariant) || !seen.Add(scope)) throw Invalid();
                    scopes.Add(scope);
                }
                bindings.Add(new(issuer,client,audience,receiver,tenant,installation,generation,scopes.ToImmutable(),active));
            }
            return new(receivers.ToImmutable(),bindings.ToImmutable());
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        { throw Invalid(); }
    }
    private static void Fields(JsonElement value,params string[] names)
    {
        if (value.ValueKind!=JsonValueKind.Object || value.GetPropertyCount()!=names.Length || value.EnumerateObject().Any(p => !names.Contains(p.Name,StringComparer.Ordinal))) throw Invalid();
    }
    private static string Text(JsonElement value,string field,int limit)
    {
        var item=value.GetProperty(field);
        if (item.ValueKind!=JsonValueKind.String || item.GetString() is not { Length:>0 } text || text.Length>limit || string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl)) throw Invalid();
        return text;
    }
    private static Guid Id(JsonElement value,string field)
    {
        var text=Text(value,field,36);
        if (!Guid.TryParseExact(text,"D",out var id) || id==Guid.Empty || id.ToString("D")!=text) throw Invalid();
        return id;
    }
    private static bool Status(JsonElement value) => Text(value,"status",7) switch { "active" => true, "revoked" => false, _ => throw Invalid() };
    private static InvalidDataException Invalid() => new("INTEGRATION_RECEIVER_TRUST_INVALID");
}
