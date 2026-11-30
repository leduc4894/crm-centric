using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Platform.Api.Integration;
using Xunit;

namespace Integration;

public sealed class IntegrationGateProfileTests
{
    [Fact]
    public async Task Protected_operator_profile_reloads_and_detects_secret_or_policy_changes()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var directory=Path.Combine(Path.GetTempPath(),"crm-gate-profile-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        try
        {
            string Write(string name,string contents)
            {
                var path=Path.Combine(directory,name); File.WriteAllText(path,contents);
                File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite); return path;
            }
            using var signing=RSA.Create(2048); var keyFile=Write("issuer.pem",signing.ExportSubjectPublicKeyInfoPem());
            using var caKey=RSA.Create(2048); var caRequest=new CertificateRequest("CN=fixture-ca",caKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
            caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign,true));
            using var ca=caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
            var caFile=Write("ca.pem",ca.ExportCertificatePem());
            var database=Write("database","Host=db.example;Database=crm;Username=gate;Password=fixture-secret;SSL Mode=VerifyFull");
            var introspection=Write("introspection","fixture-introspection-secret"); var vaultToken=Write("vault","fixture-vault-token");
            var profilePath=Write("profile.json",JsonSerializer.Serialize(new {
                issuer="https://issuer.example/realm",audience="https://module.example",keyId="key-1",keyValidUntil=DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds(),
                publicKeyFile=keyFile,receiverCaFile=caFile,databaseFile=database,databaseRole="gate",applicationRole="app",
                introspectionUrl="https://issuer.example/introspect",introspectionClientId="crm-gate",introspectionSecretFile=introspection,
                vaultUrl="https://vault.example/",vaultMount="fixture",vaultTokenFile=vaultToken,recoveryEpoch=Guid.NewGuid().ToString("D"),recoveryVersion=1,privateNetworks=new[] { "10.0.0.0/8" }
            }));
            using (var profile=IntegrationGateProfile.Load(profilePath))
            {
                Assert.True(profile.IsFresh()); Assert.DoesNotContain("fixture-secret",profile.ToString());
                using var runtime=profile.CreateRuntime(); Assert.DoesNotContain("fixture-secret",runtime.ToString());
                File.WriteAllText(introspection,"rotated-introspection-secret"); Assert.False(profile.IsFresh());
            }
            File.WriteAllText(database,"Host=db.example;Database=crm;Username=gate;Password=fixture-secret;SSL Mode=Disable");
            Assert.Throws<ArgumentException>(() => IntegrationGateProfile.Load(profilePath));
            File.WriteAllText(database,"Host=db.example;Database=crm;Username=gate;Password=fixture-secret;SSL Mode=VerifyFull;Log Parameters=true");
            Assert.Throws<ArgumentException>(() => IntegrationGateProfile.Load(profilePath));
            File.WriteAllText(database,"Host=db.example;Database=crm;Username=gate;Password=fixture-secret;SSL Mode=VerifyFull");
            var original=File.ReadAllText(profilePath); var invalid=System.Text.Json.Nodes.JsonNode.Parse(original)!;
            var module = System.Text.Json.Nodes.JsonNode.Parse(original)!;
            module["issuerTokenProfile"] = "keycloak-module-native-v1";
            File.WriteAllText(profilePath, module.ToJsonString());
            using (var moduleProfile = IntegrationGateProfile.Load(profilePath))
            using (var moduleRuntime = moduleProfile.CreateRuntime())
            {
                var claims = new System.Text.Json.Nodes.JsonObject {
                    ["iss"] = "https://issuer.example/realm", ["aud"] = "https://module.example",
                    ["typ"] = "Bearer", ["client_id"] = "module-client", ["exp"] = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds()
                };
                var signingKey = new Microsoft.IdentityModel.Tokens.RsaSecurityKey(signing) { KeyId = "key-1" };
                string Sign() => new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().CreateToken(claims.ToJsonString(),
                    new Microsoft.IdentityModel.Tokens.SigningCredentials(signingKey,"RS256"));
                Assert.Null(await moduleRuntime.ValidateTokenAsync(Sign()));
                claims["azp"] = "other-client";
                Assert.Null(await moduleRuntime.ValidateTokenAsync(Sign()));
                claims["azp"] = "module-client";
                var verified = await moduleRuntime.ValidateTokenAsync(Sign());
                Assert.NotNull(verified);
                claims["active"] = true;
                Assert.True(IntegrationIntrospectionVerifier.Matches(JsonSerializer.SerializeToUtf8Bytes(claims), verified));
                claims["azp"] = "other-client";
                Assert.False(IntegrationIntrospectionVerifier.Matches(JsonSerializer.SerializeToUtf8Bytes(claims), verified));
            }
            module["issuerTokenProfile"] = "unknown";
            File.WriteAllText(profilePath, module.ToJsonString());
            Assert.Throws<ArgumentException>(() => IntegrationGateProfile.Load(profilePath));
            File.WriteAllText(profilePath, original);
            invalid["recoveryVersion"]=0; File.WriteAllText(profilePath,invalid.ToJsonString());
            Assert.Throws<ArgumentException>(() => IntegrationGateProfile.Load(profilePath)); File.WriteAllText(profilePath,original);
            invalid=System.Text.Json.Nodes.JsonNode.Parse(original)!; invalid["recoveryEpoch"]="invalid"; File.WriteAllText(profilePath,invalid.ToJsonString());
            Assert.Throws<ArgumentException>(() => IntegrationGateProfile.Load(profilePath)); File.WriteAllText(profilePath,original);
            var missingBarrier=System.Text.Json.Nodes.JsonNode.Parse(original)!.AsObject(); missingBarrier.Remove("recoveryEpoch"); File.WriteAllText(profilePath,missingBarrier.ToJsonString());
            Assert.Throws<ArgumentException>(() => IntegrationGateProfile.Load(profilePath)); File.WriteAllText(profilePath,original);
            invalid=System.Text.Json.Nodes.JsonNode.Parse(original)!;
            var live=System.Text.Json.Nodes.JsonNode.Parse(original)!.AsObject();
            live.Remove("keyId"); live.Remove("keyValidUntil"); live.Remove("publicKeyFile"); live["jwksUrl"]="https://issuer.example/jwks";
            File.WriteAllText(profilePath,live.ToJsonString());
            using (var liveProfile=IntegrationGateProfile.Load(profilePath)) { Assert.True(liveProfile.IsFresh()); using var liveRuntime=liveProfile.CreateRuntime(); }
            File.WriteAllText(profilePath,original);
            invalid["keyValidUntil"]=DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds(); File.WriteAllText(profilePath,invalid.ToJsonString());
            Assert.Throws<ArgumentException>(() => IntegrationGateProfile.Load(profilePath));
            invalid=System.Text.Json.Nodes.JsonNode.Parse(original)!; invalid["unexpected"]=true; File.WriteAllText(profilePath,invalid.ToJsonString());
            Assert.Throws<ArgumentException>(() => IntegrationGateProfile.Load(profilePath)); File.WriteAllText(profilePath,original);
            var link=Path.Combine(directory,"vault-link"); File.CreateSymbolicLink(link,vaultToken);
            invalid=System.Text.Json.Nodes.JsonNode.Parse(original)!; invalid["vaultTokenFile"]=link; File.WriteAllText(profilePath,invalid.ToJsonString());
            Assert.Throws<ArgumentException>(() => IntegrationGateProfile.Load(profilePath)); File.WriteAllText(profilePath,original);
            File.SetUnixFileMode(vaultToken,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.GroupRead);
            var error=Assert.Throws<ArgumentException>(() => IntegrationGateProfile.Load(profilePath));
            Assert.DoesNotContain("fixture-vault-token",error.ToString());
        }
        finally { Directory.Delete(directory,true); }
    }
}
