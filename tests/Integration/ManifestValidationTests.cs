using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NSec.Cryptography;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public class ManifestValidationTests
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "../../../../../");
    private static readonly string Fixture = Path.Combine(Root, "tests/Contract/fixtures/wave3-publisher");
    private static readonly Uri Origin = new("https://demo.example.net");
    private const string Module = "com.example.demo";
    private static byte[] Read(string file) => File.ReadAllBytes(Path.Combine(Fixture, file));
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static JsonNode Demo() => JsonNode.Parse(Read("manifest.json"))!;
    private static VerifiedPublisher Proof(byte[] bytes, string? prefix = "demo.") =>
        new(Module, "fixture-publisher-1", 1, Hash(bytes), prefix, [Origin]);
    private static ValidatedManifest Validate(JsonNode node, string? prefix = "demo.")
    {
        byte[] bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
        return ManifestValidator.Validate(bytes, Proof(bytes, prefix));
    }

    [Fact]
    public void Stage_receiver_release_verifies_with_the_proposed_origin_bound_public_key()
    {
        var directory=Path.Combine(Root,"infra/stage/demo-module");
        var entry=JsonNode.Parse(File.ReadAllBytes(Path.Combine(directory,"publisher-entry.json")))!;
        var snapshot=new JsonObject { ["publishers"]=new JsonArray(entry), ["namespaces"]=new JsonArray() };
        var trust=InstallationTrustSnapshotParser.Parse(1,Encoding.UTF8.GetBytes(snapshot.ToJsonString()));
        var source=new Uri("https://moduledemo.ducinvest.com/manifest.json");
        var body=File.ReadAllBytes(Path.Combine(directory,"public/manifest.json"));
        var sidecar=File.ReadAllBytes(Path.Combine(directory,"public/manifest.json.sig.json"));
        var verified=PublisherVerifier.Verify(new([..body],source),new([..sidecar],new Uri(source.AbsoluteUri+".sig.json")),trust,exactSidecar:true);
        var manifest=ManifestValidator.Validate(body,verified);
        Assert.Equal("https://moduledemo.ducinvest.com/health",InstallationActivationTarget.Health(manifest).AbsoluteUri);
        Assert.True(IntegrationApprovedAction.Matches(manifest,"demo.echo.v1","https://moduledemo.ducinvest.com/api/v1/actions/echo",
            ["demo.actions.invoke"],["demo.actions.invoke"]));
        Assert.Equal(2,manifest.SchemaReferences.Length);
    }

    [Fact]
    public void Action_evidence_requires_signed_exact_descriptor_and_both_scope_sets()
    {
        var manifest = Validate(Demo());
        const string id = "demo.echo.v1", endpoint = "https://demo.example.net/api/v1/actions/echo";
        string[] granted = ["demo.actions.invoke"];
        Assert.True(IntegrationApprovedAction.Matches(manifest,id,endpoint,granted,granted));
        Assert.False(IntegrationApprovedAction.Matches(manifest,"demo.other.v1",endpoint,granted,granted));
        Assert.False(IntegrationApprovedAction.Matches(manifest,id,endpoint + "?extra=1",granted,granted));
        Assert.False(IntegrationApprovedAction.Matches(manifest,id,endpoint,[],granted));
        Assert.False(IntegrationApprovedAction.Matches(manifest,id,endpoint,granted,[]));
    }

    [Fact]
    public void Activation_targets_use_signed_authority_and_exact_health_url()
    {
        var demo=Demo();
        demo["baseUrl"]="https://demo.example.net/sub/path";
        demo["healthUrl"]="https://health.example.net/a%2Fb?x=1&x=2";
        var candidate=Validate(demo);
        Assert.Equal("https://demo.example.net/.well-known/crm-installation-challenge",InstallationActivationTarget.Challenge(candidate).OriginalString);
        Assert.Equal("https://health.example.net/a%2Fb?x=1&x=2",InstallationActivationTarget.Health(candidate).OriginalString);
        demo.AsObject().Remove("healthUrl");
        var capabilities=demo["capabilities"]!.AsArray();
        capabilities.RemoveAt(capabilities.ToList().FindIndex(value => value!.GetValue<string>()=="health"));
        Assert.Throws<InvalidOperationException>(() => InstallationActivationTarget.Health(Validate(demo)));
    }

    [Fact]
    public void Activation_target_requires_operator_permission_and_cross_origin_consent()
    {
        var demo=Demo(); demo["healthUrl"]="https://health.example.net/a%2Fb?x=1&x=2";
        var candidate=Validate(demo);
        var allowed=new[] { "https://demo.example.net","https://health.example.net" };
        Assert.Equal("https://demo.example.net/.well-known/crm-installation-challenge",InstallationActivationTarget.SelectAuthorized(candidate,"challenge",Array.Empty<string>(),allowed).OriginalString);
        Assert.Equal("https://health.example.net/a%2Fb?x=1&x=2",InstallationActivationTarget.SelectAuthorized(candidate,"health",new[] { "https://health.example.net" },allowed).OriginalString);
        Assert.Throws<InvalidOperationException>(() => InstallationActivationTarget.SelectAuthorized(candidate,"health",Array.Empty<string>(),allowed));
        Assert.Throws<InvalidOperationException>(() => InstallationActivationTarget.SelectAuthorized(candidate,"health",new[] { "https://health.example.net" },new[] { "https://demo.example.net" }));
        Assert.Throws<InvalidOperationException>(() => InstallationActivationTarget.SelectAuthorized(candidate,"challenge",Array.Empty<string>(),new[] { "https://health.example.net" }));
        Assert.Throws<InvalidOperationException>(() => InstallationActivationTarget.SelectAuthorized(candidate,"unknown",Array.Empty<string>(),allowed));
    }

    [Fact]
    public void Schema_target_selection_requires_exact_signed_path_and_query()
    {
        var demo = Demo();
        const string target = "https://schemas.example.net/a%2Fb.json?x=1&x=2";
        demo["actions"]![0]!["inputSchema"]!["uri"] = target;
        var candidate = Validate(demo);
        Assert.Equal(target, InstallationSchemaTarget.Select(candidate,target).OriginalString);
        Assert.Throws<InvalidOperationException>(() => InstallationSchemaTarget.Select(candidate,"https://schemas.example.net/a%2Fb.json?x=2&x=1"));
        Assert.Throws<InvalidOperationException>(() => InstallationSchemaTarget.Select(candidate,"https://schemas.example.net/a%2fb.json?x=1&x=2"));
        Assert.Throws<InvalidOperationException>(() => InstallationSchemaTarget.Select(candidate,"https://schemas.example.net/a%2Fb.json?x=1&x=2#fragment"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Signed_schema_references_preserve_distinct_raw_paths(bool normalizedFirst)
    {
        var demo=Demo();
        var first=normalizedFirst ? "https://demo.example.net/b.json" : "https://demo.example.net/a/../b.json";
        var second=normalizedFirst ? "https://demo.example.net/a/../b.json" : "https://demo.example.net/b.json";
        var original=demo["events"]![0]!["schema"]!;
        original["uri"]=first;
        var duplicate=original.DeepClone(); duplicate["uri"]=second;
        demo["actions"]![0]!["inputSchema"]=duplicate;
        var references=Validate(demo).SchemaReferences.Select(r => r.Uri.OriginalString).ToArray();
        Assert.Contains(first,references); Assert.Contains(second,references);
    }
    [Fact]
    public async Task Schema_loader_rejects_normalized_target_when_signed_path_differs()
    {
        var demo=Demo();
        demo["events"]![0]!["schema"]!["uri"]="https://demo.example.net/a/../b.json";
        var candidate=Validate(demo);
        var loader=new SchemaSnapshotLoader((uri,_,_) => Task.FromResult(new FetchResult([.. "{}"u8.ToArray()],new Uri(uri.AbsoluteUri))));
        var error=await Assert.ThrowsAsync<ManifestFetchException>(() => loader.LoadAsync(candidate,new(Origin),default));
        Assert.Equal(FetchFailure.InvalidTarget,error.Reason);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Installation_projection_rejects_noncanonical_schema_even_when_uri_equality_deduplicates_it(bool canonicalFirst)
    {
        var demo = Demo();
        var original = demo["events"]![0]!["schema"]!;
        original["uri"] = canonicalFirst ? "https://127.0.0.1/shared.json" : "https://127.1/shared.json";
        var duplicate = original.DeepClone();
        duplicate["uri"] = canonicalFirst ? "https://127.1/shared.json" : "https://127.0.0.1/shared.json";
        demo["actions"]![0]!["inputSchema"] = duplicate;
        var candidate = Validate(demo);
        var error = Assert.Throws<ManifestFetchException>(() => InstallationManifestProjection.Create(candidate));
        Assert.Equal(FetchFailure.InvalidTarget, error.Reason);
    }

    [Fact]
    public void Installation_projection_rejects_noncanonical_raw_signed_authorities()
    {
        foreach (var uri in new[] {
            "https://127.1/schema.json?x=1", "https://münich.example/schema.json?x=1",
            "https://[::ffff:192.0.2.1]/schema.json?x=1", "https://example.test./schema.json?x=1" })
        {
            var validated = Validate(Demo());
            var candidate = validated with { SchemaReferences = [validated.SchemaReferences[0] with { Uri = new Uri(uri) }] };
            var error = Assert.Throws<ManifestFetchException>(() => InstallationManifestProjection.Create(candidate));
            Assert.Equal(FetchFailure.InvalidTarget, error.Reason);
        }
    }

    [Fact]
    public void Installation_projection_distinguishes_schema_consent_from_other_origins()
    {
        var demo = Demo();
        demo["actions"]![0]!["endpoint"] = "https://actions.example.net/run";
        demo["healthUrl"] = "https://health.example.net/health";
        var sameSchema = InstallationManifestProjection.Create(Validate(demo));
        Assert.Empty(sameSchema.CrossOriginSchemaOrigins);
        Assert.Equal(new[] { "https://actions.example.net", "https://demo.example.net", "https://health.example.net" }, sameSchema.RequestedOrigins);
        demo["actions"]![0]!["inputSchema"]!["uri"] = "https://schemas.example.net/input.json";
        var crossSchema = InstallationManifestProjection.Create(Validate(demo));
        Assert.Equal(new[] { "https://schemas.example.net" }, crossSchema.CrossOriginSchemaOrigins);
        Assert.Contains("https://schemas.example.net", crossSchema.RequestedOrigins);
        Assert.Equal("1.0.0", crossSchema.Version);
        Assert.Equal(new[] { "demo.actions.invoke", "demo.events.publish", "demo.panel.read" }, crossSchema.RequestedScopes);
        demo["actions"]![0]!["inputSchema"]!["uri"] = "https://schemas.example.net:8443/input.json?rev=2";
        demo["healthUrl"] = "https://schemas.example.net:8443/health";
        var shared = InstallationManifestProjection.Create(Validate(demo));
        Assert.Equal(new[] { "https://schemas.example.net:8443" }, shared.CrossOriginSchemaOrigins);
        Assert.Equal(1, shared.RequestedOrigins.Count(origin => origin == "https://schemas.example.net:8443"));
    }

    [Fact]
    public void Issuer_audiences_include_each_approved_action_origin_and_reject_unapproved_origins()
    {
        var demo=Demo();
        var extra=demo["actions"]![0]!.DeepClone(); extra["id"]="demo.echo2.v1"; extra["endpoint"]="https://actions.example.net/run";
        demo["actions"]!.AsArray().Add(extra);
        var manifest=Validate(demo);
        string[] allowed=["https://demo.example.net","https://actions.example.net"];
        string[] scopes=["demo.actions.invoke"];
        Assert.Empty(InstallationIssuerAudiences.Select(manifest,[],[],allowed));
        Assert.Throws<InvalidOperationException>(() => InstallationIssuerAudiences.Select(manifest,scopes,[],allowed));
        Assert.Throws<InvalidOperationException>(() => InstallationIssuerAudiences.Select(manifest,scopes,["https://actions.example.net"],["https://demo.example.net"]));
        Assert.Equal(new[] { "https://actions.example.net","https://demo.example.net" },InstallationIssuerAudiences.Select(manifest,scopes,["https://actions.example.net"],allowed));
    }

    [Fact]
    public async Task SignedDemoUsesExactPinnedSchemas()
    {
        var entry = new PublisherTrustEntry(Module, "fixture-publisher-1",
            [.. PublicKey.Import(SignatureAlgorithm.Ed25519, Read("public.pem"), KeyBlobFormat.PkixPublicKeyText)
                .Export(KeyBlobFormat.RawPublicKey)], [Origin], PublisherKeyStatus.Active);
        var trust = new PublisherTrustSnapshot(1, [entry], [new(Module, "demo.")]);
        var bytes = Read("manifest.json");
        var body = new FetchResult([.. bytes], new Uri(Origin, "manifest.json"));
        var sidecar = new FetchResult([.. Read("manifest.json.sig.json")], new Uri(Origin, "manifest.json.sig.json"));
        var proof = PublisherVerifier.Verify(body, sidecar, trust);
        var manifest = ManifestValidator.Validate(bytes, proof);
        Assert.Equal(bytes, manifest.Bytes.ToArray());
        Assert.Equal(trust.Revision, manifest.Publisher.TrustRevision);
        var loader = new SchemaSnapshotLoader((uri, _, _) => Task.FromResult(new FetchResult(
            [.. File.ReadAllBytes(Path.Combine(Root, "docs/contracts", Path.GetFileName(uri.AbsolutePath)))], uri)));
        var snapshots = await loader.LoadAsync(manifest, new(Origin), default);
        Assert.Equal(4, snapshots.Count);
        Assert.All(snapshots, s => Assert.Equal(s.Reference.Sha256, Hash(s.Bytes.ToArray())));
        var revoked = new PublisherTrustSnapshot(2, [entry]);
        var current = PublisherVerifier.Verify(body, sidecar, revoked);
        Assert.Throws<ManifestValidationException>(() => ManifestValidator.Validate(bytes, current));
    }

    [Theory]
    [InlineData("events")] [InlineData("panels")] [InlineData("actions")]
    public void RejectsRepeatedDescriptors(string kind)
    {
        var demo = Demo();
        demo[kind]!.AsArray().Add(demo[kind]![0]!.DeepClone());
        Assert.Throws<ManifestValidationException>(() => Validate(demo));
    }

    [Theory]
    [InlineData("demox.created.v1")] [InlineData("demo.v1")] [InlineData("demo..created.v1")]
    [InlineData("demo.created.v0")] [InlineData("Demo.created.v1")]
    public void RejectsInvalidEvent(string type)
    {
        var demo = Demo();
        demo["events"]![0]!["type"] = type;
        Assert.Throws<ManifestValidationException>(() => Validate(demo));
    }

    [Theory]
    [InlineData("demo.", "demo.")] [InlineData("demo.", "demo.activity.")]
    [InlineData("demo.activity.", "demo.")] [InlineData("crm.activity.", "ok.")]
    public void RejectsConflictingConfiguration(string first, string second)
    {
        Assert.Throws<ManifestValidationException>(() => new PublisherTrustSnapshot(2, [],
            [new(Module, first), new("another.module", second)]));
    }

    [Fact]
    public void NamespaceRequiredOnlyForEventPublishers()
    {
        var demo = Demo();
        Assert.Throws<ManifestValidationException>(() => Validate(demo, null));
        demo.AsObject().Remove("events");
        var capabilities = demo["capabilities"]!.AsArray();
        capabilities.Remove(capabilities.First(c => c!.GetValue<string>() == "event.trigger"));
        Assert.Empty(Validate(demo, null).Document.EnumerateObject().Where(p => p.Name == "events"));
    }

    [Theory]
    [InlineData("demo")] [InlineData("demo..")] [InlineData(" demo.")] [InlineData("crm.")]
    public void RejectsMalformedOrReservedPrefix(string prefix)
    {
        Assert.Throws<ManifestValidationException>(() => new PublisherTrustSnapshot(1, [], [new(Module, prefix)]));
    }

    [Fact]
    public void OneModuleCannotHaveTwoAssignments()
    {
        Assert.Throws<ManifestValidationException>(() => new PublisherTrustSnapshot(1, [],
            [new(Module, "alpha."), new(Module, "beta.")]));
    }

    [Theory]
    [InlineData("scope")] [InlineData("entity")] [InlineData("version")] [InlineData("base")]
    public void RejectsInvalidManifest(string change)
    {
        var demo = Demo();
        switch (change)
        {
            case "scope": demo["events"]![0]!["requiredScopes"]![0] = "missing"; break;
            case "entity": demo["actions"]![0]!.AsObject().Remove("entityType"); break;
            case "version": demo["version"] = "01.0.0"; break;
            case "base": demo["baseUrl"] = "https://other.test"; break;
        }
        Assert.Throws<ManifestValidationException>(() => Validate(demo));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task CatalogOriginRequiresExplicitApproval(bool approved)
    {
        var catalog = new Uri("https://catalog.example/");
        var demo = Demo();
        demo["capabilities"] = new JsonArray("event.trigger");
        foreach (var field in new[] { "navigationUrl", "healthUrl", "panels", "actions" }) demo.AsObject().Remove(field);
        demo["events"]![0]!["schema"]!["uri"] = new Uri(catalog, "demo-event.schema.json").AbsoluteUri;
        var calls = new List<Uri>();
        var loader = new SchemaSnapshotLoader((uri, policy, _) => {
            calls.Add(uri);
            policy.Validate(uri);
            return Task.FromResult(new FetchResult([.. File.ReadAllBytes(Path.Combine(Root, "docs/contracts",
                Path.GetFileName(uri.AbsolutePath)))], uri));
        });
        var policy = new FetchPolicy(catalog, approved ? [catalog] : []);
        var manifest = Validate(demo);
        if (approved) Assert.Single(await loader.LoadAsync(manifest, policy, default));
        else
        {
            var error = await Assert.ThrowsAsync<ManifestFetchException>(() => loader.LoadAsync(manifest, policy, default));
            Assert.Equal(FetchFailure.OriginDenied, error.Reason);
            Assert.Empty(calls);
        }
    }

    [Theory]
    [InlineData(32_768, true)]
    [InlineData(2_048, false)]
    public async Task BudgetsThePinnedSchemaIndexDuringConstruction(int bytesPerDocument, bool fits)
    {
        var demo = Demo();
        var properties = new JsonObject();
        for (var i = 0; i < 60; i++)
            properties[$"field{i}"] = new JsonObject { ["type"] = "string" };
        var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["properties"] = properties }.ToJsonString());
        var hash = Hash(bytes);
        JsonNode[] declared = [demo["events"]![0]!["schema"]!, demo["actions"]![0]!["inputSchema"]!,
            demo["actions"]![0]!["outputSchema"]!, demo["panels"]![0]!["outputSchema"]!];
        foreach (var schema in declared)
        {
            schema["sha256"] = hash;
            var filename = Path.GetFileName(new Uri(schema["uri"]!.GetValue<string>()).AbsolutePath);
            schema["uri"] = new Uri(Origin, new string('a', 300) + "/" + filename).AbsoluteUri;
        }
        // A later malformed document distinguishes early construction rejection from a post-index check.
        var lastBytes = fits ? bytes : """{"type":42}"""u8.ToArray();
        declared[^1]["sha256"] = Hash(lastBytes);
        var lastUri = new Uri(declared[^1]["uri"]!.GetValue<string>());
        var loader = new SchemaSnapshotLoader((uri, _, _) =>
            Task.FromResult(new FetchResult([.. (uri == lastUri ? lastBytes : bytes)], uri)), bytesPerDocument);
        var manifest = Validate(demo);
        if (fits) Assert.Equal(4, (await loader.LoadAsync(manifest, new(Origin), default)).Count);
        else
        {
            var error = await Assert.ThrowsAsync<ManifestValidationException>(() => loader.LoadAsync(manifest, new(Origin), default));
            Assert.Equal(ManifestFailure.SchemaComplexity, error.Reason);
        }
    }

    [Theory]
    [InlineData("peer")]
    [InlineData("embedded-peer")]
    [InlineData("unlisted")]
    [InlineData("cycle")]
    [InlineData("too-deep")]
    [InlineData("ambiguous-id")]
    public async Task ResolvesOnlyTheCompletePinnedSchemaGraph(string scenario)
    {
        var demo = Demo();
        var eventRef = demo["events"]![0]!["schema"]!;
        var inputRef = demo["actions"]![0]!["inputSchema"]!;
        string target = scenario switch
        {
            "embedded-peer" => "shared#name",
            "unlisted" => "unlisted.json",
            _ => "demo-echo-input.schema.json"
        };
        var eventSchema = Encoding.UTF8.GetBytes(new JsonObject { ["$ref"] = target }.ToJsonString());
        string input = scenario switch
        {
            "embedded-peer" => """{"$defs":{"shared":{"$id":"shared","$anchor":"name","type":"string"}}}""",
            "cycle" => """{"$ref":"demo-event.schema.json"}""",
            "too-deep" => string.Concat(Enumerable.Repeat("""{"not":""", 7)) + "true" + new string('}', 7),
            "ambiguous-id" => """{"$id":"demo-event.schema.json"}""",
            _ => """{"type":"string"}"""
        };
        var inputSchema = Encoding.UTF8.GetBytes(input);
        eventRef["sha256"] = Hash(eventSchema);
        inputRef["sha256"] = Hash(inputSchema);
        var manifest = Validate(demo);
        var calls = new List<Uri>();
        var loader = new SchemaSnapshotLoader((uri, _, _) =>
        {
            calls.Add(uri);
            string filename = Path.GetFileName(uri.AbsolutePath);
            byte[] bytes = filename switch
            {
                "demo-event.schema.json" => eventSchema,
                "demo-echo-input.schema.json" => inputSchema,
                _ => File.ReadAllBytes(Path.Combine(Root, "docs/contracts", filename))
            };
            return Task.FromResult(new FetchResult([.. bytes], uri));
        });

        if (scenario is "peer" or "embedded-peer")
            Assert.Equal(4, (await loader.LoadAsync(manifest, new(Origin), default)).Count);
        else
            Assert.Equal(ManifestFailure.InvalidSchema, (await Assert.ThrowsAsync<ManifestValidationException>(
                () => loader.LoadAsync(manifest, new(Origin), default))).Reason);
        Assert.Equal(manifest.SchemaReferences.Select(r => r.Uri).ToArray(), calls.ToArray());
    }

    [Theory]
    [InlineData("ambiguous-fragment")] [InlineData("escaped-pointer")]
    [InlineData("unrelated")] [InlineData("overrideCycle")]
    [InlineData("inert")] [InlineData("dynamicRemote")] [InlineData("dynamicCycle")]
    [InlineData("resources")] [InlineData("dynamic")] [InlineData("resourceCycle")]
    [InlineData("local")] [InlineData("refdepth")] [InlineData("badpattern")]
    [InlineData("external")] [InlineData("cycle")] [InlineData("depth")] [InlineData("invalid")]
    [InlineData("oversize")] [InlineData("limit")] [InlineData("hash")] [InlineData("missing")] [InlineData("cross")]
    public async Task ChecksSchemasBeforeReturningSnapshots(string change)
    {
        var demo = Demo();
        var schema = demo["events"]![0]!["schema"]!;
        var payload = change switch {
            "ambiguous-fragment" => """{"$defs":{"child":{"$anchor":"value","type":"string"}},"$ref":"##value"}""",
            "escaped-pointer" => """{"$defs":{"a/b~c":{"items":{"type":"string"}}},"$ref":"#/$defs/a~1b~0c/items"}""",
            "unrelated" => """
                {"$ref":"a","$defs":{
                    "a":{"$id":"a","$dynamicAnchor":"x","$dynamicRef":"#y","$defs":{"leaf":{"$dynamicAnchor":"y"}}},
                    "b":{"$id":"b","$dynamicAnchor":"y","$dynamicRef":"#x","$defs":{"leaf":{"$dynamicAnchor":"x"}}}
                }}
                """,
            "overrideCycle" => """
                {"$dynamicAnchor":"leaf","$ref":"nested","$defs":{
                    "nested":{"$id":"nested","$dynamicRef":"#leaf","$defs":{"value":{"$dynamicAnchor":"leaf"}}}
                }}
                """,
            "inert" => """{"properties":{"value":{"$id":"nested","$dynamicAnchor":"value","type":"integer"}}}""",
            "dynamicRemote" => """{"$dynamicRef":"https://forbidden.test/schema#name"}""",
            "dynamicCycle" => """{"$dynamicAnchor":"here","$dynamicRef":"#here"}""",
            "resources" => """{"$defs":{"child":{"$id":"child.json","type":"string","$dynamicAnchor":"name"}},"$ref":"child.json#name"}""",
            "dynamic" => """{"$defs":{"child":{"$dynamicAnchor":"name","type":"string"}},"$dynamicRef":"#name"}""",
            "resourceCycle" => """{"$defs":{"child":{"$id":"child.json","$ref":"#"}},"$ref":"child.json"}""",
            "local" => """{"$defs":{"name":{"type":"string"}},"properties":{"name":{"$ref":"#/$defs/name"}}}""",
            "badpattern" => """{"pattern":"("}""",
            "refdepth" => "{\"$ref\":\"#/$defs/s1\",\"$defs\":{" +
                string.Join(",", Enumerable.Range(1, 8).Select(i => $"\"s{i}\":{{\"$ref\":\"#/$defs/s{i+1}\"}}")) + ",\"s9\":{}}}",
            "external" => """{"$ref":"https://forbidden.test/schema"}""",
            "cycle" => """{"$defs":{"a":{"$ref":"#/$defs/a"}},"$ref":"#/$defs/a"}""",
            "depth" => string.Concat(Enumerable.Repeat("""{"items":""", 9)) + "{}" + new string('}', 9),
            "invalid" => """{"type":42}""",
            "oversize" => "{}".PadRight(65537),
            "limit" => "{}".PadRight(65536),
            _ => "{}"
        };
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        if (change != "hash") schema["sha256"] = Hash(bytes);
        if (change == "cross") schema["uri"] = "https://other.test/schema";
        var manifest = Validate(demo);
        var calls = new List<Uri>();
        var loader = new SchemaSnapshotLoader((uri, _, _) => {
            calls.Add(uri);
            if (change == "missing") throw new ManifestFetchException(FetchFailure.HttpStatus);
            byte[] result = uri.AbsolutePath.EndsWith("demo-event.schema.json") ? bytes :
                File.ReadAllBytes(Path.Combine(Root, "docs/contracts", Path.GetFileName(uri.AbsolutePath)));
            return Task.FromResult(new FetchResult([..result], uri));
        });
        async Task Run() => await loader.LoadAsync(manifest, new(Origin), default);
        if (change is "limit" or "local" or "resources" or "dynamic" or "inert" or "unrelated" or "escaped-pointer") await Run();
        else if (change is "cross" or "missing") await Assert.ThrowsAsync<ManifestFetchException>(Run);
        else await Assert.ThrowsAsync<ManifestValidationException>(Run);
        Assert.All(calls, uri => Assert.Equal(Origin.Host, uri.Host));
        if (change == "cross")
        {
            Assert.Equal("other.test", Assert.Single(manifest.RequestedOrigins).Host);
            Assert.Empty(calls);
        }
    }
}
