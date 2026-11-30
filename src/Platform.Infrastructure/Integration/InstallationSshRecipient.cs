using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;

namespace Platform.Infrastructure.Integration;

// Provisioned by the operator. A single exact known_hosts entry is indexed by the
// generation binding. The account's authorized key is restricted to the receiver command.
internal sealed record InstallationSshRecipient(Uri Challenge, IPAddress Address, int Port, string Login,
    string IdentityFile, string KnownHostsFile, IReadOnlyList<IPNetwork> PrivateNetworks)
{
    internal async Task TransferAsync(string binding, VaultSecret key, CancellationToken ct)
    {
        if (!new FetchPolicy(Challenge,operatorPrivateNetworks:PrivateNetworks).Allows(Address) ||
            Port is <1 or >65535 || !System.Text.RegularExpressions.Regex.IsMatch(Login,@"\A[a-z_][a-z0-9_-]{0,31}\z"))
            throw new InvalidDataException();
        ct.ThrowIfCancellationRequested();
        using var identity=InstallationSshInput.Open(IdentityFile,16384);
        using var host=InstallationSshInput.Open(KnownHostsFile,512);
        var alias="crm-"+binding;
        var allowedHost=File.ReadAllText(host.Path).TrimEnd('\n').Split(' ');
        if (allowedHost.Length!=3 || allowedHost[0]!=alias || allowedHost[1]!="ssh-ed25519") throw new InvalidDataException();
        var hostKey=Convert.FromBase64String(allowedHost[2]);
        if (hostKey.Length!=51 || Convert.ToBase64String(hostKey)!=allowedHost[2] ||
            !hostKey.AsSpan(0,19).SequenceEqual("\0\0\0\x0bssh-ed25519\0\0\0 "u8))
            throw new InvalidDataException();

        var start=new ProcessStartInfo("/usr/bin/ssh") { RedirectStandardInput=true,RedirectStandardOutput=true,
            RedirectStandardError=true, UseShellExecute=false };
        start.Environment.Clear();
        foreach (var arg in new[]{"-T","-F","/dev/null","-o","BatchMode=yes","-o","IdentitiesOnly=yes",
            "-o","StrictHostKeyChecking=yes","-o","GlobalKnownHostsFile=/dev/null","-o","HostKeyAlgorithms=ssh-ed25519",
            "-o","PubkeyAcceptedAlgorithms=ssh-ed25519","-o","PreferredAuthentications=publickey","-o","UpdateHostKeys=no","-o","IdentityAgent=none",
            "-o","ConnectTimeout=5","-o","HostKeyAlias="+alias,"-o","UserKnownHostsFile="+host.Path,
            "-i",identity.Path,"-p",Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-l",Login,"--",Address.ToString(),"receive-credential"}) start.ArgumentList.Add(arg);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ssh=Process.Start(start) ?? throw new IOException();
        var exited=InstallationSshInput.RetainUntilExitAsync(ssh,identity,host);
        using var drainTimeout=new CancellationTokenSource();
        var diagnostics=Task.CompletedTask;
        try
        {
            diagnostics=ssh.StandardError.BaseStream.CopyToAsync(Stream.Null,4096,drainTimeout.Token);
            var input=ssh.StandardInput.BaseStream;
            var output=ssh.StandardOutput.BaseStream;
            byte[] prefix=[.. "crm-demo-delivery-v1\0"u8, .. Convert.FromHexString(binding), .. RandomNumberGenerator.GetBytes(32)];
            await input.WriteAsync(prefix,deadline.Token);
            await input.FlushAsync(deadline.Token);
            var response=new byte[32];
            await output.ReadExactlyAsync(response,deadline.Token);
            if (!CryptographicOperations.FixedTimeEquals(response,SHA256.HashData([.. "ready\0"u8, .. prefix])))
                throw new InvalidDataException();
            await input.WriteAsync(key.Bytes,deadline.Token);
            await input.FlushAsync(deadline.Token);
            ssh.StandardInput.Close();
            await output.ReadExactlyAsync(response,deadline.Token);
            if (!CryptographicOperations.FixedTimeEquals(response,HMACSHA256.HashData(key.Bytes.Span,prefix)) ||
                await output.ReadAsync(response.AsMemory(0,1),deadline.Token)!=0) throw new InvalidDataException();
            await ssh.WaitForExitAsync(deadline.Token);
            if (ssh.ExitCode!=0) throw new IOException();
        }
        finally
        {
            try
            {
                if (!ssh.HasExited) ssh.Kill(entireProcessTree:true);
                await exited.WaitAsync(TimeSpan.FromSeconds(2));
            }
            finally
            {
                drainTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                try { await diagnostics; }
                finally { _=DisposeAfterExitAsync(ssh,exited); }
            }
        }
    }

    private static async Task DisposeAfterExitAsync(Process child,Task exited)
    {
        await exited.ConfigureAwait(false);
        child.Dispose();
    }
}
