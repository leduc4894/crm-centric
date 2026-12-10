using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectProbeProfileTests
{
    [Fact]
    public void OnlyOperatorApprovedOriginGetsItsFixedPath()
    {
        var profiles=new DirectProbeProfiles("https://api.example.com /health;https://other.example.com /readonly");
        Assert.Equal("https://api.example.com/health",profiles.Resolve("https://api.example.com/customer-supplied-path")!.AbsoluteUri);
        Assert.Null(profiles.Resolve("https://third.example.com"));
        Assert.Null(profiles.Resolve("https://api.example.com/?secret=value"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://api.example.com /health")]
    [InlineData("https://api.example.com/path /health")]
    [InlineData("https://user@api.example.com /health")]
    [InlineData("https://api.example.com //other.example.com")]
    [InlineData("https://api.example.com /a/../secret")]
    [InlineData("https://api.example.com /health?x=y")]
    [InlineData("https://api.example.com /%2fsecret")]
    [InlineData("https://api.example.com /health;https://api.example.com /other")]
    public void RejectsUnsafeOrAmbiguousOperatorProfileFormat(string setting) =>
        Assert.Throws<ArgumentException>(()=>new DirectProbeProfiles(setting));

    [Fact]
    public void NoConfigurationAllowsNoProbe() => Assert.Null(new DirectProbeProfiles(null).Resolve("https://api.example.com"));
}
