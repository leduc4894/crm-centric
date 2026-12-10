using Corvus.Text.Json;
using Crm.Client.Models;

static bool Valid(string value, string slot)
{
    string json = System.Text.Json.JsonSerializer.Serialize(new { slot, value });
    using var parsed = ParsedJsonDocument<DirectCredentialWriteSchema>.Parse(json);
    return parsed.RootElement.EvaluateSchema();
}
string hmac = new string('A', 43) + "=";
if (!Valid("example", "outbound-api-key") || !Valid(hmac, "inbound-hmac")) throw new Exception("valid input rejected");
foreach (string suffix in new[] { "\n", "\r", "\r\n" })
    if (Valid("example" + suffix, "outbound-api-key") || Valid(hmac + suffix, "inbound-hmac")) throw new Exception("terminator accepted");
