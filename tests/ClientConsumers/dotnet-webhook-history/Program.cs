using Crm.Client;
using Crm.Client.Models;

// This source compiled against the pre-installation SDK. Schema3/4/5 were
// the public parameter types for webhook key, event ID and timestamp.
Schema3 key = default;
Schema4 eventId = default;
Schema5 timestamp = default;
var request = new IngestIntegrationEventRequest(default, key, eventId, timestamp);
Schema3 oldKey = request.XWebhookKeyId;
Schema4 oldEvent = request.XEventId;
Schema5 oldTimestamp = request.XEventTimestamp;
_ = (Action<ApiDefaultClient, IApiDefaultClient>)HistoricalMethods;
Console.WriteLine("HISTORICAL_WEBHOOK_SOURCE_OK");

// Compile both historic public method signatures without making a network call.
static void HistoricalMethods(ApiDefaultClient concrete, IApiDefaultClient contract)
{
    Func<JsonUuid.Source, Schema3.Source, Schema4.Source, Schema5.Source, CloudEvent.Source,
        CancellationToken, Corvus.Text.Json.OpenApi.ValidationMode, Corvus.Text.Json.OpenApi.ValidationMode,
        ValueTask<IngestIntegrationEventResponse>> a = concrete.IngestIntegrationEventAsync;
    Func<JsonUuid.Source, Schema3.Source, Schema4.Source, Schema5.Source, CloudEvent.Source,
        CancellationToken, Corvus.Text.Json.OpenApi.ValidationMode, Corvus.Text.Json.OpenApi.ValidationMode,
        ValueTask<IngestIntegrationEventResponse>> b = contract.IngestIntegrationEventAsync;
    Func<JsonUuid.Source, Schema3.Source, Schema4.Source, Schema5.Source, CloudEvent.Source<object>,
        CancellationToken, Corvus.Text.Json.OpenApi.ValidationMode, Corvus.Text.Json.OpenApi.ValidationMode,
        ValueTask<IngestIntegrationEventResponse>> c = concrete.IngestIntegrationEventAsync<object>;
    Func<JsonUuid.Source, Schema3.Source, Schema4.Source, Schema5.Source, CloudEvent.Source<object>,
        CancellationToken, Corvus.Text.Json.OpenApi.ValidationMode, Corvus.Text.Json.OpenApi.ValidationMode,
        ValueTask<IngestIntegrationEventResponse>> d = contract.IngestIntegrationEventAsync<object>;
    _ = a; _ = b; _ = c; _ = d;
}
