using System.Text.Json.Nodes;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class OutboundReceiptTests
{
    [Fact]
    public void Independent_signature_binds_every_field_and_expires_at_deadline()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "../../../../../docs/contracts/fixtures/outbound-credential-receipt.json");
        var vector = JsonNode.Parse(File.ReadAllBytes(file))!;
        var key = Convert.FromHexString((string)vector["publicKeyHex"]!);
        var receipt = vector["receipt"]!.AsObject();
        var expected = receipt.DeepClone().AsObject();
        expected.Remove("signature");
        Assert.True(OutboundReceiverReceipt.Verify(receipt, expected, key, 1700000299));
        Assert.False(OutboundReceiverReceipt.Verify(receipt, expected, key, 1700000300));
        foreach (var field in receipt.Select(pair => pair.Key))
        {
            var invalid = receipt.DeepClone().AsObject();
            invalid.Remove(field);
            Assert.False(OutboundReceiverReceipt.Verify(invalid, expected, key, 1700000299));
        }
        var wrongScope = expected.DeepClone().AsObject();
        wrongScope["scopes"] = new JsonArray("record.read");
        Assert.False(OutboundReceiverReceipt.Verify(receipt, wrongScope, key, 1700000299));
        var wrongToken = receipt.DeepClone().AsObject();
        wrongToken["tokenSha256"] = new string('a', 64);
        var expectedWrongToken = wrongToken.DeepClone().AsObject();
        expectedWrongToken.Remove("signature");
        Assert.False(OutboundReceiverReceipt.Verify(wrongToken, expectedWrongToken, key, 1700000299));
    }
}
