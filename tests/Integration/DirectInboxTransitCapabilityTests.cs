using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Integration.Fixtures;
using Platform.Infrastructure.Secrets;
using Xunit;

namespace Integration;

public sealed class DirectInboxTransitCapabilityTests
{
    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task Transit_response_scratch_is_cleared_on_success_error_and_cancel(int outcome)
    {
        var payload=Encoding.UTF8.GetBytes("synthetic-sensitive-response");
        using var stream=new ProbeStream(payload,outcome);
        if(outcome==0) Assert.Equal(payload,await DirectInboxTransit.ReadBoundedAsync(stream,512,default));
        if(outcome==1) await Assert.ThrowsAsync<IOException>(()=>DirectInboxTransit.ReadBoundedAsync(stream,512,default));
        if(outcome==2) await Assert.ThrowsAsync<OperationCanceledException>(()=>DirectInboxTransit.ReadBoundedAsync(stream,512,default));
        Assert.NotNull(stream.Captured);Assert.All(stream.Captured!,b=>Assert.Equal(0,b));
    }
    private sealed class ProbeStream(byte[] payload,int outcome):Stream
    {
        private int count;internal byte[]? Captured;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)
        {
            if(count++==0){Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer,out var segment));Captured=segment.Array;payload.CopyTo(buffer);return ValueTask.FromResult(payload.Length);}
            if(outcome==1)throw new IOException();if(outcome==2)throw new OperationCanceledException();return ValueTask.FromResult(0);
        }
        public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override void Flush()=>throw new NotSupportedException();public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();public override void SetLength(long value)=>throw new NotSupportedException();public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    }

    [Fact]
    public async Task Oversized_chunked_http_response_is_bounded()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var serve = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync();
                await using var stream = socket.GetStream();
                var request = new byte[1024];
                await stream.ReadAsync(request);
                var headers = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n201\r\n");
                await stream.WriteAsync(headers);
                await stream.WriteAsync(new byte[513]);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("\r\n0\r\n\r\n"));
            });
            using var client = new HttpClient();
            using var response = await client.GetAsync($"http://127.0.0.1:{port}/", HttpCompletionOption.ResponseHeadersRead);
            await using var content = await response.Content.ReadAsStreamAsync();
            Assert.Null(await DirectInboxTransit.ReadBoundedAsync(content, 512, default));
            await serve;
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Provider_deadline_bounds_stalled_body_and_propagates_caller_cancel()
    {
        static async Task<DirectInboxTransitResult> Stalled(CancellationToken ct)
        {
            await using var stream = new StalledStream();
            await DirectInboxTransit.ReadBoundedAsync(stream, 512, ct);
            throw new InvalidOperationException();
        }
        var timeout = await DirectInboxTransit.WithDeadlineAsync(Stalled, TimeSpan.FromMilliseconds(50), default);
        Assert.False(timeout.Success); Assert.Equal("PAYLOAD_PROTECTION_UNAVAILABLE", timeout.Reason);
        Assert.NotEqual(Guid.Empty, timeout.CorrelationId);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DirectInboxTransit.WithDeadlineAsync(Stalled, TimeSpan.FromSeconds(2), cancelled.Token));
    }

    [Fact]
    public async Task Oversized_chunked_transit_response_is_bounded()
    {
        await using var stream = new MemoryStream(new byte[513]);
        var result = await DirectInboxTransit.ReadBoundedAsync(stream, 512, default);
        Assert.Null(result);
        Assert.True(stream.Position <= 513);
    }

    [Fact]
    public void Result_string_never_discloses_ciphertext()
    {
        var result = new DirectInboxTransitResult(true, "OK", Guid.NewGuid(), Ciphertext: "synthetic-ciphertext");
        Assert.DoesNotContain("synthetic-ciphertext", result.ToString());
    }

    [Fact]
    public async Task Transit_rewrap_rejects_bound_ciphertext_and_decrypt_reencrypt_preserves_binding()
    {
        await using var server = new OpenBaoFixture();
        await server.StartAsync();
        await server.InitializeAsync();
        await server.UnsealAsync();
        using var admin = server.CreateOperatorClient();
        using (var mount = await admin.PostAsJsonAsync("v1/sys/mounts/inbox-transit", new { type = "transit" })) mount.EnsureSuccessStatusCode();
        using (var key = await admin.PostAsJsonAsync("v1/inbox-transit/keys/inbox", new { type = "aes256-gcm96" })) key.EnsureSuccessStatusCode();
        var plaintext = Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic event"));
        var aad = Convert.ToBase64String(Encoding.UTF8.GetBytes("tenant/connection/inbox"));
        var wrong = Convert.ToBase64String(Encoding.UTF8.GetBytes("other/connection/inbox"));
        using var encryption = await admin.PostAsJsonAsync("v1/inbox-transit/encrypt/inbox", new { plaintext, associated_data = aad });
        encryption.EnsureSuccessStatusCode();
        var envelope = await encryption.Content.ReadFromJsonAsync<JsonElement>();
        var cipher = envelope.GetProperty("data").GetProperty("ciphertext").GetString();
        using (var reject = await admin.PostAsJsonAsync("v1/inbox-transit/decrypt/inbox", new { ciphertext = cipher, associated_data = wrong }))
            Assert.False(reject.IsSuccessStatusCode);
        using (var rotate = await admin.PostAsJsonAsync("v1/inbox-transit/keys/inbox/rotate", new { })) rotate.EnsureSuccessStatusCode();
        using (var rewrap = await admin.PostAsJsonAsync("v1/inbox-transit/rewrap/inbox", new { ciphertext = cipher, associated_data = aad }))
            Assert.False(rewrap.IsSuccessStatusCode);
        using (var noAad = await admin.PostAsJsonAsync("v1/inbox-transit/rewrap/inbox", new { ciphertext = cipher }))
            Assert.False(noAad.IsSuccessStatusCode);
        using var decrypt = await admin.PostAsJsonAsync("v1/inbox-transit/decrypt/inbox", new { ciphertext = cipher, associated_data = aad });
        Assert.True(decrypt.IsSuccessStatusCode);
        var restored = (await decrypt.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("plaintext").GetString();
        Assert.Equal(plaintext, restored);
        using var encryptAgain = await admin.PostAsJsonAsync("v1/inbox-transit/encrypt/inbox", new { plaintext = restored, associated_data = aad });
        encryptAgain.EnsureSuccessStatusCode();
        var reencrypted = (await encryptAgain.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("ciphertext").GetString();
        using var mismatch = await admin.PostAsJsonAsync("v1/inbox-transit/decrypt/inbox", new { ciphertext = reencrypted, associated_data = wrong });
        Assert.False(mismatch.IsSuccessStatusCode);
        using var verify = await admin.PostAsJsonAsync("v1/inbox-transit/decrypt/inbox", new { ciphertext = reencrypted, associated_data = aad });
        Assert.True(verify.IsSuccessStatusCode);
    }
}
