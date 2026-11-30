using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;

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
        foreach (var path in new[]{ IdentityFile,KnownHostsFile })
            if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path) ||
                path.Any(c => !(char.IsAsciiLetterOrDigit(c) || "/._-".Contains(c))) ||
                new FileInfo(path).LinkTarget is not null || (File.GetUnixFileMode(path) & (UnixFileMode)63)!=0)
                throw new InvalidDataException();
        var alias="crm-"+binding;
        var allowedHost=File.ReadAllText(KnownHostsFile).TrimEnd('\n').Split(' ');
        if (allowedHost.Length!=3 || allowedHost[0]!=alias || allowedHost[1]!="ssh-ed25519" ||
            Convert.FromBase64String(allowedHost[2]).Length!=51) throw new InvalidDataException();

        var start=new ProcessStartInfo("/usr/bin/ssh") { RedirectStandardInput=true,RedirectStandardOutput=true,
            RedirectStandardError=true, UseShellExecute=false };
        start.Environment.Clear();
        foreach (var arg in new[]{"-T","-F","/dev/null","-o","BatchMode=yes","-o","IdentitiesOnly=yes",
            "-o","StrictHostKeyChecking=yes","-o","GlobalKnownHostsFile=/dev/null","-o","HostKeyAlgorithms=ssh-ed25519",
            "-o","PreferredAuthentications=publickey","-o","UpdateHostKeys=no","-o","IdentityAgent=none",
            "-o","ConnectTimeout=5","-o","HostKeyAlias="+alias,"-o","UserKnownHostsFile="+KnownHostsFile,
            "-i",IdentityFile,"-p",Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-l",Login,"--",Address.ToString(),"receive-credential"}) start.ArgumentList.Add(arg);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var ssh=Process.Start(start) ?? throw new IOException();
        try
        {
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
            if (!ssh.HasExited) ssh.Kill(entireProcessTree:true);
        }
    }
}
