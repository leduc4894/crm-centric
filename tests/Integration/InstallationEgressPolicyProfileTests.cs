using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationEgressPolicyProfileTests
{
    [Theory]
    [InlineData("https://xn--bcher-kva.example", true)]
    [InlineData("https://xn--a.example", false)]
    [InlineData("https://MODULE.example", false)]
    [InlineData("https://module.example:443", false)]
    [InlineData("https://module.example/path", false)]
    [InlineData("https://127.1", false)]
    [InlineData("https://[2001:db8::1]:8443", true)]
    public void Trusted_input_requires_canonical_origin_and_valid_alabel(string origin, bool valid)
    {
        if (valid) Assert.Equal(new[] { origin }, InstallationEgressPolicyProfile.Validate([origin]));
        else Assert.Throws<InvalidDataException>(() => InstallationEgressPolicyProfile.Validate([origin]));
    }

    [Fact]
    public void Duplicate_origins_are_rejected()
    {
        Assert.Throws<InvalidDataException>(() => InstallationEgressPolicyProfile.Validate(["https://module.example","https://module.example"]));
    }
}
