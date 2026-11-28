namespace Platform.Infrastructure.Integration;

// Validates operator input only; the DB currently also rejects every A-label
// because it cannot independently verify IDNA, and no role may publish yet.
internal static class InstallationEgressPolicyProfile
{
    internal static string[] Validate(IEnumerable<string> input)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var origin in input)
        {
            if (result.Count >= 1024 || !ManifestUrlIdentity.TryCanonicalize(origin, out var canonical) ||
                canonical != origin + "/" || !seen.Add(origin))
                throw new InvalidDataException("INSTALL_EGRESS_POLICY_INVALID");
            result.Add(origin);
        }
        return [.. result];
    }
}
