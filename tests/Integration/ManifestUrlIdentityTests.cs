using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class ManifestUrlIdentityTests
{
    [Theory]
    [InlineData("https://EXAMPLE.test:443", "https://example.test/")]
    [InlineData("HTTPS://Example.TEST:8443/a%2Fb//%7e", "https://example.test:8443/a%2Fb//%7e")]
    [InlineData("https://example.test/%7E", "https://example.test/%7E")]
    [InlineData("https://example.test/a/%252e/b", "https://example.test/a/%252e/b")]
    [InlineData("https://example.test:00444/a", "https://example.test:444/a")]
    [InlineData("https://192.0.2.1/x", "https://192.0.2.1/x")]
    [InlineData("https://[2001:0DB8:0:0:0:0:0:1]:443/x", "https://[2001:db8::1]/x")]
    [InlineData("https://xn--bcher-kva.example/x", "https://xn--bcher-kva.example/x")]
    public void Canonicalizes_only_approved_parts(string input, string expected)
    {
        Assert.True(ManifestUrlIdentity.TryCanonicalize(input, out var result));
        Assert.Equal(expected, result);
        Assert.Equal(expected + ".sig.json", result + ".sig.json");
    }

    [Fact]
    public void Rejects_more_than_contract_maximum_length()
    {
        Assert.False(ManifestUrlIdentity.TryCanonicalize("https://example.test/" + new string('a', 2048), out _));
    }

    [Theory]
    [InlineData("http://example.test/x")]
    [InlineData("https://example.test/a?")]
    [InlineData("https://example.test/a#")]
    [InlineData("https://user@example.test/a")]
    [InlineData("https://@example.test/a")]
    [InlineData("https://example.test:/a")]
    [InlineData("https://example.test:0/a")]
    [InlineData("https://example.test:65536/a")]
    [InlineData("https://example.test/a/../b")]
    [InlineData("https://example.test/a/%2e%2E/b")]
    [InlineData("https://example.test/a/%2e./b")]
    [InlineData("https://example.test/a%zz")]
    [InlineData("https://example.test/a\\b")]
    [InlineData("https://example.test/a b")]
    [InlineData("https://example.test./a")]
    [InlineData("https://bücher.example/a")]
    [InlineData("https://127.1/a")]
    [InlineData("https://0x100.0.0.1/a")]
    [InlineData("https://999.999.999.999/a")]
    [InlineData("https://-bad.example/a")]
    [InlineData("https://example..test/a")]
    [InlineData("https://[::ffff:c000:201]/a")]
    [InlineData("https://192.168.001.1/a")]
    [InlineData("https://[::ffff:192.0.2.1]/a")]
    [InlineData("https://[fe80::1%25eth0]/a")]
    public void Rejects_invalid_or_ambiguous_identity(string input)
    {
        Assert.False(ManifestUrlIdentity.TryCanonicalize(input, out _));
    }
}
