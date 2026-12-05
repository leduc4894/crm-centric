namespace Platform.Api.Identity;

public static class DefaultOrganizationOptions
{
    public static Guid Parse(IConfiguration configuration)
    {
        var configured = configuration["DefaultOrganization:TenantId"];
        if (!Guid.TryParseExact(configured, "D", out var id) || id == Guid.Empty ||
            !string.Equals(configured, id.ToString("D"), StringComparison.Ordinal))
            throw new ArgumentException("DEFAULT_ORGANIZATION_CONFIGURATION_INVALID");

        return id;
    }
}
