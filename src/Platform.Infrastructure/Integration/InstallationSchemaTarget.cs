namespace Platform.Infrastructure.Integration;

// Selection only: caller must verify the candidate under current trust and
// obtain a one-use policy permit before connecting to this destination.
internal static class InstallationSchemaTarget
{
    internal static Uri Select(ValidatedManifest manifest, string destination)
    {
        _ = InstallationManifestProjection.Create(manifest);
        if (string.IsNullOrEmpty(destination) || destination.Contains('#', StringComparison.Ordinal))
            throw new InvalidOperationException("INSTALL_PERMIT_TARGET_INVALID");
        foreach (var kind in new[] { "events", "actions", "panels" })
            if (manifest.Document.TryGetProperty(kind, out var descriptors))
                foreach (var descriptor in descriptors.EnumerateArray())
                    foreach (var field in new[] { "schema", "inputSchema", "outputSchema" })
                        if (descriptor.TryGetProperty(field, out var schema) &&
                            string.Equals(schema.GetProperty("uri").GetString(), destination, StringComparison.Ordinal))
                        {
                            if (!Uri.TryCreate(destination, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }, out var uri))
                                throw new InvalidOperationException("INSTALL_PERMIT_TARGET_INVALID");
                            return uri;
                        }
        throw new InvalidOperationException("INSTALL_PERMIT_TARGET_INVALID");
    }
}
