using Microsoft.Extensions.Configuration;
using Platform.Api.Identity;
using Xunit;

namespace Integration;

public sealed class DefaultOrganizationTests
{
    private const string Canonical = "abcdef01-2345-6789-abcd-ef0123456789";

    private static IConfiguration Config(string? value) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            value is null ? [] : new Dictionary<string, string?> { ["DefaultOrganization:TenantId"] = value }).Build();

    [Fact]
    public void Parse_accepts_canonical_nonzero_id() =>
        Assert.Equal(Guid.Parse(Canonical), DefaultOrganizationOptions.Parse(Config(Canonical)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("ABCDEF01-2345-6789-ABCD-EF0123456789")]
    [InlineData("{" + Canonical + "}")]
    [InlineData(" " + Canonical)]
    [InlineData(Canonical + " ")]
    [InlineData("not-a-guid")]
    public void Parse_rejects_invalid_configuration_without_echoing_value(string? value)
    {
        var error = Assert.Throws<ArgumentException>(() => DefaultOrganizationOptions.Parse(Config(value)));
        Assert.Equal("DEFAULT_ORGANIZATION_CONFIGURATION_INVALID", error.Message);
    }
}
