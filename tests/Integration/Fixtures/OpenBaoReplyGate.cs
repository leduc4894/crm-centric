using System.Net;
using System.Net.Sockets;

namespace Integration.Fixtures;

// Test-only opaque TLS relay. The first provider response is delayed without
// inspecting or recording any bytes, so an OpenBao operation stays in flight.
internal sealed class OpenBaoReplyGate : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task server;
    private readonly TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int first;
    public int Port { get; }
    public Task Held => held.Task;

    public OpenBaoReplyGate(int upstreamPort)
    {
        listener.Start(); Port=((IPEndPoint)listener.LocalEndpoint).Port;
        server=ServeAsync(upstreamPort);
    }

    public void Release() => release.TrySetResult();

    private async Task ServeAsync(int port)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var client=await listener.AcceptTcpClientAsync(stop.Token);
                using var upstream=new TcpClient();
                await upstream.ConnectAsync(IPAddress.Loopback,port,stop.Token);
                using var session=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var forward=client.GetStream().CopyToAsync(upstream.GetStream(),session.Token);
                var reply=ReplyAsync(upstream.GetStream(),client.GetStream(),session.Token);
                await Task.WhenAny(forward,reply);
                await session.CancelAsync();
                try { await Task.WhenAll(forward,reply); }
                catch (OperationCanceledException) when (session.IsCancellationRequested) { }
                catch (IOException) when (session.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task ReplyAsync(NetworkStream source,NetworkStream destination,CancellationToken ct)
    {
        var buffer=new byte[8192];
        while (true)
        {
            var count=await source.ReadAsync(buffer,ct);
            if (count==0) return;
            if (Interlocked.Exchange(ref first,1)==0)
            { held.TrySetResult(); await release.Task.WaitAsync(ct); }
            await destination.WriteAsync(buffer.AsMemory(0,count),ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Release(); await stop.CancelAsync();
        try { await server; }
        finally { listener.Stop(); stop.Dispose(); }
    }
}
