using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Crm.Client;

// Disposable SDK consumer used by integration tests. No key, body, signature,
// credential, or HTTP response contents are written to stdout/stderr.
if (args.Length != 2 || !Uri.TryCreate(args[0], UriKind.Absolute, out var origin) || !Guid.TryParse(args[1], out var connection)) return 2;
var keyText = await Console.In.ReadLineAsync();
if (keyText is null) return 2;
var key = Convert.FromBase64String(keyText);
try
{
    using var sender = new DirectEventSender(origin);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var body = Encoding.UTF8.GetBytes("{ \"specversion\": \"1.0\", \"id\": \"packaged-sdk\", \"source\": \"urn:test\", \"type\": \"test\", \"time\": \"2026-12-01T12:00:00Z\", \"data\": { \"email\": \"sample@example.test\" } }");
    Guid? receiptId = null;
    foreach (var expectedStatus in new[] { "accepted", "duplicate" })
    {
        using var response = await sender.SendAsync(connection, "synthetic", "packaged-sdk", 1, DateTimeOffset.UtcNow, key, body, timeout.Token);
        if (response.StatusCode != HttpStatusCode.Accepted) return 1;
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        var id = json.RootElement.GetProperty("inboxId").GetGuid();
        if (json.RootElement.GetProperty("status").GetString() != expectedStatus || (receiptId.HasValue && receiptId.Value != id)) return 1;
        receiptId = id;
    }
    Console.WriteLine("DIRECT_SENDER_OK");
    return 0;
}
finally { CryptographicOperations.ZeroMemory(key); }
