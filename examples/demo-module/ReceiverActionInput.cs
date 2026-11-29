using System.Text.Json;

// The action is not authorized by shape validation. The caller must bind these
// exact bytes to a fresh gate decision and a durable idempotent local effect.
internal static class ReceiverActionInput
{
    internal static bool TryParse(ReadOnlyMemory<byte> bytes,string? idempotency,out Guid run,out string externalId,out string message)
    {
        run=Guid.Empty; externalId=""; message="";
        if (bytes.Length is <1 or >262144 || !Guid.TryParseExact(idempotency,"D",out var key) || key==Guid.Empty || idempotency!=key.ToString("D")) return false;
        try
        {
            using var json=JsonDocument.Parse(bytes,new JsonDocumentOptions { AllowDuplicateProperties=false,MaxDepth=6 });
            var root=json.RootElement;
            if (!Fields(root,"actionId","actionRunId","contactRef","input") || Text(root,"actionId")!="demo.echo.v1" || Text(root,"actionRunId")!=idempotency) return false;
            var contact=root.GetProperty("contactRef"); var input=root.GetProperty("input");
            if (!Fields(contact,"entityType","externalId") || Text(contact,"entityType")!="demo.member" || !Fields(input,"message")) return false;
            var parsedExternalId=Text(contact,"externalId"); var parsedMessage=Text(input,"message");
            if (parsedExternalId.EnumerateRunes().Count() is <1 or >256 || parsedMessage.EnumerateRunes().Count() is <1 or >500) return false;
            externalId=parsedExternalId; message=parsedMessage;
            run=key; return true;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException) { return false; }
    }
    private static bool Fields(JsonElement value,params string[] names) => value.ValueKind==JsonValueKind.Object && value.GetPropertyCount()==names.Length &&
        value.EnumerateObject().All(property => names.Contains(property.Name,StringComparer.Ordinal));
    private static string Text(JsonElement value,string name) => value.GetProperty(name).GetString() ?? throw new InvalidOperationException();
}
