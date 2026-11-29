using Platform.Api.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationDecisionInputTests
{
    private static readonly string Hash=new('a',64);

    [Fact]
    public void Consent_requires_exact_hash_unique_canonical_origins_and_no_extra_properties()
    {
        Assert.True(InstallationDecisionInput.TryConsent($$"""{"manifestHash":"{{Hash}}","approvedOrigins":["https://example.test"]}""",out var input));
        Assert.Equal(Hash,input!.ManifestHash); Assert.Equal(new[] { "https://example.test" },input.Origins);
        foreach (var value in new[]
        {
            $$"""{"manifestHash":"{{Hash}}","approvedOrigins":[],"unknown":1}""",
            $$"""{"manifestHash":"{{Hash}}","manifestHash":"{{Hash}}","approvedOrigins":[]}""",
            $$"""{"manifestHash":"{{Hash}}","approvedOrigins":["https://example.test","https://example.test"]}""",
            $$"""{"manifestHash":"{{Hash}}","approvedOrigins":["https://example.test/"]}""",
            $$"""{"manifestHash":"{{Hash.ToUpperInvariant()}}","approvedOrigins":[]}"""
        }) Assert.False(InstallationDecisionInput.TryConsent(value,out _));
    }

    [Fact]
    public void Approval_requires_exact_sets_and_strong_revision()
    {
        Assert.True(InstallationDecisionInput.TryApproval($$"""{"manifestHash":"{{Hash}}","schemaHashes":["{{Hash}}"],"grantedScopes":["demo.read"],"approvedOrigins":[]}""",out var input));
        Assert.Single(input!.SchemaHashes); Assert.Equal("demo.read",Assert.Single(input.Scopes));
        Assert.False(InstallationDecisionInput.TryApproval($$"""{"manifestHash":"{{Hash}}","schemaHashes":["{{Hash}}","{{Hash}}"],"grantedScopes":[],"approvedOrigins":[]}""",out _));
        Assert.False(InstallationDecisionInput.TryApproval($$"""{"manifestHash":"{{Hash}}","schemaHashes":[],"grantedScopes":["bad scope"],"approvedOrigins":[]}""",out _));
        Assert.True(InstallationDecisionInput.TryRevision("\"v123\"",out var revision)); Assert.Equal(123,revision);
        foreach (var value in new[] { "v1", "W/\"v1\"", "\"v01\"", "\"v0\"", "*", "\"v1\",\"v2\"" })
            Assert.False(InstallationDecisionInput.TryRevision(value,out _));
    }
}
