using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Integration.Fixtures;

// Test-only PostgreSQL wire proxy. TLS is disabled only on its isolated fixture connection.
// It forwards the chosen COMMIT, waits for PostgreSQL's CommandComplete, then drops it.
internal sealed class PgCommitAckDropProxy(string targetHost,int targetPort,int dropCommitNumber) : IAsyncDisposable
{
    private readonly TcpListener listener=new(IPAddress.Loopback,0);
    private readonly CancellationTokenSource stop=new();
    private readonly List<Task> sessions=[];
    private Task? accept;
    private int commits,dropped;
    internal int CommitsSeen => Volatile.Read(ref commits);
    internal bool HasDropped => Volatile.Read(ref dropped)==1;
    internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    internal TaskCompletionSource<bool> DroppedCommit {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task StartAsync()
    {
        listener.Start();accept=AcceptAsync();return Task.CompletedTask;
    }
    private async Task AcceptAsync()
    {
        try
        {
            while(!stop.IsCancellationRequested)
            {
                var client=await listener.AcceptTcpClientAsync(stop.Token);
                var task=SessionAsync(client);lock(sessions)sessions.Add(task);
            }
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested) { }
        catch(SocketException) when(stop.IsCancellationRequested) { }
    }
    private sealed class State {internal int DropPending;}
    private async Task SessionAsync(TcpClient client)
    {
        using(client)
        using(var target=new TcpClient())
        {
            try
            {
                await target.ConnectAsync(targetHost,targetPort,stop.Token);
                var incoming=client.GetStream();var outgoing=target.GetStream();
                // The initial startup packet is the only untyped frontend message.
                var sizeBytes=new byte[4];await incoming.ReadExactlyAsync(sizeBytes,stop.Token);
                var size=BinaryPrimitives.ReadInt32BigEndian(sizeBytes);
                if(size is < 8 or > 1048576)throw new IOException("PG_PROXY_STARTUP_INVALID");
                var startup=new byte[size-4];await incoming.ReadExactlyAsync(startup,stop.Token);
                await outgoing.WriteAsync(sizeBytes,stop.Token);await outgoing.WriteAsync(startup,stop.Token);
                var state=new State();
                var frontend=ForwardFrontendAsync(incoming,outgoing,state);
                var backend=ForwardBackendAsync(outgoing,incoming,state);
                await Task.WhenAny(frontend,backend);
                client.Close();target.Close();
                try {await Task.WhenAll(frontend,backend);} catch(Exception ex) when(ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
            }
            catch(Exception ex) when(ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
        }
    }
    private async Task ForwardFrontendAsync(Stream input,Stream output,State state)
    {
        while(!stop.IsCancellationRequested)
        {
            var (type,payload,header)=await ReadFrame(input,stop.Token);
            if(IsCommit(type,payload) && Interlocked.Increment(ref commits)==dropCommitNumber)
                Volatile.Write(ref state.DropPending,1);
            await output.WriteAsync(header,stop.Token);await output.WriteAsync(payload,stop.Token);
        }
    }
    private static bool IsCommit(byte type,byte[] payload)
    {
        var sql=payload.AsSpan();
        if(type==(byte)'P')
        {
            var nameEnd=sql.IndexOf((byte)0);if(nameEnd<0)return false;
            sql=sql[(nameEnd+1)..];
        }
        else if(type!=(byte)'Q')return false;
        var end=sql.IndexOf((byte)0);if(end<0)return false;
        var command=sql[..end];
        return command.SequenceEqual("COMMIT"u8) || command.SequenceEqual("COMMIT;"u8);
    }
    private async Task ForwardBackendAsync(Stream input,Stream output,State state)
    {
        while(!stop.IsCancellationRequested)
        {
            var (type,payload,header)=await ReadFrame(input,stop.Token);
            if(Volatile.Read(ref state.DropPending)==1 && type==(byte)'C' && payload.AsSpan().StartsWith("COMMIT"u8))
            {
                Interlocked.Exchange(ref dropped,1);DroppedCommit.TrySetResult(true);return;
            }
            await output.WriteAsync(header,stop.Token);await output.WriteAsync(payload,stop.Token);
        }
    }
    private static async Task<(byte Type,byte[] Payload,byte[] Header)> ReadFrame(Stream input,CancellationToken ct)
    {
        var header=new byte[5];await input.ReadExactlyAsync(header,ct);
        var size=BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        if(size is < 4 or > 16777216)throw new IOException("PG_PROXY_FRAME_INVALID");
        var payload=new byte[size-4];await input.ReadExactlyAsync(payload,ct);
        return(header[0],payload,header);
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel();listener.Stop();if(accept is not null)await accept;
        Task[] outstanding;lock(sessions)outstanding=sessions.ToArray();
        await Task.WhenAll(outstanding);stop.Dispose();
        if(Volatile.Read(ref dropped)==0)DroppedCommit.TrySetResult(false);
    }
}
