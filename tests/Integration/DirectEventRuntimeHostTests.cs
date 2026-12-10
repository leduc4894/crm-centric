using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Api.Integrations;
using Xunit;

namespace Integration;

public sealed class DirectEventRuntimeHostTests
{
    [Theory]
    [InlineData(null,false)]
    [InlineData("true",false)]
    [InlineData("true",true)]
    public async Task Missing_dependencies_or_automatic_forwarding_never_publish_runtime(string? enabled,bool forwarding)
    {
        var configuration=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["DirectEvents:Enabled"]=enabled,["FORWARDEDHEADERS_ENABLED"]=forwarding?"true":"false",
            ["DirectEvents:RateLimit:Requests"]="10",["DirectEvents:RateLimit:WindowSeconds"]="60",
            ["DirectEvents:MaxConcurrentRequests"]="2",["DirectEvents:BodyTimeoutMilliseconds"]="1000"
        }).Build();
        await using var host=new DirectEventIngressHost(configuration,NullLoggerFactory.Instance);
        await host.StartAsync(default);Assert.Null(host.Runtime);await host.StopAsync(default);
    }
}
