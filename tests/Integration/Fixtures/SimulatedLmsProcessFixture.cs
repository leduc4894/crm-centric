using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text;
using System.Text.Json.Nodes;
using Platform.Infrastructure.Integrations;

namespace Integration.Fixtures;

// Separate receiver process with its own SQLite store, not a CRM DB or project reference.
internal sealed class SimulatedLmsProcessFixture : IAsyncDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "crm-receiver-" + Guid.NewGuid().ToString("N"));
    private readonly X509Certificate2 authority;
    private readonly string serverCertificate,serverKey;
    private readonly string apiKey=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    internal byte[] Credential => Encoding.ASCII.GetBytes(apiKey);

    internal SimulatedLmsProcessFixture(bool dropFirstAck=false,string? proxyMode=null)
    { this.dropFirstAck=dropFirstAck; this.proxyMode=proxyMode; authority=CreateAuthority(out serverCertificate,out serverKey); }
    private Process? process;
    private Process? proxy;
    private readonly bool dropFirstAck;
    private readonly string? proxyMode;
    private IPEndPoint? listener;
    private int receiverPort;
    private string Db => Path.Combine(directory,"receiver.sqlite");
    private string Cert => Path.Combine(directory,"cert.pem");
    private string Key => Path.Combine(directory,"key.pem");

    private static X509Certificate2 CreateAuthority(out string certificate, out string key)
    {
        using var caKey=RSA.Create(2048);using var leafKey=RSA.Create(2048);
        var now=DateTimeOffset.UtcNow;
        var ca=new CertificateRequest("CN=Permanent fixture root",caKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign,true));
        ca.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(ca.PublicKey,false));
        using var signer=ca.CreateSelfSigned(now.AddMinutes(-2),now.AddHours(1));
        var request=new CertificateRequest("CN=demo.example.net",leafKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var san=new SubjectAlternativeNameBuilder();san.AddDnsName("demo.example.net");request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(signer,true,false));
        using var leaf=request.Create(signer,now.AddMinutes(-1),now.AddMinutes(30),RandomNumberGenerator.GetBytes(16));
        certificate=leaf.ExportCertificatePem();key=leafKey.ExportPkcs8PrivateKeyPem();
        return X509CertificateLoader.LoadCertificate(signer.RawData);
    }

    private static string Script()
    {
        var directory=new DirectoryInfo(AppContext.BaseDirectory);
        while(directory is not null)
        {
            var path=Path.Combine(directory.FullName,"examples","direct-integration","lms","receiver.py");
            if(File.Exists(path)) return path;
            directory=directory.Parent;
        }
        throw new InvalidOperationException("PERMANENT_RECEIVER_FIXTURE_MISSING");
    }
    internal async Task StartAsync()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Cert,serverCertificate); await File.WriteAllTextAsync(Key,serverKey);
        var credentials=Path.Combine(directory,"credentials.json");
        await File.WriteAllTextAsync(credentials,JsonSerializer.Serialize(new Dictionary<string,string>{{apiKey,"tenant-a"}}));
        File.SetUnixFileMode(credentials,UnixFileMode.UserRead|UnixFileMode.UserWrite);
        var config=Path.Combine(directory,"config.json");
        await File.WriteAllTextAsync(config,JsonSerializer.Serialize(new {store=Db,checkpoint=Path.Combine(directory,"checkpoint.sqlite"),certificate=Cert,private_key=Key,credentials_file=credentials,host="127.0.0.1",port=0}));
        using(var init=Process.Start(new ProcessStartInfo("python3") { ArgumentList={Script(),"initialize","--config",config}, RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false }) ?? throw new InvalidOperationException("LMS_INIT_FAILED"))
        { await init.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); if(init.ExitCode!=0)throw new InvalidOperationException("LMS_INIT_FAILED"); }
        var start=new ProcessStartInfo("python3") { RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
        foreach(var arg in new[]{Script(),"serve","--config",config})start.ArgumentList.Add(arg);
        process=Process.Start(start) ?? throw new InvalidOperationException("LMS_START_FAILED");
        var line=await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
        if(line is null || !line.StartsWith("READY ",StringComparison.Ordinal) || !int.TryParse(line.AsSpan(6),out var port)) throw new InvalidOperationException("LMS_START_FAILED");
        receiverPort=port;
        listener=new(IPAddress.Loopback,port);
        if(dropFirstAck || proxyMode is not null)
        {
            var ca=Path.Combine(directory,"authority.pem");await File.WriteAllTextAsync(ca,authority.ExportCertificatePem());
            var proxyScript=Path.Combine(ContainerImages.Root,"tests/Integration/fixtures/lms_ack_proxy.py");
            var proxyStart=new ProcessStartInfo("python3") {RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};
            foreach(var arg in new[]{proxyScript,Cert,Key,ca,port.ToString(),Path.Combine(directory,"evidence.jsonl"),proxyMode ?? "drop"})proxyStart.ArgumentList.Add(arg);
            proxy=Process.Start(proxyStart) ?? throw new InvalidOperationException("LMS_PROXY_START_FAILED");
            var ready=await proxy.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if(ready is null || !ready.StartsWith("READY ",StringComparison.Ordinal) || !int.TryParse(ready.AsSpan(6),out var proxyPort))throw new InvalidOperationException("LMS_PROXY_START_FAILED");
            listener=new(IPAddress.Loopback,proxyPort);
        }
    }
    internal async Task StopReceiverAsync()
    {
        if(process is not null){if(!process.HasExited)process.Kill(entireProcessTree:true);await process.WaitForExitAsync();process.Dispose();process=null;}
    }
    internal async Task RestartReceiverAsync()
    {
        await StopReceiverAsync();
        var config=Path.Combine(directory,"config.json");var data=JsonNode.Parse(await File.ReadAllTextAsync(config))!;data["port"]=receiverPort;await File.WriteAllTextAsync(config,data.ToJsonString());
        var start=new ProcessStartInfo("python3"){RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};
        foreach(var arg in new[]{Script(),"serve","--config",config})start.ArgumentList.Add(arg);
        process=Process.Start(start) ?? throw new InvalidOperationException("LMS_RESTART_FAILED");
        var ready=await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
        if(ready!=$"READY {receiverPort}")throw new InvalidOperationException("LMS_RESTART_FAILED");
    }
    internal EndpointPolicy Policy(Func<CancellationToken,Task>? beforeDial=null) => new(
        (_,_)=>Task.FromResult<IPAddress[]>([IPAddress.Parse("8.8.8.8")]),
        async (endpoint,token)=>
        {
            if(!endpoint.Address.Equals(IPAddress.Parse("8.8.8.8")))throw new InvalidOperationException("PERMANENT_RECEIVER_UNEXPECTED_DIAL");
            if(beforeDial is not null)await beforeDial(token);
            var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
            try{await socket.ConnectAsync(listener!,token);return new NetworkStream(socket,ownsSocket:true);}
            catch{socket.Dispose();throw;}
        },authority);
    internal async Task SnapshotStoreAsync(bool restore=false)
    {
        var snapshot=Path.Combine(directory,"old-receiver.sqlite");
        var start=new ProcessStartInfo("python3"){RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};
        foreach(var arg in new[]{"-c","import sqlite3,sys;a=sqlite3.connect(sys.argv[1]);b=sqlite3.connect(sys.argv[2]);a.backup(b);b.close();a.close()",restore?snapshot:Db,restore?Db:snapshot})start.ArgumentList.Add(arg);
        using var process=Process.Start(start) ?? throw new InvalidOperationException("LMS_SNAPSHOT_FAILED");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        if(process.ExitCode!=0)throw new InvalidOperationException("LMS_SNAPSHOT_FAILED");
    }
    internal async Task<List<(string Id,string Digest)>> ProxyEvidenceAsync()
    {
        var lines=await File.ReadAllLinesAsync(Path.Combine(directory,"evidence.jsonl"));
        return lines.Select(line=>{using var item=JsonDocument.Parse(line);return(item.RootElement.GetProperty("id").GetString()!,item.RootElement.GetProperty("digest").GetString()!);}).ToList();
    }
    internal async Task<int> EffectCountAsync()
    {
        var start=new ProcessStartInfo("python3") { RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
        foreach(var arg in new[]{"-c","import sqlite3,sys;c=sqlite3.connect(sys.argv[1]);print(c.execute('select count(*) from effects').fetchone()[0])",Db}) start.ArgumentList.Add(arg);
        using var query=Process.Start(start) ?? throw new InvalidOperationException("LMS_EVIDENCE_UNAVAILABLE");
        var output=await query.StandardOutput.ReadToEndAsync();await query.WaitForExitAsync();
        if(query.ExitCode!=0 || !int.TryParse(output.Trim(),out var count)) throw new InvalidOperationException("LMS_EVIDENCE_UNAVAILABLE");
        return count;
    }
    public async ValueTask DisposeAsync()
    {
        if(process is not null){if(!process.HasExited)process.Kill(entireProcessTree:true);await process.WaitForExitAsync();process.Dispose();}
        if(proxy is not null){if(!proxy.HasExited)proxy.Kill(entireProcessTree:true);await proxy.WaitForExitAsync();proxy.Dispose();}
        authority.Dispose();if(Directory.Exists(directory))Directory.Delete(directory,recursive:true);
    }
}
