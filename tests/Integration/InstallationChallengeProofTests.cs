using System.Text;
using System.Text.Json;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class InstallationChallengeProofTests
{
    private static readonly Guid ChallengeId = Guid.Parse("00000000-0000-4000-8000-000000000003");
    private static readonly Guid InstallationId = Guid.Parse("00000000-0000-4000-8000-000000000002");
    private const string Proof = "69f059a56f1cffe90f5523869bff676a18be012cd13c0fe5157443989d983c63";
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    private static readonly InstallationChallenge Challenge = new(
        Guid.Parse("00000000-0000-4000-8000-000000000001"), InstallationId, ChallengeId,
        "/modules/demo.module/installations/" + InstallationId, "demo-key", "https://demo.example.net",
        new string('0', 64), new string('1', 64), 1700000000, 1700000300);

    [Fact]
    public void Verifies_public_vector_through_last_valid_second()
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new { challengeId = ChallengeId, proof = Proof });
        Assert.Null(Challenge.Verify(body, Key, 1700000299));
        Assert.Equal("CHALLENGE_EXPIRED", Challenge.Verify(body, Key, 1700000300));
        Assert.Equal("CHALLENGE_PROOF_INVALID", Challenge.Verify(body, new byte[32], 1700000299));
    }

    [Fact]
    public void Underlength_pending_key_cannot_authenticate_a_response()
    {
        var response = JsonSerializer.SerializeToUtf8Bytes(new { challengeId = ChallengeId, proof = Proof });
        Assert.Equal("CHALLENGE_BINDING_INVALID", Challenge.Verify(response, new byte[31], 1700000299));
    }

    [Fact]
    public void Rejects_underscore_in_pending_origin_before_using_the_key()
    {
        var response = JsonSerializer.SerializeToUtf8Bytes(new { challengeId = ChallengeId, proof = Proof });
        var challenge = Challenge with { Origin = "https://demo_test.example" };
        Assert.Equal("CHALLENGE_BINDING_INVALID", challenge.Verify(response, Key, 1700000299));
    }

    [Theory]
    [InlineData("challengeId")]
    [InlineData("proof")]
    [InlineData("pr\\u006fof")]
    [InlineData("extra")]
    public void Additional_response_field_invalidates_otherwise_valid_vector(string field)
    {
        var additional = field == "challengeId" ? ChallengeId.ToString() : Proof;
        var body = $$"""{"challengeId":"{{ChallengeId}}","proof":"{{Proof}}","{{field}}":"{{additional}}"}""";
        Assert.Equal("CHALLENGE_RESPONSE_INVALID", Challenge.Verify(Encoding.UTF8.GetBytes(body), Key, 1700000299));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"challengeId\":null,\"proof\":0}")]
    public void Malformed_response_fails_closed(string value) =>
        Assert.Equal("CHALLENGE_RESPONSE_INVALID", Challenge.Verify(Encoding.UTF8.GetBytes(value), Key, 1700000299));
}
