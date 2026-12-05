using System.Text;
using Platform.Infrastructure.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventPayloadValidationTests
{
    private const string Schema = "{\"type\":\"object\",\"required\":[\"person\",\"count\"],\"properties\":{\"person\":{\"type\":\"object\",\"required\":[\"e/mail\"],\"properties\":{\"e/mail\":{\"type\":\"string\"}}},\"count\":{\"type\":\"integer\",\"minimum\":1}},\"additionalProperties\":false}";
    private static byte[] Bytes(string s)=>Encoding.UTF8.GetBytes(s);
    private static string Event(string data,string source="urn:test",string type="registered")=>$"{{\"specversion\":\"1.0\",\"id\":\"evt-1\",\"source\":\"{source}\",\"type\":\"{type}\",\"time\":\"2026-12-01T12:00:00Z\",\"data\":{data}}}";
    [Fact]
    public void Valid_payload_matches_pinned_schema_and_decoded_pointer()
    {
        var body=Bytes(Event("{\"person\":{\"e/mail\":\"person@example.test\"},\"count\":1}"));
        Assert.True(DirectEventPayloadValidator.Validate(body,"evt-1","urn:test","registered","/person/e~1mail",Bytes(Schema)));
    }
    [Theory]
    [InlineData("{\"person\":{\"e/mail\":\"x\"},\"count\":0}","/person/e~1mail")]
    [InlineData("{\"person\":{\"e/mail\":\"\"},\"count\":1}","/person/e~1mail")]
    [InlineData("{\"person\":{\"e/mail\":\"x\"},\"count\":1,\"extra\":true}","/person/e~1mail")]
    [InlineData("{\"person\":{\"e/mail\":\"x\"},\"count\":1}","/person/missing")]
    [InlineData("{\"person\":{\"e/mail\":\"x\"},\"count\":1}","/count")]
    public void Schema_or_pointer_mismatch_is_rejected(string data,string pointer)
        => Assert.False(DirectEventPayloadValidator.Validate(Bytes(Event(data)),"evt-1","urn:test","registered",pointer,Bytes(Schema)));
    [Fact]
    public void Distinct_pinned_schemas_are_isolated_within_one_process()
    {
        var first=Bytes(Event("{\"person\":{\"e/mail\":\"x\"},\"count\":1}"));
        Assert.True(DirectEventPayloadValidator.Validate(first,"evt-1","urn:test","registered","/person/e~1mail",Bytes(Schema)));
        var second=Bytes(Event("{\"email\":\"x\"}"));
        Assert.True(DirectEventPayloadValidator.Validate(second,"evt-1","urn:test","registered","/email",Bytes("{\"type\":\"object\",\"required\":[\"email\"]}")));
    }
    [Fact]
    public async Task Same_pinned_schema_validates_concurrently_without_blocking()
    {
        var body=Bytes(Event("{\"person\":{\"e/mail\":\"x\"},\"count\":1}"));var schema=Bytes(Schema);
        using var start=new ManualResetEventSlim(false);
        var tasks=Enumerable.Range(0,100).Select(_=>Task.Run(()=>{start.Wait();return DirectEventPayloadValidator.Validate(body,"evt-1","urn:test","registered","/person/e~1mail",schema);})).ToArray();
        start.Set();var results=await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));Assert.All(results,Assert.True);
    }
    [Fact]
    public void Source_type_and_header_id_must_match()
    {
        var body=Bytes(Event("{\"person\":{\"e/mail\":\"x\"},\"count\":1}"));
        Assert.False(DirectEventPayloadValidator.Validate(body,"other","urn:test","registered","/person/e~1mail",Bytes(Schema)));
        Assert.False(DirectEventPayloadValidator.Validate(body,"evt-1","urn:other","registered","/person/e~1mail",Bytes(Schema)));
        Assert.False(DirectEventPayloadValidator.Validate(body,"evt-1","urn:test","other","/person/e~1mail",Bytes(Schema)));
    }
    [Fact]
    public void Remote_reference_invalid_unicode_and_oversize_email_fail_closed()
    {
        var normal=Bytes(Event("{\"person\":{\"e/mail\":\"x\"},\"count\":1}"));
        Assert.False(DirectEventPayloadValidator.Validate(normal,"evt-1","urn:test","registered","/person/e~1mail",Bytes("{\"$ref\":\"https://example.test/schema\"}")));
        var invalid=Bytes(Event("{\"person\":{\"e/mail\":\"\\ud800\"},\"count\":1}"));
        Assert.False(DirectEventPayloadValidator.Validate(invalid,"evt-1","urn:test","registered","/person/e~1mail",Bytes(Schema)));
        var longEmail=Bytes(Event("{\"person\":{\"e/mail\":\""+new string('a',321)+"\"},\"count\":1}"));
        Assert.False(DirectEventPayloadValidator.Validate(longEmail,"evt-1","urn:test","registered","/person/e~1mail",Bytes(Schema)));
    }
}
