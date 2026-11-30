using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Integration.Fixtures;

// Test-only PostgreSQL wire proxy. It never records packets or credentials.
// It drops the frontend only after PostgreSQL sends CommandComplete for COMMIT.
internal sealed class PostgresCommitDropProxy : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource cancellation=new();
    private readonly Task forwarding;
    private int armed,dropped,delayMilliseconds;
    private readonly TaskCompletionSource pausedResult=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource releaseResult=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int pauseChallenge,pauseCommit,pauseBeginOrdinal;
    internal Task ResultPaused => pausedResult.Task;
    internal void PauseBeginAcknowledgement(int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ordinal,1);
        Interlocked.Exchange(ref pauseBeginOrdinal,ordinal);
    }
    internal void PauseNextCommit() => Volatile.Write(ref pauseCommit,1);
    internal void PauseChallengeResult() => Volatile.Write(ref pauseChallenge,1);
    internal void ReleaseResult() => releaseResult.TrySetResult();

    internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    internal bool DroppedCommit => Volatile.Read(ref dropped)==1;

    private PostgresCommitDropProxy(string host,int port)
    {
        listener=new TcpListener(IPAddress.Loopback,0); listener.Start();
        forwarding=ForwardAsync(host,port,cancellation.Token);
    }

    internal static Task<PostgresCommitDropProxy> StartAsync(string host,int port) => Task.FromResult(new PostgresCommitDropProxy(host,port));
    internal void DropNextCommitAcknowledgement() => DropCommitAcknowledgement(1);
    internal void DropCommitAcknowledgement(int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ordinal,1);
        Interlocked.Exchange(ref armed,ordinal);
    }
    internal void DelayNextCommitAcknowledgement(int milliseconds) => Interlocked.Exchange(ref delayMilliseconds,milliseconds);

    private async Task ForwardAsync(string host,int port,CancellationToken ct)
    {
        using var client=await listener.AcceptTcpClientAsync(ct);
        using var server=new TcpClient();
        await server.ConnectAsync(host,port,ct);
        await using var input=client.GetStream(); await using var output=server.GetStream();
        var upstream=input.CopyToAsync(output,ct);
        try
        {
            var header=new byte[5];
            var challengeRows=false;
            while (true)
            {
                await output.ReadExactlyAsync(header,ct);
                var length=BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
                if (length is <4 or >16*1024*1024) throw new InvalidDataException("invalid test proxy frame");
                var body=new byte[length-4]; await output.ReadExactlyAsync(body,ct);
                // Match field names in RowDescription, never read or retain nonce values.
                if (Volatile.Read(ref pauseChallenge)==1 && header[0]=='T')
                    challengeRows=body.Length>=9 && BinaryPrimitives.ReadInt16BigEndian(body)==5 && body.AsSpan(2).StartsWith("module\0"u8);
                if (challengeRows && header[0]=='C' && body.AsSpan().SequenceEqual("SELECT 1\0"u8))
                {
                    pausedResult.TrySetResult();
                    await releaseResult.Task.WaitAsync(ct);
                    challengeRows=false;
                }
                if (header[0]=='C' && body.AsSpan().SequenceEqual("BEGIN\0"u8) &&
                    Volatile.Read(ref pauseBeginOrdinal)>0 && Interlocked.Decrement(ref pauseBeginOrdinal)==0)
                {
                    pausedResult.TrySetResult();
                    await releaseResult.Task.WaitAsync(ct);
                }
                if (header[0]=='C' && body.AsSpan().SequenceEqual("COMMIT\0"u8))
                {
                    if (Interlocked.Exchange(ref pauseCommit,0)!=0)
                    {
                        pausedResult.TrySetResult();
                        await releaseResult.Task.WaitAsync(ct);
                    }
                    var delay=Interlocked.Exchange(ref delayMilliseconds,0);
                    if (delay>0) await Task.Delay(delay,ct);
                }
                if (header[0]=='C' && body.AsSpan().SequenceEqual("COMMIT\0"u8) && Volatile.Read(ref armed)>0 && Interlocked.Decrement(ref armed)==0)
                {
                    Interlocked.Exchange(ref dropped,1);
                    client.Close(); server.Close();
                    break;
                }
                await input.WriteAsync(header,ct); await input.WriteAsync(body,ct);
            }
        }
        catch (EndOfStreamException) { }
        catch (IOException) when (ct.IsCancellationRequested || DroppedCommit) { }
        finally
        {
            client.Close(); server.Close();
            try { await upstream; } catch (IOException) { } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        cancellation.Cancel(); listener.Stop();
        try { await forwarding; } catch (OperationCanceledException) { } catch (ObjectDisposedException) when (cancellation.IsCancellationRequested) { }
        cancellation.Dispose();
    }
}
