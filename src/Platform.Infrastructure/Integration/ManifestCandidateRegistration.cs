namespace Platform.Infrastructure.Integration;

internal enum CandidateStage { ManifestFetch, SidecarFetch, Publisher, ManifestValidation, Schemas, Registry }

internal sealed class CandidateRegistrationException(CandidateStage stage, Enum reason, Guid correlationId) : Exception(reason.ToString())
{
    public CandidateStage Stage { get; } = stage;
    public Enum Reason { get; } = reason;
    public Guid CorrelationId { get; } = correlationId;
}

internal sealed class ManifestCandidateRegistration(SafeFetchClient client, ManifestRegistry registry)
{
    public async Task<RegistryResult> RegisterAsync(Uri manifestUrl, FetchPolicy policy, PublisherTrustSnapshot trust,
        Guid correlationId, CancellationToken ct)
    {
        var candidate = await VerifyManifestCoreAsync(manifestUrl, policy, trust, correlationId, ct, exact: false);
        var stage = CandidateStage.Schemas;
        try
        {
            var schemas = await new SchemaSnapshotLoader(client).LoadAsync(candidate, policy, ct);
            stage = CandidateStage.Registry;
            return await registry.RegisterAsync(candidate, schemas, correlationId, ct);
        }
        catch (ManifestFetchException ex) { throw new CandidateRegistrationException(stage, ex.Reason, correlationId); }
        catch (ManifestValidationException ex) { throw new CandidateRegistrationException(stage, ex.Reason, correlationId); }
        catch (RegistryException ex) { throw new CandidateRegistrationException(stage, ex.Reason, correlationId); }
    }

    public async Task<ValidatedManifest> VerifyManifestAsync(Uri manifestUrl, FetchPolicy policy, PublisherTrustSnapshot trust,
        Guid correlationId, CancellationToken ct) =>
        await VerifyManifestCoreAsync(manifestUrl, policy, trust, correlationId, ct, exact: true);

    private async Task<ValidatedManifest> VerifyManifestCoreAsync(Uri manifestUrl, FetchPolicy policy, PublisherTrustSnapshot trust,
        Guid correlationId, CancellationToken ct, bool exact)
    {
        var stage = CandidateStage.ManifestFetch;
        try
        {
            var fetchUri = manifestUrl;
            if (exact)
            {
                if (!ManifestUrlIdentity.TryCanonicalize(manifestUrl.OriginalString, out var canonical))
                    throw new ManifestFetchException(FetchFailure.InvalidTarget);
                fetchUri = new Uri(canonical, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
            }
            var manifest = await client.FetchAsync(fetchUri, policy, SafeFetchClient.ManifestLimit, ct);
            stage = CandidateStage.SidecarFetch;
            var sidecarUri = exact ? SafeFetchClient.ExactSidecarUri(fetchUri) : SafeFetchClient.SidecarUri(fetchUri);
            var sidecar = await client.FetchAsync(sidecarUri, policy, SafeFetchClient.SidecarLimit, ct);
            stage = CandidateStage.Publisher;
            var publisher = PublisherVerifier.Verify(manifest, sidecar, trust, exactSidecar: exact);
            stage = CandidateStage.ManifestValidation;
            return ManifestValidator.Validate(manifest.Bytes.AsMemory(), publisher);
        }
        catch (ManifestFetchException ex) { throw new CandidateRegistrationException(stage, ex.Reason, correlationId); }
        catch (PublisherVerificationException ex) { throw new CandidateRegistrationException(stage, ex.Reason, correlationId); }
        catch (ManifestValidationException ex) { throw new CandidateRegistrationException(stage, ex.Reason, correlationId); }
    }
}
