namespace Platform.Api.Identity;

// Operator-controlled issuer-purpose evidence must be provided by a future
// verified provider; the default production configuration supplies none.
public interface IInstallationIssuerEvidence
{
    bool IsVerified(string issuer);
}

public sealed class RequireInstallationAccessToken;
