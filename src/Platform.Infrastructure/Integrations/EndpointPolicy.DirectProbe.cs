using System.Security.Cryptography;
using System.Text;

namespace Platform.Infrastructure.Integrations;

public sealed partial class EndpointPolicy
{
    // Call only with an operator-approved fixed probe and a previously authorized binding.
    public async Task ProbeReadOnlyAsync(Uri target, IReadOnlyCollection<Uri> origins, byte[] credential, CancellationToken ct)
    {
        RequireOrigin(target,origins);
        if (credential.Length is < 1 or > 4096 || credential.Any(value=>value is < 0x20 or > 0x7e))
            throw new HttpRequestException("DIRECT_PROBE_CREDENTIAL_INVALID");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var handler=CreateHandler();
        handler.MaxResponseHeadersLength=16;
        using var client=new HttpClient(handler);
        using var request=new HttpRequestMessage(HttpMethod.Get,target);
        request.Headers.TryAddWithoutValidation("X-API-Key",Encoding.ASCII.GetString(credential));
        try
        {
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
            if ((int)response.StatusCode is >=300 and <400) throw new HttpRequestException("DIRECT_PROBE_REDIRECT_DENIED");
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("DIRECT_PROBE_FAILED");
            if (response.Content.Headers.ContentLength>16384) throw new HttpRequestException("DIRECT_PROBE_RESPONSE_TOO_LARGE");
            await using var body=await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer=new byte[4096];
            try
            {
                var total=0;
                int read;
                while ((read=await body.ReadAsync(buffer,deadline.Token))!=0)
                {
                    total+=read;
                    if (total>16384) throw new HttpRequestException("DIRECT_PROBE_RESPONSE_TOO_LARGE");
                }
            }
            finally { CryptographicOperations.ZeroMemory(buffer); }
        }
        catch (HttpRequestException ex) when (ex.Message is not ("DIRECT_PROBE_REDIRECT_DENIED" or "DIRECT_PROBE_FAILED" or "DIRECT_PROBE_RESPONSE_TOO_LARGE") || ex.InnerException is not null)
        {
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw new OperationCanceledException(deadline.Token);
            throw new HttpRequestException("DIRECT_PROBE_RESPONSE_INTERRUPTED");
        }
        catch (IOException)
        {
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw new OperationCanceledException(deadline.Token);
            throw new HttpRequestException("DIRECT_PROBE_RESPONSE_INTERRUPTED");
        }
    }
}
