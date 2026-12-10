using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Platform.Infrastructure.Integrations;

namespace Integration.Fixtures;

// Separate receiver process with its own SQLite store, not a CRM DB or project reference.
internal sealed class PermanentReceiverProcessFixture : IAsyncDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "crm-receiver-" + Guid.NewGuid().ToString("N"));
    private readonly X509Certificate2 authority;
    private readonly string serverCertificate,serverKey;
    private readonly bool firstTimeout,firstDropAck;
    internal PermanentReceiverProcessFixture(bool firstTimeout,bool firstDropAck=false)
    { this.firstTimeout=firstTimeout;this.firstDropAck=firstDropAck;authority=CreateAuthority(out serverCertificate,out serverKey); }
    private Process? process;
    private IPEndPoint? listener;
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
        using var signer=ca.CreateSelfSigned(now.AddMinutes(-2),now.AddHours(1));
        var request=new CertificateRequest("CN=demo.example.net",leafKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var san=new SubjectAlternativeNameBuilder();san.AddDnsName("demo.example.net");request.CertificateExtensions.Add(san.Build());
        using var leaf=request.Create(signer,now.AddMinutes(-1),now.AddMinutes(30),RandomNumberGenerator.GetBytes(16));
        certificate=leaf.ExportCertificatePem();key=leafKey.ExportPkcs8PrivateKeyPem();
        return X509CertificateLoader.LoadCertificate(signer.RawData);
    }

    private static string Script()
    {
        var directory=new DirectoryInfo(AppContext.BaseDirectory);
        while(directory is not null)
        {
            var path=Path.Combine(directory.FullName,"tests","Contract","fixtures","permanent_receiver.py");
            if(File.Exists(path)) return path;
            directory=directory.Parent;
        }
        throw new InvalidOperationException("PERMANENT_RECEIVER_FIXTURE_MISSING");
    }
    internal async Task StartAsync()
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Cert,serverCertificate);await File.WriteAllTextAsync(Key,serverKey);
        var start=new ProcessStartInfo("python3") { RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
        foreach(var arg in new[]{Script(),Db,Cert,Key})start.ArgumentList.Add(arg);
        if(firstTimeout)start.Environment["CRM_FIXTURE_FIRST_TIMEOUT"]="1";
        if(firstDropAck)start.Environment["CRM_FIXTURE_FIRST_DROP_ACK"]="1";
        process=Process.Start(start) ?? throw new InvalidOperationException("PERMANENT_RECEIVER_START_FAILED");
        var line=await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
        if(line is null || !line.StartsWith("READY ",StringComparison.Ordinal) || !int.TryParse(line.AsSpan(6),out var port)) throw new InvalidOperationException("PERMANENT_RECEIVER_START_FAILED");
        listener=new(IPAddress.Loopback,port);
    }
    internal async Task RestartAsync()
    {
        if(process is not null) {process.Kill(entireProcessTree:true);await process.WaitForExitAsync();process.Dispose();process=null;}
        await StartAsync();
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
    internal async Task<(int Requests,int Effects,string ActionId)> ReadEvidenceAsync()
    {
        var start=new ProcessStartInfo("python3") { RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false };
        start.ArgumentList.Add("-c");start.ArgumentList.Add("import sqlite3,sys,json;c=sqlite3.connect(sys.argv[1]);print(json.dumps([c.execute('select count(*) from requests').fetchone()[0],c.execute('select count(*) from effects').fetchone()[0],c.execute(\"select coalesce((select action from effects limit 1),'')\").fetchone()[0]]))");start.ArgumentList.Add(Db);
        using var query=Process.Start(start) ?? throw new InvalidOperationException("PERMANENT_RECEIVER_EVIDENCE_UNAVAILABLE");
        var output=await query.StandardOutput.ReadToEndAsync();await query.WaitForExitAsync();
        if(query.ExitCode!=0)throw new InvalidOperationException("PERMANENT_RECEIVER_EVIDENCE_UNAVAILABLE");
        using var json=JsonDocument.Parse(output);return(json.RootElement[0].GetInt32(),json.RootElement[1].GetInt32(),json.RootElement[2].GetString()!);
    }
    public async ValueTask DisposeAsync()
    {
        if(process is not null){if(!process.HasExited)process.Kill(entireProcessTree:true);await process.WaitForExitAsync();process.Dispose();}
        authority.Dispose();if(Directory.Exists(directory))Directory.Delete(directory,recursive:true);
    }
}
