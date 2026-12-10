using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Platform.Infrastructure.Integrations;

// Only the dispatcher may supply values read from a permitted immutable outbox snapshot.
internal sealed record DirectActionHttpResponse(int StatusCode, byte[] Body, TimeSpan? RetryAfter = null);

public sealed partial class EndpointPolicy
{
    private static bool ValidDirectActionPath(string? value) => value is { Length: > 0 and <= 2048 } &&
        Regex.IsMatch(value, @"^/[A-Za-z0-9._~/-]*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) &&
        !value.Contains("//", StringComparison.Ordinal) && value.Split('/').All(segment => segment is not ("." or ".."));

    internal async Task<DirectActionHttpResponse> SendDirectActionAsync(Uri origin, string method, string path,
        byte[] body, byte[] credential, Guid actionId, bool receiverIdempotent, CancellationToken ct, DateTimeOffset? latestSocketStart = null)
    {
        const int limit = 256 * 1024;
        if (origin is null || !origin.IsAbsoluteUri || origin.Scheme != Uri.UriSchemeHttps ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            origin.OriginalString.Contains('\\') || method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE") ||
            !ValidDirectActionPath(path) ||
            body is null || body.Length > limit || credential is null || credential.Length is < 1 or > 4096 ||
            credential.Any(value => value is < 0x20 or > 0x7e) || actionId == Guid.Empty)
            throw new HttpRequestException("DIRECT_ACTION_ARGUMENT_INVALID");
        // Inspect the original path before Uri normalizes dot segments. A catalog path is appended
        // to the fixed base path; percent encoding and ambiguous separators are rejected.
        var raw = origin.OriginalString;
        var firstSlash = raw.IndexOf('/', raw.IndexOf("://", StringComparison.Ordinal) + 3);
        var basePath = firstSlash < 0 ? "/" : raw[firstSlash..];
        if (!ValidDirectActionPath(basePath)) throw new HttpRequestException("DIRECT_ACTION_ARGUMENT_INVALID");
        var target = new Uri(origin.GetLeftPart(UriPartial.Authority) + basePath.TrimEnd('/') + path);
        RequireOrigin(target, [origin]);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var requestLimit=TimeSpan.FromSeconds(10);
        if(latestSocketStart.HasValue)
        {
            if(DateTimeOffset.UtcNow>=latestSocketStart.Value) throw new HttpRequestException("DIRECT_ACTION_RETRY_WINDOW_EXPIRED");
            var remaining=latestSocketStart.Value.AddSeconds(10)-DateTimeOffset.UtcNow;
            if(remaining<requestLimit)requestLimit=remaining;
        }
        deadline.CancelAfter(requestLimit);
        using var handler = CreateHandler();
        if(latestSocketStart.HasValue)
        {
            var original=handler.ConnectCallback!;
            handler.ConnectCallback=async (context,token) =>
            {
                if(DateTimeOffset.UtcNow>=latestSocketStart.Value) throw new HttpRequestException("DIRECT_ACTION_RETRY_WINDOW_EXPIRED");
                var stream=await original(context,token);
                if(DateTimeOffset.UtcNow>=latestSocketStart.Value) {await stream.DisposeAsync();throw new HttpRequestException("DIRECT_ACTION_RETRY_WINDOW_EXPIRED");}
                return new RetryDeadlineStream(stream,latestSocketStart.Value.AddSeconds(10));
            };
        }
        handler.MaxResponseHeadersLength = 16;
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(new HttpMethod(method), target);
        request.Headers.TryAddWithoutValidation("X-API-Key", Encoding.ASCII.GetString(credential));
        if (receiverIdempotent) request.Headers.TryAddWithoutValidation("Idempotency-Key", actionId.ToString("D"));
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode is >= 300 and < 400) throw new HttpRequestException("DIRECT_ACTION_REDIRECT_DENIED");
            if (response.Content.Headers.ContentLength > limit) throw new HttpRequestException("DIRECT_ACTION_RESPONSE_TOO_LARGE");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var bytes = new MemoryStream();
            var chunk = new byte[8192];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(chunk, deadline.Token)) > 0)
                {
                    if (bytes.Length + read > limit) throw new HttpRequestException("DIRECT_ACTION_RESPONSE_TOO_LARGE");
                    bytes.Write(chunk, 0, read);
                }
                var retryAfter=response.Headers.RetryAfter?.Delta;
                if (!retryAfter.HasValue && response.Headers.RetryAfter?.Date is { } date) retryAfter=date-DateTimeOffset.UtcNow;
                if (retryAfter.HasValue) retryAfter=TimeSpan.FromSeconds(Math.Clamp(retryAfter.Value.TotalSeconds,0,300));
                return new((int)response.StatusCode, bytes.ToArray(), retryAfter);
            }
            finally { CryptographicOperations.ZeroMemory(chunk); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new HttpRequestException("DIRECT_ACTION_TIMEOUT"); }
        catch (HttpRequestException ex) when (ex.Message is "DIRECT_ACTION_REDIRECT_DENIED" or "DIRECT_ACTION_RESPONSE_TOO_LARGE") { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        { throw new HttpRequestException("DIRECT_ACTION_TRANSPORT_FAILED"); }
    }
    private sealed class RetryDeadlineStream(Stream inner, DateTimeOffset deadline) : Stream
    {
        private void Check() {if(DateTimeOffset.UtcNow>=deadline) throw new IOException("DIRECT_ACTION_RETRY_WINDOW_EXPIRED");}
        public override bool CanRead=>inner.CanRead;public override bool CanSeek=>inner.CanSeek;public override bool CanWrite=>inner.CanWrite;
        public override long Length=>inner.Length;public override long Position {get=>inner.Position;set=>inner.Position=value;}
        public override void Flush()=>inner.Flush();public override Task FlushAsync(CancellationToken ct)=>inner.FlushAsync(ct);
        public override int Read(byte[] buffer,int offset,int count)=>inner.Read(buffer,offset,count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)=>inner.ReadAsync(buffer,ct);
        public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken ct)=>inner.ReadAsync(buffer,offset,count,ct);
        public override long Seek(long offset,SeekOrigin origin)=>inner.Seek(offset,origin);public override void SetLength(long value)=>inner.SetLength(value);
        public override void Write(byte[] buffer,int offset,int count) {Check();inner.Write(buffer,offset,count);}
        public override void Write(ReadOnlySpan<byte> buffer) {Check();inner.Write(buffer);}
        public override Task WriteAsync(byte[] buffer,int offset,int count,CancellationToken ct) {Check();return inner.WriteAsync(buffer,offset,count,ct);}
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken ct=default) {Check();return inner.WriteAsync(buffer,ct);}
        protected override void Dispose(bool disposing) {if(disposing)inner.Dispose();base.Dispose(disposing);}
        public override ValueTask DisposeAsync()=>inner.DisposeAsync();
    }
}
