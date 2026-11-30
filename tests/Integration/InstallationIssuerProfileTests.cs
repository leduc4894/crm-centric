using System.Text.Json;
using Platform.Infrastructure.Integration;
using Xunit;

namespace Integration;

public sealed class InstallationIssuerProfileTests
{
    [Fact]
    public void Protected_profile_rejects_unsafe_database_or_secret_and_detects_changes()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var directory=Path.Combine(Path.GetTempPath(),"crm-issuer-profile-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        try
        {
            string Write(string name,string text)
            {
                var path=Path.Combine(directory,name); File.WriteAllText(path,text);
                File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite); return path;
            }
            var database=Write("database","Host=db.example;Database=crm;Username=disable;Password=fixture-secret;SSL Mode=VerifyFull");
            var admin=Write("admin","fixture.header.signature"); var vault=Write("vault","fixture-vault-token");
            var path=Write("profile.json",JsonSerializer.Serialize(new { issuerOrigin="https://issuer.example",realm="crm",databaseFile=database,
                databaseRole="disable",applicationRole="app",gateAudience="crm-gate",adminTokenFile=admin,vaultUrl="https://vault.example/",vaultMount="fixture",vaultTokenFile=vault,privateNetworks=new[] { "10.0.0.0/8" } }));
            using (var profile=InstallationIssuerProfile.Load(path))
            {
                Assert.True(profile.IsFresh()); Assert.DoesNotContain("fixture-secret",profile.ToString());
                File.WriteAllText(admin,"rotated.header.signature"); Assert.False(profile.IsFresh());
            }
            File.WriteAllText(database,"Host=db.example;Database=crm;Username=disable;Password=fixture-secret;SSL Mode=Disable");
            Assert.Throws<ArgumentException>(() => InstallationIssuerProfile.Load(path));
            File.WriteAllText(database,"Host=db.example;Database=crm;Username=disable;Password=fixture-secret;SSL Mode=VerifyFull;Log Parameters=true");
            Assert.Throws<ArgumentException>(() => InstallationIssuerProfile.Load(path));
            File.WriteAllText(database,"Host=db.example;Database=crm;Username=disable;Password=fixture-secret;SSL Mode=VerifyFull");
            var original=File.ReadAllText(path); var modified=System.Text.Json.Nodes.JsonNode.Parse(original)!;
            modified["issuerOrigin"]="http://127.0.0.1:9999"; File.WriteAllText(path,modified.ToJsonString());
            Assert.Throws<ArgumentException>(() => InstallationIssuerProfile.Load(path));
            modified=System.Text.Json.Nodes.JsonNode.Parse(original)!; modified["unexpected"]=true; File.WriteAllText(path,modified.ToJsonString());
            Assert.Throws<ArgumentException>(() => InstallationIssuerProfile.Load(path));
            var link=Path.Combine(directory,"vault-link"); File.CreateSymbolicLink(link,vault);
            modified=System.Text.Json.Nodes.JsonNode.Parse(original)!; modified["vaultTokenFile"]=link; File.WriteAllText(path,modified.ToJsonString());
            Assert.Throws<ArgumentException>(() => InstallationIssuerProfile.Load(path)); File.WriteAllText(path,original);
            File.SetUnixFileMode(vault,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
            var error=Assert.Throws<ArgumentException>(() => InstallationIssuerProfile.Load(path));
            Assert.DoesNotContain("fixture-vault-token",error.ToString());
        }
        finally { Directory.Delete(directory,true); }
    }
}
