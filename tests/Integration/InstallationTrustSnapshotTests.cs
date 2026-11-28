using System.Text;
using System.Text.Json;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationTrustSnapshotTests
{
    private const string Valid = """
        {"publishers":[{"moduleId":"com.example.demo","keyId":"key-1","publicKey":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=","status":"active","allowedOrigins":["https://module.example"]}],"namespaces":[{"moduleId":"com.example.demo","prefix":"demo."}]}
        """;

    [Fact]
    public void Strict_snapshot_constructs_existing_publisher_trust_profile()
    {
        var snapshot = InstallationTrustSnapshotParser.Parse(7, Encoding.UTF8.GetBytes(Valid));
        Assert.Equal(7, snapshot.Revision);
        var publisher = Assert.Single(snapshot.Entries);
        Assert.Equal("com.example.demo", publisher.ModuleId);
        Assert.Equal(PublisherKeyStatus.Active, publisher.Status);
        Assert.Equal(32, publisher.PublicKey.Length);
        Assert.Equal("https://module.example/", Assert.Single(publisher.AllowedOrigins).AbsoluteUri);
        Assert.Equal("demo.", snapshot.EventNamespaces["com.example.demo"]);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("short-key")]
    [InlineData("duplicate-key")]
    [InlineData("bad-status")]
    [InlineData("noncanonical-origin")]
    [InlineData("origin-path")]
    [InlineData("invalid-prefix")]
    public void Invalid_or_ambiguous_snapshot_fails_closed(string mutation)
    {
        var changed = mutation switch {
            "duplicate" => Valid.Replace("\"publishers\":", "\"publishers\":[],\"publishers\":"),
            "unknown" => Valid.Replace("\"status\":\"active\"", "\"status\":\"active\",\"extra\":true"),
            "short-key" => Valid.Replace("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", "AA=="),
            "duplicate-key" => Valid.Replace("}],\"namespaces\"", "},{\"moduleId\":\"com.example.demo\",\"keyId\":\"key-1\",\"publicKey\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\",\"status\":\"active\",\"allowedOrigins\":[\"https://module.example\"]}],\"namespaces\""),
            "bad-status" => Valid.Replace("\"active\"", "\"unknown\""),
            "noncanonical-origin" => Valid.Replace("https://module.example", "https://MODULE.example:443"),
            "origin-path" => Valid.Replace("https://module.example", "https://module.example/path"),
            _ => Valid.Replace("\"demo.\"", "\"crm.\"")
        };
        using var syntacticallyValid = JsonDocument.Parse(changed);
        Assert.Throws<InvalidDataException>(() => InstallationTrustSnapshotParser.Parse(7, Encoding.UTF8.GetBytes(changed)));
    }
}
