using System.Text.Json;
using System.Runtime.CompilerServices;
using Corvus.Text.Json;

internal static class DirectActionDeliveryConsumerChecks
{
    private static void Check(bool value) { if (!value) throw new InvalidOperationException("SDK_ACTION_CONSUMER_ASSERTION_FAILED"); }
    [ModuleInitializer]
    internal static void Run()
    {
foreach (var (payload, valid) in new[] {
    ("{\"items\":[],\"nextCursor\":null}", true),
    ("{\"items\":[]}", false),
    ("{\"items\":[],\"nextCursor\":null,\"payload\":{}}", false)
}) {
    using var page = ParsedJsonDocument<Crm.Client.Models.DirectActionDeliveryPage>.Parse(payload);
    Check(page.RootElement.EvaluateSchema() == valid);
}
// Contract v2 is exercised through the generated .NET package, including its
// default and conditional receiver capability, not just the source schema.
foreach (var (payload, valid) in new[] {
    ("{}", true),
    ("{\"deliveryGuarantee\":\"unverified\"}", true),
    ("{\"deliveryGuarantee\":\"receiver_idempotent\",\"dedupRetentionSeconds\":86400}", true),
    ("{\"deliveryGuarantee\":\"receiver_idempotent\"}", false),
    ("{\"deliveryGuarantee\":\"receiver_idempotent\",\"dedupRetentionSeconds\":86399}", false),
    ("{\"deliveryGuarantee\":\"unknown\"}", false),
    ("{\"completionGuarantee\":\"synchronous_effect\"}", true),
    ("{\"completionGuarantee\":\"unknown\"}", false),
    ("{\"unknown\":true}", false)
}) {
    using var capability = ParsedJsonDocument<Crm.Client.Models.DirectActionDeliveryCapability>.Parse(payload);
    Check(capability.RootElement.EvaluateSchema() == valid);
    if (payload == "{}") { Check(capability.RootElement.DeliveryGuarantee.ToString() == "unverified"); Check(capability.RootElement.CompletionGuarantee.ToString() == "unverified"); }
}
foreach (var (payload, valid) in new[] {
    ("{\"mode\":\"receiver_permanent_dedup_v1\"}", true),
    ("{}", false),
    ("{\"mode\":\"receiver_idempotent\"}", false),
    ("{\"mode\":\"receiver_permanent_dedup_v1\",\"dedupRetentionSeconds\":86400}", false)
}) {
    using var capability = ParsedJsonDocument<Crm.Client.Models.DirectActionPermanentDedupCapability>.Parse(payload);
    Check(capability.RootElement.EvaluateSchema() == valid);
}
foreach (var (path, valid) in new[] { ("/v1/actions", true), ("//host/path", false), ("/a/../b", false), ("/a\\b", false) }) {
    var json = JsonSerializer.Serialize(new { method = "POST", path, schemaVersion = 1, emailPointer = "/email", inputSchema = new { }, outputSchema = new { } });
    using var entry = ParsedJsonDocument<Crm.Client.Models.DirectActionCatalogEntryV2>.Parse(json);
    Check(entry.RootElement.EvaluateSchema() == valid);
}
    }
}
