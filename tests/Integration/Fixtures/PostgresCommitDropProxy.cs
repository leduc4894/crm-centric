using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Integration.Fixtures;

// Disposable loopback-only test proxy. It drops the second COMMIT completion
// after PostgreSQL has sent CommandComplete but before the client sees it.
// It never records or logs the forwarded wire data (including authentication).
internal sealed class PostgresCommitDropProxy(string host,int port):IAsyncDisposable
{
    private readonly TcpListener listener=new(IPAddress.Loopback,0);
    private readonly CancellationTokenSource stop=new();
    private readonly ConcurrentBag<TcpClient> clients=[];
    private readonly TaskCompletionSource<bool> dropped=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? acceptLoop;private int commits;
    internal int Port=>((IPEndPoint)listener.LocalEndpoint).Port;
    internal Task<bool> Dropped=>dropped.Task;
    internal Task StartAsync(){listener.Start();acceptLoop=AcceptAsync(stop.Token);return Task.CompletedTask;}
    private async Task AcceptAsync(CancellationToken ct)
    {
        try
        {
            while(!ct.IsCancellationRequested)
            {
                var downstream=await listener.AcceptTcpClientAsync(ct);clients.Add(downstream);
                _=ForwardAsync(downstream,ct);
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(ObjectDisposedException) when(ct.IsCancellationRequested){}
        catch(Exception ex){dropped.TrySetException(ex);}
    }
    private async Task ForwardAsync(TcpClient downstream,CancellationToken ct)
    {
        using(downstream)
        using(var upstream=new TcpClient())
        {
            clients.Add(upstream);
            try
            {
                await upstream.ConnectAsync(host,port,ct);
                using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct);
                var toServer=downstream.GetStream().CopyToAsync(upstream.GetStream(),linked.Token);
                var toClient=ForwardFramesAsync(upstream,downstream,linked.Token);
                await Task.WhenAny(toServer,toClient);linked.Cancel();
                try{await Task.WhenAll(toServer,toClient);}catch(OperationCanceledException) when(linked.IsCancellationRequested){}
            }
            catch(Exception ex) when(ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                if(!ct.IsCancellationRequested && !dropped.Task.IsCompleted)dropped.TrySetException(ex);
            }
        }
    }
    private async Task ForwardFramesAsync(TcpClient upstream,TcpClient downstream,CancellationToken ct)
    {
        var input=upstream.GetStream();var output=downstream.GetStream();var header=new byte[5];
        while(!ct.IsCancellationRequested)
        {
            await input.ReadExactlyAsync(header,ct);var length=BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
            if(length is <4 or >1048576)throw new IOException("POSTGRES_TEST_FRAME_INVALID");
            var body=new byte[length-4];await input.ReadExactlyAsync(body,ct);
            if(header[0]==(byte)'C' && body.AsSpan().SequenceEqual("COMMIT\0"u8) && Interlocked.Increment(ref commits)==2)
            {
                dropped.TrySetResult(true);
                downstream.Client.LingerState=new LingerOption(true,0);downstream.Close();upstream.Close();return;
            }
            await output.WriteAsync(header,ct);await output.WriteAsync(body,ct);await output.FlushAsync(ct);
        }
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel();listener.Stop();foreach(var client in clients)client.Dispose();
        if(acceptLoop is not null)await acceptLoop;stop.Dispose();
    }
}
