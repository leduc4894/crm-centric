using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class ManifestSchemaTests
{
    private static readonly Uri Source = new("https://demo.example.net/manifest");
    private static readonly string Contracts = Path.Combine(AppContext.BaseDirectory, "../../../../../docs/contracts");

    [Fact]
    public async Task EventNamespaceBelongsToConfiguredPublisher()
    {
        var doc = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(Contracts, "demo-module.manifest.json")))!;
        var missing = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(doc);
        Assert.Equal("MANIFEST_NAMESPACE_INVALID", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManifestSchemas.ReadAsync(missing, Source, null, Fetch, default))).Message);
        doc["events"]![0]!["type"] = "different.activity.v1";
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(doc);
        Task<byte[]> Fetch(Uri uri, CancellationToken token) => File.ReadAllBytesAsync(Path.Combine(Contracts, Path.GetFileName(uri.AbsolutePath)), token);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => ManifestSchemas.ReadAsync(bytes, Source, "demo", Fetch, default));
        Assert.Equal("MANIFEST_NAMESPACE_INVALID", failure.Message);
    }

    [Theory]
    [InlineData("#%2FprefixItems%2F0")]
    [InlineData("#/prefixItems/0")]
    public async Task ArrayAndEncodedSchemaPointersResolve(string pointer)
    {
        var doc = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(Contracts, "demo-module.manifest.json")))!;
        var schema = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["$ref"] = pointer, ["prefixItems"] = new[] { new { type = "string" } }
        });
        doc["events"]![0]!["schema"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(schema));
        Task<byte[]> Fetch(Uri uri, CancellationToken token) => uri.AbsolutePath.EndsWith("demo-event.schema.json")
            ? Task.FromResult(schema) : File.ReadAllBytesAsync(Path.Combine(Contracts, Path.GetFileName(uri.AbsolutePath)), token);
        Assert.Equal(4, (await ManifestSchemas.ReadAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(doc), Source, "demo", Fetch, default)).Count);
    }

    [Fact]
    public async Task PercentDecodedTargetMustBeAValidSchema()
    {
        var manifest = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(Contracts, "demo-module.manifest.json")))!;
        byte[] bytes = """{"x-targets":{"%61":{"type":"string"},"a":{"type":"invalid"}},"$ref":"#/x-targets/%61"}"""u8.ToArray();
        manifest["events"]![0]!["schema"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Task<byte[]> Fetch(Uri uri, CancellationToken token) => uri.AbsolutePath.EndsWith("demo-event.schema.json")
            ? Task.FromResult(bytes) : File.ReadAllBytesAsync(Path.Combine(Contracts, Path.GetFileName(uri.AbsolutePath)), token);
        Assert.Equal("SCHEMA_INVALID", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManifestSchemas.ReadAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest), Source, "demo", Fetch, default))).Message);
    }

    [Fact]
    public async Task ManifestHashAndScopesPinned()
    {
        var manifest = await File.ReadAllBytesAsync(Path.Combine(Contracts, "demo-module.manifest.json"));
        Task<byte[]> Fetch(Uri uri, CancellationToken cancellation) =>
            File.ReadAllBytesAsync(Path.Combine(Contracts, Path.GetFileName(uri.AbsolutePath)), cancellation);
        var snapshot = await ManifestSchemas.ReadAsync(manifest, Source, "demo", Fetch, default);
        Assert.Equal(4, snapshot.Count);
        foreach (var schema in snapshot)
            Assert.Equal(schema.Sha256, Convert.ToHexStringLower(SHA256.HashData(schema.Bytes)));

        var changed = JsonNode.Parse(manifest)!;
        changed["events"]![0]!["requiredScopes"]![0] = "outside.request";
        Assert.Equal("MANIFEST_SCOPE_INVALID", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManifestSchemas.ReadAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(changed), Source, "demo", Fetch, default))).Message);
        Assert.Equal("SCHEMA_HASH_INVALID", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManifestSchemas.ReadAsync(manifest , Source, "demo", (_, _) => Task.FromResult("{}"u8.ToArray()), default))).Message);
    }

    [Fact]
    public async Task PanelMustDescribeARenderableType()
    {
        var doc = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(Contracts, "demo-module.manifest.json")))!;
        byte[] unsupported = "{}"u8.ToArray();
        doc["panels"]![0]!["outputSchema"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(unsupported));
        Task<byte[]> Fetch(Uri uri, CancellationToken cancellation) => uri.AbsolutePath.EndsWith("demo-panel.schema.json")
            ? Task.FromResult(unsupported) : File.ReadAllBytesAsync(Path.Combine(Contracts, Path.GetFileName(uri.AbsolutePath)), cancellation);
        Assert.Equal("PANEL_SCHEMA_UNSUPPORTED", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManifestSchemas.ReadAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(doc), Source, "demo", Fetch, default))).Message);
    }

    [Theory]
    [InlineData("""{"$defs":{"item":{"$ref":"#%2F$defs%2Fitem"}},"$ref":"#/$defs/item"}""")]
    [InlineData("""{"type":"unknown"}""")]
    [InlineData("""{"$ref":"https://external.example/schema"}""")]
    [InlineData("""{"$defs":{"item":{"$ref":"#/$defs/item"}},"$ref":"#/$defs/item"}""")]
    public async Task SchemaReferencesAreBoundedAndLocal(string schemaText)
    {
        var manifest = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(Contracts,"demo-module.manifest.json")))!;
        var bytes = System.Text.Encoding.UTF8.GetBytes(schemaText);
        manifest["events"]![0]!["schema"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await Assert.ThrowsAsync<InvalidDataException>(() => ManifestSchemas.ReadAsync(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest) , Source, "demo", (_, _) => Task.FromResult(bytes), default));
    }
}
