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
    public async Task ManifestHashAndScopesPinned()
    {
        var manifest = await File.ReadAllBytesAsync(Path.Combine(Contracts, "demo-module.manifest.json"));
        Task<byte[]> Fetch(Uri uri, CancellationToken cancellation) =>
            File.ReadAllBytesAsync(Path.Combine(Contracts, Path.GetFileName(uri.AbsolutePath)), cancellation);
        var snapshot = await ManifestSchemas.ReadAsync(manifest, Source, Fetch, default);
        Assert.Equal(4, snapshot.Count);
        foreach (var schema in snapshot)
            Assert.Equal(schema.Sha256, Convert.ToHexStringLower(SHA256.HashData(schema.Bytes)));

        var changed = JsonNode.Parse(manifest)!;
        changed["events"]![0]!["requiredScopes"]![0] = "outside.request";
        Assert.Equal("MANIFEST_SCOPE_INVALID", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManifestSchemas.ReadAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(changed), Source, Fetch, default))).Message);
        Assert.Equal("SCHEMA_HASH_INVALID", (await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManifestSchemas.ReadAsync(manifest, Source, (_, _) => Task.FromResult("{}"u8.ToArray()), default))).Message);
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
            ManifestSchemas.ReadAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(doc), Source, Fetch, default))).Message);
    }

    [Theory]
    [InlineData("""{"type":"unknown"}""")]
    [InlineData("""{"$ref":"https://external.example/schema"}""")]
    [InlineData("""{"$defs":{"item":{"$ref":"#/$defs/item"}},"$ref":"#/$defs/item"}""")]
    public async Task SchemaReferencesAreBoundedAndLocal(string schemaText)
    {
        var manifest = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(Contracts,"demo-module.manifest.json")))!;
        var bytes = System.Text.Encoding.UTF8.GetBytes(schemaText);
        manifest["events"]![0]!["schema"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await Assert.ThrowsAsync<InvalidDataException>(() => ManifestSchemas.ReadAsync(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest), Source, (_, _) => Task.FromResult(bytes), default));
    }
}
